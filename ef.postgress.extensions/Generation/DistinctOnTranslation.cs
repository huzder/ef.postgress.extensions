using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.Extensions.Logging;

namespace ef.postgress.extensions.Generation;

internal sealed class DistinctOnQueryExpression(Expression source, LambdaExpression key, bool postgresOrder)
    : RelationalQuerySyntax(source, key.Parameters[0].Type)
{
    internal const string KeyCountAnnotation = "PostgresExtensions:DistinctOnKeyCount";
    internal LambdaExpression Key { get; } = key;
    internal bool RequiresKeyPrefix { get; } = postgresOrder;
    internal override ShapedQueryExpression Accept(CteTranslatingVisitor visitor) => visitor.TranslateDistinctOn(this);
}

internal sealed partial class CteTranslatingVisitor
{
    internal ShapedQueryExpression TranslateDistinctOn(DistinctOnQueryExpression syntax)
    {
        if (Visit(syntax.Source) is not ShapedQueryExpression { QueryExpression: SelectExpression select } shaped)
            throw new NotSupportedException("DISTINCT ON requires a relational SELECT.");
        // First apply operations that change the input rows (e.g. Take before DistinctBy).
        if (select.Limit is not null || select.Offset is not null || select.IsDistinct || select.GroupBy.Count != 0)
            select.PushdownIntoSubquery();
        var key = ReplacingExpressionVisitor.Replace(syntax.Key.Parameters[0], shaped.ShaperExpression, syntax.Key.Body);
        IReadOnlyList<Expression> fields = key is NewExpression composite ? composite.Arguments : [key];
        var keys = fields.Select(field => TranslateExpression(field)
                ?? throw new NotSupportedException("Every DISTINCT ON key component must translate to SQL."))
            .Where(sql => sql is not (SqlConstantExpression or SqlParameterExpression)).Distinct().ToArray();
        var ordering = select.Orderings.ToArray();
        if (ordering.Length == 0)
            compilation.Logger.Logger.LogWarning("Without OrderBy, the first row selected for each DISTINCT ON key is unspecified.");
        if (keys.Length == 0)
        {
            // Every row has the same key. A bare integer in ORDER BY would be a projection ordinal.
            var sql = RelationalDependencies.SqlExpressionFactory;
            select.ApplyLimit(sql.ApplyDefaultTypeMapping(sql.Constant(1))!);
            select.PushdownIntoSubquery();
            return shaped;
        }

        var varyingOrder = ordering.Where(o => o.Expression is not (SqlConstantExpression or SqlParameterExpression)).ToArray();
        var prefix = varyingOrder.TakeWhile(o => keys.Contains(o.Expression)).ToList();
        if (syntax.RequiresKeyPrefix && prefix.Count < varyingOrder.Length
            && keys.Any(k => !prefix.Any(o => o.Expression.Equals(k))))
            throw new NotSupportedException("DISTINCT ON requires its keys to be the leftmost ORDER BY expressions, before tie-breakers.");

        // PostgreSQL uses key order to form groups. Within a group, LINQ's original order chooses the winner.
        foreach (var component in keys.Where(k => !prefix.Any(o => o.Expression.Equals(k))))
            prefix.Add(new OrderingExpression(component, true));
        var orderings = prefix.Concat(varyingOrder.Where(o => !keys.Contains(o.Expression))).ToArray();

        // Push down while the original order is still on the SELECT: EF lifts that order to the
        // consumer for DistinctBy().Take(), independently of the native grouping order inside.
        select.PushdownIntoSubquery();
        var inner = (SelectExpression)select.Tables.Single();
        var annotations = inner.GetAnnotations().ToDictionary(a => a.Name, StringComparer.Ordinal);
        const string keyCount = DistinctOnQueryExpression.KeyCountAnnotation;
        annotations[keyCount] = new Annotation(keyCount, prefix.Count);
        var marked = new SelectExpression(inner.Alias, inner.Tables.ToList(), inner.Predicate, inner.GroupBy.ToList(),
            inner.Having, inner.Projection.ToList(), inner.IsDistinct, orderings.ToList(), inner.Offset, inner.Limit,
            inner.Tags.ToHashSet(), annotations, compilation.SqlAliasManager, isMutable: false);
        new ReplaceTable(inner, marked).Visit(select);
        return shaped;
    }
}
