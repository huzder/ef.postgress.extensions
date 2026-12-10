using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace ef.postgress.extensions.Generation;

// Final SQL AST node, created only after EF has finished SQL processing.
internal sealed class DmlReturningExpression(
    string operation, string table, string? schema, SelectExpression source,
    IReadOnlyList<DmlProjection> returning) : SourceModifiedExpression
{
    internal string Operation { get; } = operation;
    internal string Table { get; } = table;
    internal string? Schema { get; } = schema;
    internal SelectExpression Source { get; } = source;
    internal IReadOnlyList<DmlProjection> Returning { get; } = returning;
    internal IReadOnlyList<DmlProjection> Keys => Returning.Where(p => p.Role == DmlValueRole.Key).ToArray();
}

internal sealed record DmlProjection(string Column, string Alias, DmlValueRole Role, SqlExpression Value);

internal static class DmlSqlPlan
{
    internal const string Prefix = "__ef_dml_value_";

    internal static bool TryRead(ProjectionExpression projection, out DmlProjection value)
    {
        if (projection.Expression is SqlFunctionExpression { Arguments: { Count: 2 } args } function
            && function.Name.StartsWith(Prefix, StringComparison.Ordinal)
            && int.TryParse(function.Name[Prefix.Length..], out var role)
            && args[0] is SqlConstantExpression { Value: string column })
        {
            value = new(column, projection.Alias, (DmlValueRole)role, args[1]);
            return true;
        }
        value = null!;
        return false;
    }

    internal static DmlReturningExpression Build(SelectExpression body, string operation)
    {
        var table = (string)body.FindAnnotation(DmlLowering.TableAnnotation)!.Value!;
        var schema = body.FindAnnotation(DmlLowering.SchemaAnnotation)?.Value as string;
        var returning = new List<DmlProjection>();
        foreach (var projection in body.Projection)
        {
            if (TryRead(projection, out var value))
                returning.Add(value);
            else
                throw new NotSupportedException("RETURNING cannot expose additional source columns. Use a flat scalar projection.");
        }

        if (returning.Count == 0)
            throw new InvalidOperationException("RETURNING must preserve its complete row image.");

        if (operation != nameof(DmlMarkers.Insert))
        {
            if (body.IsDistinct || body.GroupBy.Count != 0 || body.Having is not null
                || body.Limit is not null || body.Offset is not null || body.Orderings.Count != 0)
                throw new NotSupportedException("UPDATE/DELETE RETURNING does not support grouping, DISTINCT, ordering or pagination.");
            var keys = returning.Where(p => p.Role == DmlValueRole.Key).ToArray();
            if (keys.Length == 0 || keys.Any(k => k.Value is not ColumnExpression))
                throw new NotSupportedException("UPDATE/DELETE must select an existing entity with mapped key columns.");
        }
        if (operation == nameof(DmlMarkers.Insert) && body.IsDistinct)
            throw new NotSupportedException("DISTINCT must be applied to the INSERT source before projecting values.");

        return new(operation, table, schema, body, returning.AsReadOnly());
    }
}
