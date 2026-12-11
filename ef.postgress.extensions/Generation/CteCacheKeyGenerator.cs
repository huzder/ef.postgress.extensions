using System.Linq.Expressions;
using ef.postgress.extensions.Syntax;
using Microsoft.EntityFrameworkCore.Query;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace ef.postgress.extensions.Generation;

public sealed class CteCacheKeyGenerator(CompiledQueryCacheKeyGeneratorDependencies dependencies,
    RelationalCompiledQueryCacheKeyGeneratorDependencies relationalDependencies)
    : NpgsqlCompiledQueryCacheKeyGenerator(dependencies, relationalDependencies)
{
    public override object GenerateCacheKey(Expression query, bool async)
        => base.GenerateCacheKey(new Slots().Visit(query)!, async);

    // The cache key records which uses refer to the same definition, independently
    // of the CLR objects allocated when an application reconstructs the query.
    private sealed class Slots : ExpressionVisitor
    {
        private readonly Dictionary<object, int> slots = new(ReferenceEqualityComparer.Instance);
        protected override Expression VisitExtension(Expression node)
        {
            var visited = base.VisitExtension(node);
            if (visited is not ICteIdentity cte) return visited;
            if (!slots.TryGetValue(cte.Identity, out var slot))
            {
                slot = slots.Count;
                slots.Add(cte.Identity, slot);
            }
            return cte.WithCacheSlot(slot);
        }
    }
}
