using System.Linq.Expressions;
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
            => base.Process(new NameDefinitions().Visit(query)!);
    }

    private sealed class NameDefinitions : ExpressionVisitor
    {
        private readonly Dictionary<Expression, string> definitions = new(ExpressionEqualityComparer.Instance);

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (!Extensions.IsCteMarker(node))
                return base.VisitMethodCall(node);

            var source = Visit(node.Arguments[0])!;
            if (!definitions.TryGetValue(node, out var name))
            {
                name = $"__ef_cte_{definitions.Count}";
                definitions.Add(node, name);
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
        if (!node.Method.IsGenericMethod || node.Method.GetGenericMethodDefinition() != CteMarker.Method)
            return base.VisitMethodCall(node);

        if (node.Arguments[1] is not ConstantExpression { Value: string name })
            throw new InvalidOperationException("Expected a named CTE marker.");

        // Descend first: dependencies are assigned names before their consumers.
        if (Visit(node.Arguments[0]) is not ShapedQueryExpression shaped
            || shaped.QueryExpression is not SelectExpression select)
            throw new NotSupportedException("AsCte requires a translatable relational SELECT.");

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
