using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace ef.postgress.extensions.Generation;

// Keep version-specific EF API calls here, not in the CTE grammar or SQL generator.
internal static class EfCompatibility
{
    internal static bool HasQueryFilters(IEntityType entity)
    {
#if EFCORE9
        return entity.GetQueryFilter() is not null;
#else
        return entity.GetDeclaredQueryFilters().Count != 0;
#endif
    }

    internal static (Expression Source, Dictionary<string, object?> Values) ExtractParameters(
        DbContext context, Expression source, int index)
    {
        var compiler = context.GetService<IQueryCompiler>() as QueryCompiler
            ?? throw new NotSupportedException("The draft requires the EF QueryCompiler.");
        var logger = context.GetService<IDiagnosticsLogger<DbLoggerCategory.Query>>();
#if EFCORE9
        var queryContext = context.GetService<IQueryContextFactory>().Create();
        source = compiler.ExtractParameters(source, queryContext, logger);
        var values = queryContext.ParameterValues;
        // EF9 identifies captured parameters by the reserved "__" prefix.
        var names = values.Keys.ToDictionary(key => key, key => $"__cte{index}_{key}");
#else
        var values = new Dictionary<string, object?>();
        source = compiler.ExtractParameters(source, values, logger);
        var names = values.Keys.ToDictionary(key => key, key => $"cte{index}_{key}");
#endif
        source = new ParameterRenaming(names).Visit(source)!;
        return (source, values.ToDictionary(p => names[p.Key], p => p.Value));
    }

    internal static SelectExpression ProcessSql(DbContext context, QueryCompilationContext compilation,
        SelectExpression select, Dictionary<string, object?> values)
    {
        var options = RelationalOptionsExtension.Extract(context.GetService<IDbContextOptions>());
        var factory = context.GetService<IRelationalParameterBasedSqlProcessorFactory>();
#if EFCORE9
        var processor = factory.Create(new RelationalParameterBasedSqlProcessorParameters(
            options.UseRelationalNulls, compilation.ParametersToConstantize.ToHashSet()));
        return (SelectExpression)processor.Optimize(select, values, out _);
#else
        var processor = factory.Create(new RelationalParameterBasedSqlProcessorParameters(
            options.UseRelationalNulls, options.ParameterizedCollectionMode));
        return (SelectExpression)processor.Process(select, values, out _);
#endif
    }

#pragma warning disable EF9100
    private sealed class ParameterRenaming(Dictionary<string, string> names) : ExpressionVisitor
    {
#if EFCORE9
        private readonly Dictionary<ParameterExpression, ParameterExpression> replacements = new();

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node.Name is not string key || !names.TryGetValue(key, out var name))
                return node;
            if (!replacements.TryGetValue(node, out var replacement))
                replacements.Add(node, replacement = Expression.Parameter(node.Type, name));
            return replacement;
        }
#else
        protected override Expression VisitExtension(Expression node)
            => node is QueryParameterExpression parameter && names.TryGetValue(parameter.Name, out var name)
                ? new QueryParameterExpression(name, parameter.Type, parameter.TranslationMode,
                    parameter.IsNonNullableReferenceType)
                : base.VisitExtension(node);
#endif
    }
#pragma warning restore EF9100
}
