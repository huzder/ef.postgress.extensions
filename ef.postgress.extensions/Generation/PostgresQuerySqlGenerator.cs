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
        Sql.AppendLine(" AS (");
        using (Sql.Indent())
            Visit(definition.Source);
        Sql.AppendLine().Append(")");
        return definition;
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
        var operation = dml.Operation;
        var insert = operation == nameof(DmlMarkers.Insert);
        var delete = operation == nameof(DmlMarkers.Delete);
        var both = operation == nameof(DmlMarkers.Update);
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
            alias = source.Tables.Single().Alias!;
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
                    Visit(setters[i].Value);
                }
            }
            if (source.Predicate is not null)
            {
                Sql.AppendLine().Append("WHERE ");
                Visit(source.Predicate);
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
