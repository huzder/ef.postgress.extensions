using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace ef.postgress.extensions.Generation;

// The stateless, closed builder travels with the marker. It contains no
// DbContext, captured lambda or query-specific values, so EF can safely cache it.
internal abstract class DmlLowering
{
    internal const string OperationAnnotation = "PostgresExtensions:DmlOperation";
    internal const string TableAnnotation = "PostgresExtensions:DmlTable";
    internal const string SchemaAnnotation = "PostgresExtensions:DmlSchema";

    internal static bool TryGetBuilder(MethodCallExpression call, out DmlLowering builder)
    {
        // EF may normalize a constant to its runtime type and insert an
        // upcast to the marker's declared parameter type.
        var argument = call.Arguments.Count > 0 ? call.Arguments[^1] : null;
        while (argument is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion)
            argument = conversion.Operand;
        if (call.Method.DeclaringType == typeof(DmlMarkers)
            && argument is ConstantExpression { Value: DmlLowering typed })
        {
            builder = typed;
            return true;
        }
        builder = null!;
        return false;
    }

    internal abstract Expression Lower(MethodCallExpression call, IModel model, Expression source, string name);
}

internal abstract class DmlLowering<TSource, TEntity, TResult>(string operation, bool joined) : DmlLowering
{
    protected abstract Expression BuildProjection(Func<bool, Expression> image);

    internal sealed override Expression Lower(MethodCallExpression call, IModel model, Expression source, string name)
    {
        var entityType = typeof(TEntity);
        var entity = model.FindEntityType(entityType)
            ?? throw new NotSupportedException("RETURNING requires a mapped entity.");
        var table = entity.GetTableName();
        if (table is null || entity.BaseType is not null || entity.GetDerivedTypes().Any()
            || entity.GetTableMappings().Count() != 1 || entity.GetComplexProperties().Any()
            || entity.GetNavigations().Any() || entity.GetSkipNavigations().Any()
            || entity.FindPrimaryKey() is null)
            throw new NotSupportedException("RETURNING currently requires a single-table entity with a key and scalar properties only.");

        var store = StoreObjectIdentifier.Table(table, entity.GetSchema());
        var properties = entity.GetProperties().ToArray();
        var constructor = entityType.GetConstructor(Type.EmptyTypes)
            ?? throw new NotSupportedException("RETURNING requires a public parameterless entity constructor.");
        if (properties.Any(p => p.PropertyInfo is not { SetMethod.IsPublic: true, GetMethod.IsPublic: true }
            || p.GetColumnName(store) is null || p.GetRelationalTypeMapping().Converter is not null))
            throw new NotSupportedException("RETURNING requires writable mapped CLR properties without value converters.");

        var row = Expression.Parameter(typeof(TSource), "row");
        Expression targetRow = row;
        if (joined)
        {
            var targetSelector = Unquote(call.Arguments[1]);
            targetRow = ReplacingExpressionVisitor.Replace(targetSelector.Parameters[0], row, targetSelector.Body);
            if (targetRow is not (MemberExpression or ParameterExpression))
                throw new NotSupportedException("Select an existing target entity from the joined source.");
        }
        var assignments = new Dictionary<IProperty, Expression>();
        if (operation == nameof(DmlMarkers.Insert))
        {
            if (call.Arguments[1] is not EntityQueryRootExpression target || target.EntityType != entity)
                throw new NotSupportedException("INSERT target must be the mapped DbSet, not a composed query.");
            var lambda = Unquote(call.Arguments[2]);
            if (lambda.Body is not MemberInitExpression init || init.NewExpression.Arguments.Count != 0)
                throw new NotSupportedException("INSERT values must be a member initializer: row => new Entity { ... }.");
            foreach (var binding in init.Bindings)
            {
                if (binding is not MemberAssignment assignment)
                    throw new NotSupportedException("INSERT only supports scalar member assignments.");
                var property = Property(entity, assignment.Member);
                assignments.Add(property, ReplacingExpressionVisitor.Replace(lambda.Parameters[0], row, assignment.Expression));
            }
        }
        else if (operation is nameof(DmlMarkers.Update) or nameof(DmlMarkers.UpdateNew))
        {
            var lambda = Unquote(call.Arguments[joined ? 2 : 1]);
            var body = lambda.Body;
            while (body is MethodCallExpression setter
                && setter.Method.DeclaringType?.IsGenericType == true
                && (setter.Method.DeclaringType.GetGenericTypeDefinition() == typeof(UpdateSetters<>)
                    || setter.Method.DeclaringType.GetGenericTypeDefinition() == typeof(UpdateSetters<,>))
                && setter.Method.Name == nameof(UpdateSetters<int>.Set))
            {
                var propertyLambda = Unquote(setter.Arguments[0]);
                var valueLambda = Unquote(setter.Arguments[1]);
                if (propertyLambda.Body is not MemberExpression member || member.Expression != propertyLambda.Parameters[0])
                    throw new NotSupportedException("SET target must be a direct mapped property.");
                var property = Property(entity, member.Member);
                if (property.IsPrimaryKey())
                    throw new NotSupportedException("Updating a key through RETURNING is not supported.");
                if (!assignments.TryAdd(property,
                    ReplacingExpressionVisitor.Replace(valueLambda.Parameters[0], row, valueLambda.Body)))
                    throw new NotSupportedException("A SET property may occur only once.");
                body = setter.Object!;
            }
            if (body != lambda.Parameters[0])
                throw new NotSupportedException("Expected a chain of SET expressions.");
        }

        if (operation != nameof(DmlMarkers.Delete) && assignments.Count == 0)
            throw new NotSupportedException("At least one explicit INSERT or SET value is required.");

        Expression Image(bool previous)
        {
            var bindings = new List<MemberBinding>();
            foreach (var property in properties)
            {
                DmlValueRole role;
                Expression value;
                if (operation == nameof(DmlMarkers.Insert))
                {
                    role = assignments.TryGetValue(property, out var assigned)
                        ? DmlValueRole.InsertValue : DmlValueRole.InsertDefault;
                    // PostgreSQL supplies omitted column values.
                    value = assigned ?? Expression.Default(property.ClrType);
                }
                else if (!previous && assignments.TryGetValue(property, out var assigned))
                {
                    role = DmlValueRole.Assignment;
                    value = assigned;
                }
                else
                {
                    role = previous ? DmlValueRole.Previous
                        : property.IsPrimaryKey() ? DmlValueRole.Key : DmlValueRole.Current;
                    value = Expression.Property(targetRow, property.PropertyInfo!);
                }
                if (value.Type != property.ClrType)
                    value = Expression.Convert(value, property.ClrType);
                var scalar = DmlMarkers.MarkValue(entity.Name, property.Name, role, value);
                bindings.Add(Expression.Bind(property.PropertyInfo!, scalar));
            }
            return Expression.MemberInit(Expression.New(constructor), bindings);
        }

        var selector = Expression.Lambda<Func<TSource, TResult>>(BuildProjection(Image), row);
        var select = Expression.Call(
            ((Func<IQueryable<TSource>, Expression<Func<TSource, TResult>>, IQueryable<TResult>>)Queryable.Select).Method,
            source, Expression.Quote(selector));
        return DmlMarkers.Name<TResult>(select, name, operation, entity.Name);
    }

