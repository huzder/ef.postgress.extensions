using System.Collections.ObjectModel;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace ef.postgress.extensions.Generation;

// Explicit translation entry point. The root remains a block, not an IQueryable.
public sealed record CteCommand(IRelationalCommand Command, IReadOnlyDictionary<string, object?> ParameterValues)
{
    public string CommandText => Command.CommandText;
}

public static class CteCommandExtensions
{
    public static CteCommand ToCteCommand<TIn, TOut>(
        this RootTableExpressionQueryable<TIn, TOut> query, DbContext context)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return new CteCommandTranslator(context).Translate(query.Expression);
    }
}

internal sealed class CteCommandTranslator(DbContext context)
{
    private readonly Dictionary<ParameterExpression, Expression> references = new();
    private readonly Dictionary<string, string> referenceNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object?> parameters = new(StringComparer.Ordinal);

    internal CteCommand Translate(MethodCallExpression root)
    {
        var definitions = new List<CteDefinitionExpression>();
        var call = root;
        while (IsMarker(call, definitions.Count == 0 ? nameof(Extensions.ToCte) : nameof(Extensions.AsCte), 2))
        {
            var lambda = (LambdaExpression)((UnaryExpression)call.Arguments[1]).Operand;
            var reference = lambda.Parameters.Single();
            var name = $"__ef_cte_{definitions.Count}";
            var elementType = reference.Type.GetGenericArguments()[0];
            var entity = context.Model.FindEntityType(elementType)
                ?? throw new NotSupportedException("The SQL draft supports mapped entity CTE definitions only.");

            // A reference must expose precisely the mapped columns of a single table.
            // Never reapply global filters to a previously defined CTE.
            if (entity.BaseType is not null || entity.GetDerivedTypes().Any()
                || entity.GetQueryFilter() is not null || entity.GetNavigations().Any(n => n.TargetEntityType.IsOwned())
                || entity.GetTableName() is not string tableName
                || context.Model.GetEntityTypes().Any(e => e.GetTableName() == name))
                throw new NotSupportedException("CTEs require a single-table entity without inheritance, owned navigations or global filters.");

            var source = TranslateSelect(call.Arguments[0], definitions.Count, out var shaped);
            if (shaped.ShaperExpression is not StructuralTypeShaperExpression)
                throw new NotSupportedException("A CTE definition must project a mapped entity directly.");
            var table = StoreObjectIdentifier.Table(tableName, entity.GetSchema());
            var required = entity.GetProperties().Select(p => p.GetColumnName(table)).ToArray();
            if (required.Any(column => column is null || !source.Projection.Any(p => p.Alias == column)))
                throw new NotSupportedException("The CTE projection does not expose all mapped entity columns.");

            definitions.Add(new CteDefinitionExpression(name, source));

            // Let EF perform normal entity/column binding using its existing raw-SQL
            // query root. Replace that temporary table node after EF postprocessing.
            var marker = $"SELECT * FROM \"{name}\"";
            referenceNames.Add(marker, name);
            references.Add(reference, new FromSqlQueryRootExpression(entity, marker,
                Expression.Constant(Array.Empty<object>(), typeof(object[]))));
            call = lambda.Body as MethodCallExpression
                ?? throw new NotSupportedException("A CTE continuation must be a direct marker call.");
        }

        if (definitions.Count == 0 || !IsMarker(call, nameof(Extensions.Consume), 1))
            throw new NotSupportedException("Expected a root CTE, zero or more sub-CTEs and a final consumer.");

        var final = TranslateSelect(call.Arguments[0], definitions.Count, out _);
        var block = new WithBlockExpression(definitions, new CteConsumerExpression(final));
        var generator = context.GetService<IQuerySqlGeneratorFactory>().Create();
        if (generator is not PostgresQuerySqlGenerator)
            throw new InvalidOperationException("Register PostgresQuerySqlGeneratorFactory with ReplaceService.");

        var command = generator.GetCommand(block);
        return new CteCommand(command, new ReadOnlyDictionary<string, object?>(parameters));
    }

    private SelectExpression TranslateSelect(Expression source, int index, out ShapedQueryExpression shaped)
    {
        source = new ReferenceSubstitution(references).Visit(source)!;
        // Extract captured values once for this statement; names must be unique across
        // independently translated statements in the resulting relational command.
        var localParameters = new Dictionary<string, object?>();
        var compiler = context.GetService<IQueryCompiler>() as QueryCompiler
            ?? throw new NotSupportedException("The draft requires the EF QueryCompiler.");
        source = compiler.ExtractParameters(source, localParameters,
            context.GetService<IDiagnosticsLogger<DbLoggerCategory.Query>>());
        var names = localParameters.Keys.ToDictionary(key => key, key => $"cte{index}_{key}");
        source = new ParameterRenaming(names).Visit(source)!;
        localParameters = localParameters.ToDictionary(p => names[p.Key], p => p.Value);

        var compilation = context.GetService<IQueryCompilationContextFactory>().Create(false);
        source = context.GetService<IQueryTranslationPreprocessorFactory>().Create(compilation).Process(source);
        var translated = context.GetService<IQueryableMethodTranslatingExpressionVisitorFactory>()
            .Create(compilation).Translate(source);
        translated = context.GetService<IQueryTranslationPostprocessorFactory>().Create(compilation).Process(translated);
        shaped = translated as ShapedQueryExpression
            ?? throw new NotSupportedException("Expected a relational SELECT.");
        if (shaped.QueryExpression is not SelectExpression select || select.Alias is not null)
            throw new NotSupportedException("Expected an unaliased relational SELECT.");

        // Preserve Npgsql null semantics and parameter expansion before replacing
        // the provider's temporary raw-SQL reference with our CTE table node.
        var options = RelationalOptionsExtension.Extract(context.GetService<IDbContextOptions>());
        var processor = context.GetService<IRelationalParameterBasedSqlProcessorFactory>()
            .Create(new RelationalParameterBasedSqlProcessorParameters(
                options.UseRelationalNulls, options.ParameterizedCollectionMode));
        select = (SelectExpression)processor.Process(select, localParameters, out _);
        foreach (var (key, value) in localParameters)
            parameters.Add(key, value);
        return (SelectExpression)new ReferenceTableRewriter(referenceNames).Visit(select)!;
    }

    private static bool IsMarker(MethodCallExpression call, string name, int arity)
        => call.Method.DeclaringType == typeof(Extensions) && call.Method.Name == name
            && call.Arguments.Count == arity;

    private sealed class ReferenceSubstitution(Dictionary<ParameterExpression, Expression> references)
        : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
            => references.TryGetValue(node, out var replacement) ? replacement : node;
    }

    // Preserve the EF parameter metadata, including its experimental nullability flag.
#pragma warning disable EF9100
    private sealed class ParameterRenaming(Dictionary<string, string> names) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
            => node is QueryParameterExpression parameter && names.TryGetValue(parameter.Name, out var name)
                ? new QueryParameterExpression(name, parameter.Type, parameter.TranslationMode,
                    parameter.IsNonNullableReferenceType)
                : base.VisitExtension(node);
    }

#pragma warning restore EF9100

    private sealed class ReferenceTableRewriter(Dictionary<string, string> names) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
        {
            if (node is FromSqlExpression raw && names.TryGetValue(raw.Sql, out var name))
                return new CteReferenceExpression(name, raw.Alias!);
            if (node is FromSqlExpression)
                throw new NotSupportedException("User-supplied FromSql sources are not supported by the CTE draft.");
            return base.VisitExtension(node);
        }
    }
}
