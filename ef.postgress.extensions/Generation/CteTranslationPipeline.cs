using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace ef.postgress.extensions.Generation;

// Keep the complete CTE body in a standard EF SelectExpression until the SQL
// generator. Only the name is metadata; parameters and SQL nodes stay visitable.
internal sealed class CteTranslatingVisitor : NpgsqlQueryableMethodTranslatingExpressionVisitor
{
    internal const string AnnotationName = "PostgresExtensions:Cte";
    private readonly RelationalQueryCompilationContext compilation;
    private readonly Dictionary<Expression, string> scope;

    internal CteTranslatingVisitor(
        QueryableMethodTranslatingExpressionVisitorDependencies dependencies,
        RelationalQueryableMethodTranslatingExpressionVisitorDependencies relationalDependencies,
        RelationalQueryCompilationContext compilation,
        INpgsqlSingletonOptions options)
        : base(dependencies, relationalDependencies, compilation, options)
    {
        this.compilation = compilation;
        scope = new(ExpressionEqualityComparer.Instance);
    }

    private CteTranslatingVisitor(CteTranslatingVisitor parent) : base(parent)
    {
        compilation = parent.compilation;
        scope = parent.scope;
    }

    protected override QueryableMethodTranslatingExpressionVisitor CreateSubqueryVisitor()
        => new CteTranslatingVisitor(this);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (!Extensions.IsCteMarker(node))
            return base.VisitMethodCall(node);

        // Descend first: dependencies are assigned names before their consumers.
        if (Visit(node.Arguments[0]) is not ShapedQueryExpression shaped
            || shaped.QueryExpression is not SelectExpression select)
            throw new NotSupportedException("AsCte requires a translatable relational SELECT.");

        if (!scope.TryGetValue(node, out var name))
        {
            name = $"__ef_cte_{scope.Count}";
            scope.Add(node, name);
        }

        // EF generates the projection bindings and unique aliases itself.
        select.PushdownIntoSubquery();
        var inner = (SelectExpression)select.Tables.Single();
        var annotations = inner.GetAnnotations().ToDictionary(a => a.Name, StringComparer.Ordinal);
        annotations[AnnotationName] = new Annotation(AnnotationName, name);
        var marked = new SelectExpression(inner.Alias, inner.Tables.ToList(), inner.Predicate,
            inner.GroupBy.ToList(), inner.Having, inner.Projection.ToList(), inner.IsDistinct,
            inner.Orderings.ToList(), inner.Offset, inner.Limit, inner.Tags.ToHashSet(),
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
            => base.PruneSelect(select, preserveProjection
                || select.FindAnnotation(CteTranslatingVisitor.AnnotationName) is not null);
    }
}
