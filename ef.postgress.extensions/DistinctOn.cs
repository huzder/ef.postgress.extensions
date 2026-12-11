using System.Linq.Expressions;

namespace ef.postgress.extensions;

public static partial class Extensions
{
    /// <summary>Selects the first row for each key using PostgreSQL DISTINCT ON.
    /// An explicit ordering must start with the key expressions before any tie-breakers.</summary>
    public static IQueryable<T> DistinctOn<T, TKey>(this IQueryable<T> query, Expression<Func<T, TKey>> keySelector)
    {
        var provider = RequireEf(query);
        ArgumentNullException.ThrowIfNull(keySelector);
        var method = ((Func<IQueryable<T>, Expression<Func<T, TKey>>, IQueryable<T>>)DistinctOn).Method;
        return provider.CreateQuery<T>(Expression.Call(method, query.Expression, Expression.Quote(keySelector)));
    }
}
