using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace ef.postgress.extensions.Generation;

internal static class RowLockTargets
{
    internal static HashSet<string>? Resolve(SelectExpression select, Expression shaper, LambdaExpression? selector)
    {
        if (select.IsDistinct || select.GroupBy.Count != 0 || select.Having is not null || select.Tables.Count == 0)
            throw new NotSupportedException("Row locks require a SELECT over physical rows.");
        if (selector is null)
        {
            if (select.Tables[0] is not TableExpression || select.Tables.Skip(1).Any(t =>
                t is not (InnerJoinExpression { Table: TableExpression } or CrossJoinExpression { Table: TableExpression })
                || t is JoinExpressionBase { IsPrunable: true }))
                throw new NotSupportedException("Lock physical tables before composing, or select a physical target with a row-lock OF operator.");
            return null;
        }

        var selection = ReplacingExpressionVisitor.Replace(selector.Parameters[0], shaper, selector.Body);
        IReadOnlyList<Expression> entities = selection is NewExpression { Members: not null } tuple
            ? tuple.Arguments : [selection];
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in entities)
        {
            if (entity is not StructuralTypeShaperExpression { StructuralType: IEntityType, ValueBufferExpression: ProjectionBindingExpression binding }
                || select.GetProjection(binding) is not StructuralTypeProjectionExpression projection
                || projection.TableMap.Count != 1)
                throw new NotSupportedException("A row-lock target must select a mapped entity from a single physical table.");
            targets.Add(projection.TableMap.Values.Single());
        }

        var lockable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in select.Tables)
        {
#if !EFCORE9
            if (item is RightJoinExpression)
                lockable.Clear(); // Previous inputs are on the nullable side.
#endif
            if (item is LeftJoinExpression or OuterApplyExpression)
                continue;
            if ((item is JoinExpressionBase join ? join.Table : item) is TableExpression table)
                lockable.Add(table.Alias);
        }
        if (targets.Count == 0 || !targets.IsSubsetOf(lockable))
            throw new NotSupportedException("A row-lock OF target must be a physical table on a non-nullable side of the join.");
        return targets;
    }

    // Keep the marker on the physical relation so EF can rename its alias before SQL generation.
    internal static TableExpressionBase Mark(TableExpressionBase item, HashSet<string> targets)
    {
        var table = item is JoinExpressionBase join ? join.Table : item;
        if (table is not TableExpression physical || !targets.Contains(physical.Alias))
            return item;
        var marked = physical.AddAnnotation(RowLockMarker.TargetAnnotation, true);
        return item is JoinExpressionBase joined ? joined.Update(marked) : marked;
    }
}
