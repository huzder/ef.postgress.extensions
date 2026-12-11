using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using ef.postgress.extensions.Generation;
using ef.postgress.extensions.Syntax;

namespace ef.postgress.extensions;

public enum CteMaterialization
{
    Default,
    Materialized,
    NotMaterialized
}

public static partial class Extensions
{
    public static IQueryable<T> AsCte<T>(this IQueryable<T> query)
    {
        var provider = RequireEf(query);
        return query.Expression is CteExpression<T> ? query
            : provider.CreateQuery<T>(new CteExpression<T>(provider, query.Expression, CteMaterialization.Default, new object()));
    }

    public static IQueryable<T> AsCte<T>(this IQueryable<T> query, [NotParameterized] CteMaterialization mode)
    {
        var provider = RequireEf(query);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (query.Expression is CteExpression<T> existing && existing.Mode == mode) return query;
        var source = query.Expression is CteExpression<T> marked ? marked.Source : query.Expression;
        return provider.CreateQuery<T>(new CteExpression<T>(provider, source, mode, new object()));
    }

    /// <summary>Factor repeated uncorrelated table filters and projections in this query into common table expressions.</summary>
    public static IQueryable<T> WithCteReuse<T>(this IQueryable<T> query)
    {
        var provider = RequireEf(query);
        var method = ((Func<IQueryable<T>, IQueryable<T>>)WithCteReuse).Method;
        return provider.CreateQuery<T>(Expression.Call(method, query.Expression));
    }

    public static IQueryable<ReturningUpdate<T>> AsReturningUpdate<T>(
        this IQueryable<T> query, Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters)
        => Update<T, T, ReturningUpdate<T>>(query, null, setters, BothImagesLowering<T, T>.Direct, true);

    public static IQueryable<T> AsReturningUpdateNew<T>(
        this IQueryable<T> query, Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters)
        => Update<T, T, T>(query, null, setters, SingleImageLowering<T, T>.Update, false);

    public static IQueryable<T> AsReturningDelete<T>(this IQueryable<T> query)
    {
        var provider = RequireEf(query);
        return provider.CreateQuery<T>(new DeleteReturningExpression<T, T>(
            provider, query.Expression, [], SingleImageLowering<T, T>.Delete, Guid.NewGuid()));
    }

    public static IQueryable<ReturningUpdate<TEntity>> AsReturningUpdate<TSource, TEntity>(
        this IQueryable<TSource> query, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Update<TSource, TEntity, ReturningUpdate<TEntity>>(query, target, setters,
            BothImagesLowering<TSource, TEntity>.Joined, true);
    }

    public static IQueryable<TEntity> AsReturningUpdateNew<TSource, TEntity>(
        this IQueryable<TSource> query, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Update<TSource, TEntity, TEntity>(query, target, setters,
            SingleImageLowering<TSource, TEntity>.UpdateJoined, false);
    }

    public static IQueryable<TEntity> AsReturningDelete<TSource, TEntity>(
        this IQueryable<TSource> query, Expression<Func<TSource, TEntity>> target)
    {
        var provider = RequireEf(query);
        ArgumentNullException.ThrowIfNull(target);
        return provider.CreateQuery<TEntity>(new DeleteReturningExpression<TSource, TEntity>(
            provider, query.Expression, [Expression.Quote(target)],
            SingleImageLowering<TSource, TEntity>.DeleteJoined, Guid.NewGuid()));
    }

    public static IQueryable<TEntity> AsReturningInsert<TSource, TEntity>(
        this IQueryable<TSource> query, IQueryable<TEntity> target,
        Expression<Func<TSource, TEntity>> values)
    {
        var provider = RequireEf(query);
        RequireEf(target);
        ArgumentNullException.ThrowIfNull(values);
        if (!ReferenceEquals(provider, target.Provider))
            throw new ArgumentException("INSERT source and target must belong to the same EF context.");
        return provider.CreateQuery<TEntity>(new InsertReturningExpression<TSource, TEntity>(
            provider, query.Expression, [target.Expression, Expression.Quote(values)], Guid.NewGuid()));
    }

    private static IQueryable<TResult> Update<TSource, TEntity, TResult>(
        IQueryable<TSource> query, Expression<Func<TSource, TEntity>>? target,
        LambdaExpression setters, DmlLowering builder, bool both)
    {
        var provider = RequireEf(query);
        ArgumentNullException.ThrowIfNull(setters);
        IReadOnlyList<Expression> operands = target is null
            ? [Expression.Quote(setters)] : [Expression.Quote(target), Expression.Quote(setters)];
        return provider.CreateQuery<TResult>(new Syntax.UpdateReturningExpression<TSource, TEntity, TResult>(
            provider, query.Expression, operands, builder, Guid.NewGuid(), both));
    }

    private static IAsyncQueryProvider RequireEf(IQueryable query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.Provider as IAsyncQueryProvider
            ?? throw new NotSupportedException("PostgreSQL query extensions require an EF Core query provider.");
    }
}
