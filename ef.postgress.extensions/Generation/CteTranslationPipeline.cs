using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace ef.postgress.extensions.Generation;

// Assign a canonical name BEFORE EF navigation expansion clones and renames
// lambda parameters. Names are deterministic within the query cache key.
public sealed class CtePreprocessorFactory(
    QueryTranslationPreprocessorDependencies dependencies,
    RelationalQueryTranslationPreprocessorDependencies relationalDependencies)
    : IQueryTranslationPreprocessorFactory
{
    public QueryTranslationPreprocessor Create(QueryCompilationContext context)
        => new Preprocessor(dependencies, relationalDependencies, context);

    private sealed class Preprocessor(
        QueryTranslationPreprocessorDependencies dependencies,
        RelationalQueryTranslationPreprocessorDependencies relationalDependencies,
        QueryCompilationContext context)
        : RelationalQueryTranslationPreprocessor(dependencies, relationalDependencies, context)
    {
        public override Expression Process(Expression query)
            => base.Process(new NameDefinitions(context.Model).Visit(query)!);
    }

    private sealed class NameDefinitions(Microsoft.EntityFrameworkCore.Metadata.IModel model) : ExpressionVisitor
    {
        private readonly Dictionary<Expression, string> definitions = new(ExpressionEqualityComparer.Instance);

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // Lower identity row-lock projections before navigation expansion.
            if (node.Method.DeclaringType == typeof(Queryable) && node.Method.Name == nameof(Queryable.Select)
                && node.Arguments[1] is UnaryExpression { Operand: LambdaExpression selector }
                && selector.Parameters.Count == 1
                && selector.Body is MethodCallExpression rowMarker
                && RowLockMarker.TryGetRowMode(rowMarker, out var mode)
                && ReferenceEquals(rowMarker.Arguments[0], selector.Parameters[0]))
                return RowLockMarker.Call(Visit(node.Arguments[0])!, selector.ReturnType, mode, RowLockWait.Wait);
            if (RowLockMarker.TryGetRowMode(node, out _))
                throw RowLockMarker.Untranslated();

            var modification = DmlLowering.IsModification(node);
            if (!modification && !Extensions.IsCteMarker(node))
                return base.VisitMethodCall(node);

            var source = Visit(node.Arguments[0])!;
            if (!definitions.TryGetValue(node, out var name))
            {
                name = $"__ef_cte_{definitions.Count}";
                definitions.Add(node, name);
            }
            if (modification)
            {
                var lowered = DmlLowering.Lower(node, model, source);
                return Expression.Call(DmlMarkers.NamedMethod.MakeGenericMethod(node.Type.GetGenericArguments()),
                    lowered.Query, Expression.Constant(name), Expression.Constant(lowered.Operation),
                    Expression.Constant(lowered.Entity));
            }
            var method = CteMarker.Method.MakeGenericMethod(node.Method.GetGenericArguments());
            return Expression.Call(method, source, Expression.Constant(name));
        }
    }
}

internal static class CteMarker
{
    internal static readonly System.Reflection.MethodInfo Method =
        ((Func<IQueryable<int>, string, IQueryable<int>>)Named<int>).Method.GetGenericMethodDefinition();

    // Navigation expansion preserves unknown generic query operators with
    // one IQueryable input and non-lambda scalar arguments.
    private static IQueryable<T> Named<T>(IQueryable<T> query, string name)
        => throw new InvalidOperationException("An internal CTE marker must be translated by EF.");
}

// Keep the complete CTE body in a standard EF SelectExpression until the SQL
// generator. Only the name is metadata; parameters and SQL nodes stay visitable.
internal sealed class CteTranslatingVisitor : NpgsqlQueryableMethodTranslatingExpressionVisitor
{
    internal const string AnnotationName = "PostgresExtensions:Cte";
    private readonly RelationalQueryCompilationContext compilation;

    internal CteTranslatingVisitor(
        QueryableMethodTranslatingExpressionVisitorDependencies dependencies,
        RelationalQueryableMethodTranslatingExpressionVisitorDependencies relationalDependencies,
        RelationalQueryCompilationContext compilation,
        INpgsqlSingletonOptions options)
        : base(dependencies, relationalDependencies, compilation, options)
    {
        this.compilation = compilation;
    }

    private CteTranslatingVisitor(CteTranslatingVisitor parent) : base(parent)
    {
        compilation = parent.compilation;
    }

    protected override QueryableMethodTranslatingExpressionVisitor CreateSubqueryVisitor()
        => new CteTranslatingVisitor(this);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var method = node.Method.IsGenericMethod ? node.Method.GetGenericMethodDefinition() : node.Method;
        var modification = method == DmlMarkers.NamedMethod;
        var rowLock = method == RowLockMarker.Method;
        if (!modification && !rowLock && method != CteMarker.Method)
            return base.VisitMethodCall(node);

        string? name = null;
        if (!rowLock)
            name = node.Arguments[1] is ConstantExpression { Value: string cteName }
                ? cteName : throw new InvalidOperationException("Expected a named CTE marker.");

        // Descend first: dependencies are assigned names before their consumers.
        if (Visit(node.Arguments[0]) is not ShapedQueryExpression shaped
            || shaped.QueryExpression is not SelectExpression select)
            throw new NotSupportedException("AsCte requires a translatable relational SELECT.");

        // Restrict locking to actual relational rows. In particular a CTE
        // reference itself cannot be locked; put the marker before AsCte.
        if (rowLock && (select.IsDistinct || select.GroupBy.Count != 0 || select.Having is not null
            || select.Tables.Count == 0 || select.Tables[0] is not TableExpression
            || select.Tables.Skip(1).Any(t => t is not (InnerJoinExpression { Table: TableExpression }
                or CrossJoinExpression { Table: TableExpression }))))
            throw new NotSupportedException("Row locking requires physical tables and optionally inner/cross joins; lock before AsCte, outer joins, grouping or set operations.");

