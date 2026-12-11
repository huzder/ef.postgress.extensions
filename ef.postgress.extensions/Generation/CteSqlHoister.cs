using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace ef.postgress.extensions.Generation;

// A fresh scope per generated command. EF has already translated, pruned,
// parameter-optimized and bound the shaper before we reach this boundary.
internal sealed class CteSqlHoister : ExpressionVisitor
{
    private readonly Dictionary<string, CteDefinitionExpression> definitions = new(StringComparer.Ordinal);
    private readonly List<CteDefinitionExpression> ordered = new();

    internal static WithBlockExpression? Rewrite(SelectExpression root)
    {
        var scope = new CteSqlHoister();
        var consumer = (SelectExpression)scope.Visit(root)!;
        if (scope.ordered.Count == 0)
            return null;
        new AliasCollector().Visit(consumer); // also reject physical-name collisions in the consumer
        return new WithBlockExpression(scope.ordered, new CteConsumerExpression(consumer));
    }

    protected override Expression VisitExtension(Expression node)
    {
        if (node is not SelectExpression select
            || select.FindAnnotation(CteTranslatingVisitor.AnnotationName)?.Value is not string name)
            return base.VisitExtension(node);

        if (select.Alias is not string alias)
            throw new InvalidOperationException("A CTE marker must be on an aliased subquery.");

        // Post-order: the same scope collects dependencies before this definition.
        var visited = (SelectExpression)base.VisitExtension(select);
        var body = visited.WithAlias(null!);
        if (!definitions.TryGetValue(name, out var existing))
        {
            ValidateUncorrelated(body);
            var statement = body.FindAnnotation(DmlLowering.OperationAnnotation)?.Value is DmlOperation operation
                ? (Expression)DmlSqlPlan.Build(body, operation) : body;
            var mode = body.FindAnnotation(CteTranslatingVisitor.MaterializationAnnotation)?.Value;
            var definition = new CteDefinitionExpression(name, statement, (CteMaterialization?)mode ?? CteMaterialization.Default);
            definitions.Add(name, definition);
            ordered.Add(definition);
        }
        else if (!(existing.Source switch
        {
            SelectExpression first => first.Projection.Select(p => p.Alias),
            DmlReturningExpression dml => dml.Returning.Select(p => p.Alias),
            _ => throw new InvalidOperationException("Unknown CTE definition.")
        }).SequenceEqual(body.Projection.Select(p => p.Alias)))
        {
            throw new NotSupportedException("Repeated CTE references must have the same projection.");
        }
        return new CteReferenceExpression(name, alias);
    }

    private static void ValidateUncorrelated(SelectExpression body)
    {
        var aliases = new AliasCollector();
        aliases.Visit(body);
        if (aliases.Columns.Except(aliases.Tables, StringComparer.Ordinal).Any())
            throw new NotSupportedException("A CTE definition cannot reference columns from its consumer.");
    }

    private sealed class AliasCollector : ExpressionVisitor
    {
        internal readonly HashSet<string> Tables = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Columns = new(StringComparer.Ordinal);
        protected override Expression VisitExtension(Expression node)
        {
            if (node is TableExpressionBase { Alias: string alias })
                Tables.Add(alias);
            if (node is ColumnExpression column)
                Columns.Add(column.TableAlias);
            if (node is TableExpression table && table.Name.StartsWith("__ef_cte_", StringComparison.Ordinal))
                throw new NotSupportedException("Physical table names beginning with __ef_cte_ are reserved in CTE queries.");
            return base.VisitExtension(node);
        }
    }
}
