using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace ef.postgress.extensions.Generation;

// Draft: consumes a finished SQL tree and produces one EF relational command.
// Keep all standard SQL and parameter handling in Npgsql's generator.
public sealed class PostgresQuerySqlGenerator(
    QuerySqlGeneratorDependencies dependencies,
    IRelationalTypeMappingSource typeMappingSource,
    bool reverseNullOrderingEnabled,
    Version postgresVersion)
    : NpgsqlQuerySqlGenerator(dependencies, typeMappingSource, reverseNullOrderingEnabled, postgresVersion)
{
    protected override void GenerateRootCommand(Expression queryExpression)
    {
        if (queryExpression is SelectExpression select && CteSqlHoister.Rewrite(select) is { } block)
        {
            GenerateTagsHeaderComment(select.Tags);
            Visit(block);
        }
        else if (queryExpression is WithBlockExpression or SourceModifiedExpression)
            Visit(queryExpression);
        else
            base.GenerateRootCommand(queryExpression);
    }

    protected override Expression VisitExtension(Expression expression) => expression switch
    {
        WithBlockExpression block => VisitWithBlock(block),
        CteDefinitionExpression definition => VisitDefinition(definition),
        CteConsumerExpression consumer => VisitConsumer(consumer),
        CteReferenceExpression reference => VisitReference(reference),
        ForUpdateExpression locked => VisitForUpdate(locked),
        UpdateReturningExpression update => VisitUpdateReturning(update),
        DmlReturningExpression dml => VisitDmlReturning(dml),
        _ => base.VisitExtension(expression)
    };

    private Expression VisitWithBlock(WithBlockExpression block)
    {
        Sql.Append("WITH ");
        for (var i = 0; i < block.Definitions.Count; i++)
        {
            if (i > 0) Sql.AppendLine(",");
            Visit(block.Definitions[i]);
        }

        Sql.AppendLine();
        Visit(block.Consumer);
        return block;
    }

    private Expression VisitDefinition(CteDefinitionExpression definition)
    {
        Sql.Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(definition.Name));
        Sql.AppendLine(definition.Mode switch
        {
            CteMaterialization.Materialized => " AS MATERIALIZED (",
            CteMaterialization.NotMaterialized => " AS NOT MATERIALIZED (",
            _ => " AS ("
        });
        using (Sql.Indent())
            Visit(definition.Source);
        Sql.AppendLine().Append(")");
        return definition;
    }

    protected override void GenerateTop(SelectExpression selectExpression)
    {
        if (selectExpression.FindAnnotation(DistinctOnQueryExpression.KeyCountAnnotation)?.Value is int count)
        {
            Sql.Append("DISTINCT ON (");
            for (var i = 0; i < count; i++)
            {
                if (i > 0) Sql.Append(", ");
                Visit(selectExpression.Orderings[i].Expression);
            }
            Sql.Append(") ");
        }
        base.GenerateTop(selectExpression);
    }

    private Expression VisitConsumer(CteConsumerExpression consumer)
    {
        Visit(consumer.Source);
        return consumer;
    }

    private Expression VisitReference(CteReferenceExpression reference)
    {
        Sql.Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(reference.Name))
            .Append(" AS ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(reference.Alias!));
        return reference;
    }

    protected override Expression VisitSelect(SelectExpression selectExpression)
    {
        if (selectExpression.FindAnnotation(RowLockMarker.ModeAnnotation)?.Value is not int mode)
            return base.VisitSelect(selectExpression);

        // Npgsql renders the closing parenthesis and alias itself for a
        // derived table. Emit the modifier INSIDE that boundary instead.
        var alias = selectExpression.Alias;
        if (alias is not null)
        {
            Sql.AppendLine("(");
            using (Sql.Indent())
                VisitLockedSelect(selectExpression.WithAlias(null!), (RowLockMode)mode);
            Sql.AppendLine().Append(") AS ").Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(alias));
        }
        else
            VisitLockedSelect(selectExpression, (RowLockMode)mode);
        return selectExpression;
    }

    private void VisitLockedSelect(SelectExpression select, RowLockMode mode)
    {
        if (select.IsDistinct || select.GroupBy.Count != 0 || select.Having is not null)
            throw new NotSupportedException("PostgreSQL row locks cannot be applied to grouped or distinct SELECTs.");
        base.VisitSelect(select);
        Sql.AppendLine().Append(mode switch
        {
            RowLockMode.Update => "FOR UPDATE",
            RowLockMode.NoKeyUpdate => "FOR NO KEY UPDATE",
            RowLockMode.Share => "FOR SHARE",
            RowLockMode.KeyShare => "FOR KEY SHARE",
            _ => throw new InvalidOperationException("Unknown row lock mode.")
        });
        if (select.FindAnnotation(RowLockMarker.TargetCountAnnotation)?.Value is int expected)
        {
            var aliases = select.Tables.Select(t => t is JoinExpressionBase join ? join.Table : t)
                .Where(t => t.FindAnnotation(RowLockMarker.TargetAnnotation) is not null)
                .Select(t => Dependencies.SqlGenerationHelper.DelimitIdentifier(t.Alias!)).ToArray();
            if (aliases.Length != expected)
                throw new InvalidOperationException("The row-lock target was lost during SQL translation.");
            Sql.Append(" OF ").Append(string.Join(", ", aliases));
        }
        Sql.Append((RowLockWait)(int)select.FindAnnotation(RowLockMarker.WaitAnnotation)!.Value! switch
        {
            RowLockWait.Wait => "",
            RowLockWait.NoWait => " NOWAIT",
            RowLockWait.SkipLocked => " SKIP LOCKED",
            _ => throw new InvalidOperationException("Unknown row lock wait behavior.")
        });
    }

    private Expression VisitForUpdate(ForUpdateExpression locked)
    {
        Visit(locked.Source);
        Sql.AppendLine().Append("FOR UPDATE");
        return locked;
    }

    private Expression VisitUpdateReturning(UpdateReturningExpression update)
    {
        Visit(update.Source);
        Sql.AppendLine().Append("RETURNING ");
        for (var i = 0; i < update.Returning.Count; i++)
        {
            if (i > 0) Sql.Append(", ");
            Visit(update.Returning[i]);
        }

        return update;
    }

    private Expression VisitDmlReturning(DmlReturningExpression dml)
    {
        var source = dml.Source;
        var helper = Dependencies.SqlGenerationHelper;
        var insert = dml is InsertReturningSqlExpression;
        var delete = dml is DeleteReturningSqlExpression;
        var both = dml is UpdateReturningSqlExpression { BothImages: true };
        if (both && postgresVersion.Major < 18)
            throw new NotSupportedException("UPDATE returning OLD/NEW requires PostgreSQL 18+. Configure SetPostgresVersion(18, 0).");

        var target = helper.DelimitIdentifier(dml.Table, dml.Schema);
        string alias;
        if (insert)
        {
            alias = "__ef_inserted";
            var values = dml.Returning.Where(p => p.Role == DmlValueRole.InsertValue).ToArray();
            Sql.Append("INSERT INTO ").Append(target).Append(" AS ").Append(helper.DelimitIdentifier(alias)).Append(" (");
            for (var i = 0; i < values.Length; i++)
            {
                if (i > 0) Sql.Append(", ");
                Sql.Append(helper.DelimitIdentifier(values[i].Column));
            }
            Sql.AppendLine(")");
            var input = source.Update(source.Tables, source.Predicate, source.GroupBy, source.Having,
                values.Select(p => new ProjectionExpression(p.Value, p.Column)).ToArray(),
                source.Orderings, source.Offset, source.Limit);
            Visit(input);
        }
        else
        {
            var keys = dml.Keys;
            var targetAlias = ((ColumnExpression)keys[0].Value).TableAlias;
            // Flatten inner/cross joins: preserve native target-row evaluation.
            var tables = source.Tables.Select(t => t is JoinExpressionBase join ? join.Table : t).ToArray();
            var targetTable = tables.OfType<TableExpression>().SingleOrDefault(t =>
                t.Alias == targetAlias && t.Name == dml.Table && t.Schema == dml.Schema);
            var direct = targetTable is not null
                && keys.All(k => k.Value is ColumnExpression c && c.TableAlias == targetAlias && c.Name == k.Column)
                && source.Tables.Skip(1).All(t => t is InnerJoinExpression or CrossJoinExpression);
            alias = direct ? targetAlias : "__ef_target";
            Sql.Append(delete ? "DELETE FROM " : "UPDATE ").Append(target)
                .Append(" AS ").Append(helper.DelimitIdentifier(alias));
            if (!delete)
            {
                Sql.AppendLine().Append("SET ");
                var setters = dml.Returning.Where(p => p.Role == DmlValueRole.Assignment).ToArray();
                for (var i = 0; i < setters.Length; i++)
                {
                    if (i > 0) Sql.Append(", ");
                    Sql.Append(helper.DelimitIdentifier(setters[i].Column)).Append(" = ");
                    if (direct)
                        Visit(setters[i].Value);
                    else
                        Sql.Append(helper.DelimitIdentifier("__ef_source")).Append(".")
                            .Append(helper.DelimitIdentifier(setters[i].Alias));
                }
            }

            if (direct)
            {
                var others = tables.Where(t => !ReferenceEquals(t, targetTable)).ToArray();
                if (others.Length > 0)
                {
                    Sql.AppendLine().Append(delete ? "USING " : "FROM ");
                    for (var i = 0; i < others.Length; i++)
                    {
                        if (i > 0) Sql.Append(", ");
                        Visit(others[i]);
                    }
                }
                var predicates = source.Tables.OfType<InnerJoinExpression>().Select(t => t.JoinPredicate).ToList();
                if (source.Predicate is not null) predicates.Add(source.Predicate);
                for (var i = 0; i < predicates.Count; i++)
                {
                    if (i == 0) Sql.AppendLine().Append("WHERE ");
                    else Sql.Append(" AND ");
                    Sql.Append("(");
                    Visit(predicates[i]);
                    Sql.Append(")");
                }
            }
            else
            {
                // Preserve outer joins or derived sources in a keyed SELECT.
                var input = source.Update(source.Tables, source.Predicate, source.GroupBy, source.Having,
                    dml.Returning.Where(p => p.Role is DmlValueRole.Key or DmlValueRole.Assignment)
                        .Select(p => new ProjectionExpression(p.Value, p.Alias)).ToArray(),
                    source.Orderings, source.Offset, source.Limit);
                Sql.AppendLine().Append(delete ? "USING (" : "FROM (").AppendLine();
                using (Sql.Indent()) Visit(input);
                Sql.AppendLine().Append(") AS ").Append(helper.DelimitIdentifier("__ef_source"));
                for (var i = 0; i < keys.Count; i++)
                {
                    if (i == 0) Sql.AppendLine().Append("WHERE ");
                    else Sql.Append(" AND ");
                    Sql.Append(helper.DelimitIdentifier(alias)).Append(".").Append(helper.DelimitIdentifier(keys[i].Column))
                        .Append(" = ").Append(helper.DelimitIdentifier("__ef_source")).Append(".")
                        .Append(helper.DelimitIdentifier(keys[i].Alias));
                }
            }
        }

        Sql.AppendLine().Append("RETURNING ");
        if (both)
            Sql.Append("WITH (OLD AS __ef_old, NEW AS __ef_new) ");
        for (var i = 0; i < dml.Returning.Count; i++)
        {
            if (i > 0) Sql.Append(", ");
            var p = dml.Returning[i];
            var image = both ? p.Role == DmlValueRole.Previous ? "__ef_old" : "__ef_new" : alias;
            Sql.Append(helper.DelimitIdentifier(image)).Append(".")
                .Append(helper.DelimitIdentifier(p.Column)).Append(" AS ").Append(helper.DelimitIdentifier(p.Alias));
        }
        return dml;
    }
}