        // Pushdown normally removes ORDER BY without LIMIT/OFFSET. Retain it
        // in a locked SELECT because it can determine lock acquisition order.
        var lockOrderings = rowLock ? select.Orderings.ToArray() : null;
        // EF generates the projection bindings and unique aliases itself.
        select.PushdownIntoSubquery();
        var inner = (SelectExpression)select.Tables.Single();
        var annotations = inner.GetAnnotations().ToDictionary(a => a.Name, StringComparer.Ordinal);
        if (rowLock)
        {
            annotations[RowLockMarker.ModeAnnotation] = new Annotation(RowLockMarker.ModeAnnotation,
                (int)((ConstantExpression)node.Arguments[1]).Value!);
            annotations[RowLockMarker.WaitAnnotation] = new Annotation(RowLockMarker.WaitAnnotation,
                (int)((ConstantExpression)node.Arguments[2]).Value!);
        }
        else
            annotations[AnnotationName] = new Annotation(AnnotationName, name);
        if (modification)
        {
            var operation = (string)((ConstantExpression)node.Arguments[2]).Value!;
            var entity = compilation.Model.FindEntityType((string)((ConstantExpression)node.Arguments[3]).Value!)!;
            annotations[DmlLowering.OperationAnnotation] = new Annotation(DmlLowering.OperationAnnotation, operation);
            annotations[DmlLowering.TableAnnotation] = new Annotation(DmlLowering.TableAnnotation, entity.GetTableName());
            if (entity.GetSchema() is string schema)
                annotations[DmlLowering.SchemaAnnotation] = new Annotation(DmlLowering.SchemaAnnotation, schema);
        }
        var marked = new SelectExpression(inner.Alias, inner.Tables.ToList(), inner.Predicate,
            inner.GroupBy.ToList(), inner.Having, inner.Projection.ToList(), inner.IsDistinct,
            lockOrderings?.ToList() ?? inner.Orderings.ToList(), inner.Offset, inner.Limit, inner.Tags.ToHashSet(),
            annotations, compilation.SqlAliasManager, isMutable: false);

        // VisitChildren updates the still-mutable outer SelectExpression in place
        // on EF9+ without touching its shaper or private fields.
        new ReplaceTable(inner, marked).Visit(select);
        return shaped;
    }

    private sealed class ReplaceTable(SelectExpression source, SelectExpression replacement) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
            => ReferenceEquals(node, source) ? replacement : base.VisitExtension(node);
    }
}

public sealed class CteTranslatingVisitorFactory(
    QueryableMethodTranslatingExpressionVisitorDependencies dependencies,
    RelationalQueryableMethodTranslatingExpressionVisitorDependencies relationalDependencies,
    INpgsqlSingletonOptions options) : IQueryableMethodTranslatingExpressionVisitorFactory
{
    public QueryableMethodTranslatingExpressionVisitor Create(QueryCompilationContext context)
        => new CteTranslatingVisitor(dependencies, relationalDependencies,
            (RelationalQueryCompilationContext)context, options);
}

public sealed class CtePostprocessorFactory(
    QueryTranslationPostprocessorDependencies dependencies,
    RelationalQueryTranslationPostprocessorDependencies relationalDependencies)
    : IQueryTranslationPostprocessorFactory
{
    public QueryTranslationPostprocessor Create(QueryCompilationContext context)
        => new Postprocessor(dependencies, relationalDependencies, (RelationalQueryCompilationContext)context);

    private sealed class Postprocessor(
        QueryTranslationPostprocessorDependencies dependencies,
        RelationalQueryTranslationPostprocessorDependencies relationalDependencies,
        RelationalQueryCompilationContext context)
        : NpgsqlQueryTranslationPostprocessor(dependencies, relationalDependencies, context)
    {
        protected override Expression Prune(Expression query) => new Pruner().Prune(query);
    }

    // Each occurrence of a CTE must expose the same complete projection, even
    // when different consumers reference different subsets of its columns.
    private sealed class Pruner : NpgsqlSqlTreePruner
    {
        protected override SelectExpression PruneSelect(SelectExpression select, bool preserveProjection)
        {
            if (select.FindAnnotation(DmlLowering.OperationAnnotation) is not null)
            {
                // Pushdown may add internal identifier columns which aren't
                // part of the returned image. Keep every marker, plus any
                // actually referenced projection (unsupported extras fail closed).
                var referenced = select.Alias is string alias
                    ? ReferencedColumnMap.GetValueOrDefault(alias) : null;
                var projection = select.Projection.Where(p => DmlSqlPlan.TryRead(p, out _)
                    || referenced?.Contains(p.Alias) == true).ToArray();
                select = select.Update(select.Tables, select.Predicate, select.GroupBy, select.Having,
                    projection, select.Orderings, select.Offset, select.Limit);
            }
            if (select.FindAnnotation(RowLockMarker.ModeAnnotation) is not null)
            {
                // A joined table can matter solely because its rows are locked.
                // Do not let EF prune such a table as an unused join.
                foreach (var table in select.Tables)
                {
                    var alias = table is JoinExpressionBase join ? join.Table.Alias : table.Alias;
                    if (alias is not null && !ReferencedColumnMap.ContainsKey(alias))
                        ReferencedColumnMap.Add(alias, new HashSet<string>(StringComparer.Ordinal));
                }
            }
            return base.PruneSelect(select, preserveProjection
                || select.FindAnnotation(CteTranslatingVisitor.AnnotationName) is not null
                || select.FindAnnotation(RowLockMarker.ModeAnnotation) is not null);
        }
    }
}
