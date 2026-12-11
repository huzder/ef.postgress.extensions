using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using ef.postgress.extensions.Generation;
using ef.postgress.extensions.Syntax;

namespace ef.postgress.extensions;

public static partial class Extensions
{
    /// <summary>Marks this query as a nonrecursive CTE in the final SQL statement.</summary>
    public static IQueryable<T> AsCte<T>(this IQueryable<T> query)
    {
        RequireEf(query);
        if (query.Expression is CteExpression<T>
            || query.Expression is MethodCallExpression call && IsCteMarker(call))
            return query;
        return query.Provider.CreateQuery<T>(new CteExpression<T>(query.Expression));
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
        return query.Provider.CreateQuery<T>(new DeleteReturningExpression<T, T>(
            query.Expression, null, SingleImageLowering<T, T>.Delete, method));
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
        return query.Provider.CreateQuery<TEntity>(new DeleteReturningExpression<TSource, TEntity>(
            query.Expression, target, SingleImageLowering<TSource, TEntity>.DeleteJoined, method));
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
        return query.Provider.CreateQuery<TResult>(new Syntax.UpdateReturningExpression<TSource, TEntity, TResult>(
            query.Expression, target, setters, builder, marker.Method));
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
        return query.Provider.CreateQuery<TEntity>(new InsertReturningExpression<TSource, TEntity>(
            query.Expression, target.Expression, values));
    }

    private static IQueryable<TResult> DmlQuery<T, TResult>(IQueryable<T> query,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters,
        Func<IQueryable<T>, Expression<Func<UpdateSetters<T>, UpdateSetters<T>>>, string, DmlLowering, IQueryable<TResult>> marker,
        DmlLowering builder)
    {
        RequireEf(query);
        ArgumentNullException.ThrowIfNull(setters);
        return query.Provider.CreateQuery<TResult>(new Syntax.UpdateReturningExpression<T, T, TResult>(
            query.Expression, null, setters, builder, marker.Method));
    }

    private static void RequireEf(IQueryable query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Provider is not IAsyncQueryProvider)
            throw new NotSupportedException("PostgreSQL query extensions require an EF Core query provider.");
    }

}
