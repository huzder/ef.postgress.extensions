using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using ef.postgress.extensions.Generation;

namespace ef.postgress.extensions;

public static partial class Extensions
{
    /// <summary>Marks this query as a nonrecursive CTE in the final SQL statement.</summary>
    public static IQueryable<T> AsCte<T>(this IQueryable<T> query)
    {
        RequireEf(query);
        if (query.Expression is MethodCallExpression call && IsCteMarker(call))
            return query;
        return query.Provider.CreateQuery<T>(CteMarker.Create<T>(query.Expression));
    }

    internal static bool IsCteMarker(MethodCallExpression call)
        => (call.Method.DeclaringType == typeof(Extensions)
            && call.Method.Name == nameof(AsCte) && call.Arguments.Count == 1)
            || CteMarker.IsMarker(call);

    /// <summary>Updates matching rows and returns both row images (PostgreSQL 18+).</summary>
    public static IQueryable<ReturningUpdate<T>> AsReturningUpdate<T>(
        this IQueryable<T> query,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters)
        => DmlQuery<T, ReturningUpdate<T>>(query, setters, DmlMarkers.Update<T>, BothImagesLowering<T, T>.Direct);

    /// <summary>Updates matching rows and returns the updated image.</summary>
    public static IQueryable<T> AsReturningUpdateNew<T>(
        this IQueryable<T> query,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters)
        => DmlQuery<T, T>(query, setters, DmlMarkers.UpdateNew<T>, SingleImageLowering<T, T>.Update);

    /// <summary>Deletes matching rows and returns the deleted image.</summary>
    public static IQueryable<T> AsReturningDelete<T>(this IQueryable<T> query)
    {
        RequireEf(query);
        var method = ((Func<IQueryable<T>, string, DmlLowering, IQueryable<T>>)DmlMarkers.Delete<T>).Method;
        return query.Provider.CreateQuery<T>(Expression.Call(method, query.Expression, Identity(),
            Builder(SingleImageLowering<T, T>.Delete)));
    }

    /// <summary>Updates a selected entity using values from the complete joined row.</summary>
    public static IQueryable<ReturningUpdate<TEntity>> AsReturningUpdate<TSource, TEntity>(
        this IQueryable<TSource> query, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters)
        => JoinedDmlQuery<TSource, TEntity, ReturningUpdate<TEntity>>(query, target, setters,
            DmlMarkers.UpdateJoined<TSource, TEntity>, BothImagesLowering<TSource, TEntity>.Joined);

    public static IQueryable<TEntity> AsReturningUpdateNew<TSource, TEntity>(
        this IQueryable<TSource> query, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters)
        => JoinedDmlQuery<TSource, TEntity, TEntity>(query, target, setters,
            DmlMarkers.UpdateNewJoined<TSource, TEntity>, SingleImageLowering<TSource, TEntity>.UpdateJoined);

    public static IQueryable<TEntity> AsReturningDelete<TSource, TEntity>(
        this IQueryable<TSource> query, Expression<Func<TSource, TEntity>> target)
    {
        RequireEf(query);
        ArgumentNullException.ThrowIfNull(target);
        var method = ((Func<IQueryable<TSource>, Expression<Func<TSource, TEntity>>, string,
            DmlLowering, IQueryable<TEntity>>)DmlMarkers.DeleteJoined<TSource, TEntity>).Method;
        return query.Provider.CreateQuery<TEntity>(Expression.Call(method, query.Expression,
            Expression.Quote(target), Identity(), Builder(SingleImageLowering<TSource, TEntity>.DeleteJoined)));
    }

    private static IQueryable<TResult> JoinedDmlQuery<TSource, TEntity, TResult>(
        IQueryable<TSource> query, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters,
        Func<IQueryable<TSource>, Expression<Func<TSource, TEntity>>,
            Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>>,
            string, DmlLowering, IQueryable<TResult>> marker, DmlLowering builder)
    {
        RequireEf(query);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(setters);
        return query.Provider.CreateQuery<TResult>(Expression.Call(marker.Method, query.Expression,
            Expression.Quote(target), Expression.Quote(setters), Identity(), Builder(builder)));
    }

    /// <summary>Inserts projected values into a mapped target and returns inserted rows.</summary>
    public static IQueryable<TEntity> AsReturningInsert<TSource, TEntity>(
        this IQueryable<TSource> query,
        IQueryable<TEntity> target,
        Expression<Func<TSource, TEntity>> values)
    {
        RequireEf(query);
        RequireEf(target);
        ArgumentNullException.ThrowIfNull(values);
        if (!ReferenceEquals(query.Provider, target.Provider))
            throw new ArgumentException("INSERT source and target must belong to the same EF context.");
        var method = ((Func<IQueryable<TSource>, IQueryable<TEntity>, Expression<Func<TSource, TEntity>>,
            string, DmlLowering, IQueryable<TEntity>>)DmlMarkers.Insert<TSource, TEntity>).Method;
        return query.Provider.CreateQuery<TEntity>(Expression.Call(method, query.Expression,
            target.Expression, Expression.Quote(values), Identity(),
            Builder(SingleImageLowering<TSource, TEntity>.Insert)));
    }

    private static IQueryable<TResult> DmlQuery<T, TResult>(IQueryable<T> query,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters,
        Func<IQueryable<T>, Expression<Func<UpdateSetters<T>, UpdateSetters<T>>>, string, DmlLowering, IQueryable<TResult>> marker,
        DmlLowering builder)
    {
        RequireEf(query);
        ArgumentNullException.ThrowIfNull(setters);
        return query.Provider.CreateQuery<TResult>(
            Expression.Call(marker.Method, query.Expression, Expression.Quote(setters), Identity(), Builder(builder)));
    }

    private static void RequireEf(IQueryable query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Provider is not IAsyncQueryProvider)
            throw new NotSupportedException("PostgreSQL query extensions require an EF Core query provider.");
    }

    // Separate modification instances must never be merged by structural CTE
    // deduplication. The same instance still shares a definition when reused.
    private static ConstantExpression Identity() => Expression.Constant(Guid.NewGuid().ToString("N"));

    private static ConstantExpression Builder(DmlLowering builder)
        => Expression.Constant(builder, typeof(DmlLowering));
}
