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
}