    private static LambdaExpression Unquote(Expression expression)
        => (LambdaExpression)(expression is UnaryExpression { NodeType: ExpressionType.Quote } quote
            ? quote.Operand : expression);

    private static IProperty Property(IEntityType entity, MemberInfo member)
        => entity.FindProperty(member.Name) is { } property && property.PropertyInfo == member
            ? property : throw new NotSupportedException("Expected a mapped scalar property.");
}

// The operation-specific classes choose the projection shape. All method and
// result types are closed by the compiler at the public API boundary.
internal sealed class SingleImageLowering<TSource, TEntity>(string operation, bool joined)
    : DmlLowering<TSource, TEntity, TEntity>(operation, joined)
{
    internal static readonly SingleImageLowering<TSource, TEntity> Update = new(nameof(DmlMarkers.UpdateNew), false);
    internal static readonly SingleImageLowering<TSource, TEntity> UpdateJoined = new(nameof(DmlMarkers.UpdateNew), true);
    internal static readonly SingleImageLowering<TSource, TEntity> Delete = new(nameof(DmlMarkers.Delete), false);
    internal static readonly SingleImageLowering<TSource, TEntity> DeleteJoined = new(nameof(DmlMarkers.Delete), true);
    internal static readonly SingleImageLowering<TSource, TEntity> Insert = new(nameof(DmlMarkers.Insert), false);

    protected override Expression BuildProjection(Func<bool, Expression> image) => image(false);
}

internal sealed class BothImagesLowering<TSource, TEntity>(bool joined)
    : DmlLowering<TSource, TEntity, ReturningUpdate<TEntity>>(nameof(DmlMarkers.Update), joined)
{
    internal static readonly BothImagesLowering<TSource, TEntity> Direct = new(false);
    internal static readonly BothImagesLowering<TSource, TEntity> Joined = new(true);

    private static readonly Expression<Func<TEntity, TEntity, ReturningUpdate<TEntity>>> Template =
        (current, previous) => new ReturningUpdate<TEntity>(current, previous);
    private static readonly Expression<Func<ReturningUpdate<TEntity>, TEntity>> Current = pair => pair.Updated;
    private static readonly Expression<Func<ReturningUpdate<TEntity>, TEntity>> Previous = pair => pair.Prev;

    protected override Expression BuildProjection(Func<bool, Expression> image)
        => Expression.New(((NewExpression)Template.Body).Constructor!,
            [image(false), image(true)],
            [((MemberExpression)Current.Body).Member, ((MemberExpression)Previous.Body).Member]);
}
