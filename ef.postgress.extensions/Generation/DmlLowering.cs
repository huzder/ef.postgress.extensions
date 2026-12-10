using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace ef.postgress.extensions.Generation;

internal static class DmlLowering
{
    internal const string OperationAnnotation = "PostgresExtensions:DmlOperation";
    internal const string TableAnnotation = "PostgresExtensions:DmlTable";
    internal const string SchemaAnnotation = "PostgresExtensions:DmlSchema";

    internal static bool IsModification(MethodCallExpression call)
        => call.Method.DeclaringType == typeof(DmlMarkers)
            && call.Method.Name is nameof(DmlMarkers.Update) or nameof(DmlMarkers.UpdateNew)
                or nameof(DmlMarkers.Delete) or nameof(DmlMarkers.Insert)
                or nameof(DmlMarkers.UpdateJoined) or nameof(DmlMarkers.UpdateNewJoined) or nameof(DmlMarkers.DeleteJoined);

    internal static (Expression Query, string Operation, string Entity) Lower(
        MethodCallExpression call, IModel model, Expression source)
    {
        var joined = call.Method.Name is nameof(DmlMarkers.UpdateJoined)
            or nameof(DmlMarkers.UpdateNewJoined) or nameof(DmlMarkers.DeleteJoined);
        var operation = call.Method.Name switch
        {
            nameof(DmlMarkers.UpdateJoined) => nameof(DmlMarkers.Update),
            nameof(DmlMarkers.UpdateNewJoined) => nameof(DmlMarkers.UpdateNew),
            nameof(DmlMarkers.DeleteJoined) => nameof(DmlMarkers.Delete),
            var name => name
        };
        var types = call.Method.GetGenericArguments();
        var entityType = types[^1];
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

        var row = Expression.Parameter(types[0], "row");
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
                    value = assigned ?? Expression.Constant(
                        property.ClrType.IsValueType ? Activator.CreateInstance(property.ClrType) : null,
                        property.ClrType);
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
                var scalar = Expression.Call(DmlMarkers.ValueMethod.MakeGenericMethod(property.ClrType),
                    Expression.Constant(entity.Name), Expression.Constant(property.Name),
                    Expression.Constant((int)role), value);
                bindings.Add(Expression.Bind(property.PropertyInfo!, scalar));
            }
            return Expression.MemberInit(Expression.New(constructor), bindings);
        }

        var projection = Image(false);
        if (operation == nameof(DmlMarkers.Update))
        {
            var pair = typeof(ReturningUpdate<>).MakeGenericType(entityType);
            projection = Expression.New(pair.GetConstructor([entityType, entityType])!,
                [projection, Image(true)], [pair.GetProperty("Updated")!, pair.GetProperty("Prev")!]);
        }
        var selector = Expression.Lambda(projection, row);
        var select = Expression.Call(QueryableMethods.Select.MakeGenericMethod(row.Type, projection.Type),
            source, Expression.Quote(selector));
        return (select, operation, entity.Name);
    }

    private static LambdaExpression Unquote(Expression expression)
        => (LambdaExpression)(expression is UnaryExpression { NodeType: ExpressionType.Quote } quote
            ? quote.Operand : expression);

    private static IProperty Property(IEntityType entity, MemberInfo member)
        => entity.FindProperty(member.Name) is { } property && property.PropertyInfo == member
            ? property : throw new NotSupportedException("Expected a mapped scalar property.");
}
