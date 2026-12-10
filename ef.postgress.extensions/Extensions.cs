using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;

namespace ef.postgress.extensions;

public static partial class Extensions
{
    /// <summary>Marks this query as a nonrecursive CTE in the final SQL statement.</summary>
    public static IQueryable<T> AsCte<T>(this IQueryable<T> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Provider is not IAsyncQueryProvider)
            throw new NotSupportedException("AsCte requires an EF Core query provider.");
        if (query.Expression is MethodCallExpression call && IsCteMarker(call))
            return query;
        var method = ((Func<IQueryable<T>, IQueryable<T>>)AsCte<T>).Method;
        return query.Provider.CreateQuery<T>(Expression.Call(method, query.Expression));
    }

    internal static bool IsCteMarker(MethodCallExpression call)
        => call.Method.DeclaringType == typeof(Extensions)
            && call.Method.Name == nameof(AsCte) && call.Arguments.Count == 1;

    // A row marker for use inside a query projection, not a CLR operation.
    public static T ForUpdate<T>(this T row)
        => throw QueryableBuilderExecution.NotSupported();

    public static SourceModifiedQueryable<T> AsForUpdate<T>(this IQueryable<T> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var method = ((Func<IQueryable<T>, SourceModifiedQueryable<T>>)AsForUpdate<T>).Method;
        return new(Expression.Call(method, query.Expression));
    }

    public static SourceModifiedQueryable<ReturningUpdate<T>> AsReturningUpdate<T>(
        this IQueryable<T> query,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(setters);
        var method = ((Func<IQueryable<T>, Expression<Func<UpdateSetters<T>, UpdateSetters<T>>>,
            SourceModifiedQueryable<ReturningUpdate<T>>>)AsReturningUpdate<T>).Method;
        return new(Expression.Call(method, query.Expression, Expression.Quote(setters)));
    }

    public static SourceModifiedQueryable<TEntity> AsReturningInsert<TSource, TEntity>(
        this IQueryable<TSource> query,
        IQueryable<TEntity> target,
        Expression<Func<TSource, TEntity>> values)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(values);
        var method = ((Func<IQueryable<TSource>, IQueryable<TEntity>, Expression<Func<TSource, TEntity>>,
            SourceModifiedQueryable<TEntity>>)AsReturningInsert<TSource, TEntity>).Method;
        return new(Expression.Call(method, query.Expression, target.Expression, Expression.Quote(values)));
    }
}
