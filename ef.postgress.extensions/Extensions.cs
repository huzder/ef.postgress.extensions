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

    /// <summary>Updates matching rows and returns both row images (PostgreSQL 18+).</summary>
    public static IQueryable<ReturningUpdate<T>> AsReturningUpdate<T>(
        this IQueryable<T> query,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters)
        => DmlQuery(query, setters, DmlMarkers.Update<T>);

    /// <summary>Updates matching rows and returns the updated image.</summary>
    public static IQueryable<T> AsReturningUpdateNew<T>(
        this IQueryable<T> query,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters)
        => DmlQuery(query, setters, DmlMarkers.UpdateNew<T>);

    /// <summary>Deletes matching rows and returns the deleted image.</summary>
    public static IQueryable<T> AsReturningDelete<T>(this IQueryable<T> query)
    {
        RequireEf(query);
        var method = ((Func<IQueryable<T>, string, IQueryable<T>>)DmlMarkers.Delete<T>).Method;
        return query.Provider.CreateQuery<T>(Expression.Call(method, query.Expression, Identity()));
    }

    /// <summary>Updates a selected entity using values from the complete joined row.</summary>
    public static IQueryable<ReturningUpdate<TEntity>> AsReturningUpdate<TSource, TEntity>(
        this IQueryable<TSource> query, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters)
        => JoinedDmlQuery(query, target, setters, DmlMarkers.UpdateJoined<TSource, TEntity>);

    public static IQueryable<TEntity> AsReturningUpdateNew<TSource, TEntity>(
        this IQueryable<TSource> query, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters)
        => JoinedDmlQuery(query, target, setters, DmlMarkers.UpdateNewJoined<TSource, TEntity>);

    public static IQueryable<TEntity> AsReturningDelete<TSource, TEntity>(
        this IQueryable<TSource> query, Expression<Func<TSource, TEntity>> target)
    {
        RequireEf(query);
        ArgumentNullException.ThrowIfNull(target);
        var method = ((Func<IQueryable<TSource>, Expression<Func<TSource, TEntity>>, string,
            IQueryable<TEntity>>)DmlMarkers.DeleteJoined<TSource, TEntity>).Method;
        return query.Provider.CreateQuery<TEntity>(Expression.Call(method, query.Expression,
            Expression.Quote(target), Identity()));
    }

    private static IQueryable<TResult> JoinedDmlQuery<TSource, TEntity, TResult>(
        IQueryable<TSource> query, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters,
        Func<IQueryable<TSource>, Expression<Func<TSource, TEntity>>,
            Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>>,
            string, IQueryable<TResult>> marker)
    {
        RequireEf(query);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(setters);
        return query.Provider.CreateQuery<TResult>(Expression.Call(marker.Method, query.Expression,
            Expression.Quote(target), Expression.Quote(setters), Identity()));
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
            string, IQueryable<TEntity>>)DmlMarkers.Insert<TSource, TEntity>).Method;
        return query.Provider.CreateQuery<TEntity>(Expression.Call(method, query.Expression,
            target.Expression, Expression.Quote(values), Identity()));
    }

    private static IQueryable<TResult> DmlQuery<T, TResult>(IQueryable<T> query,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters,
        Func<IQueryable<T>, Expression<Func<UpdateSetters<T>, UpdateSetters<T>>>, string,
            IQueryable<TResult>> marker)
    {
        RequireEf(query);
        ArgumentNullException.ThrowIfNull(setters);
        return query.Provider.CreateQuery<TResult>(
            Expression.Call(marker.Method, query.Expression, Expression.Quote(setters), Identity()));
    }

    private static void RequireEf(IQueryable query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Provider is not IAsyncQueryProvider)
            throw new NotSupportedException("RETURNING requires an EF Core query provider.");
    }

    // Separate modification instances must never be merged by structural CTE
    // deduplication. The same instance still shares a definition when reused.
    private static ConstantExpression Identity() => Expression.Constant(Guid.NewGuid().ToString("N"));
}
