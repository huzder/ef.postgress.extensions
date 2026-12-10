using System.Linq.Expressions;

namespace ef.postgress.extensions;

public static partial class Extensions
{
    public static RootTableExpressionQueryable<TIn, TOut> ToCte<TIn, TOut>(
        this IQueryable<TIn> query,
        Expression<Func<IQueryable<TIn>, TableExpressionContinuation<TOut>>> setup)
        => new(query, setup);

    public static TableExpressionQueryable<TIn, TOut> AsCte<TIn, TOut>(
        this IQueryable<TIn> query,
        Expression<Func<IQueryable<TIn>, TableExpressionContinuation<TOut>>> setup)
        => new(query, setup);

    // The only explicit boundary between CTE definitions and the final SQL.
    public static TableExpressionConsumerQueryable<T> Consume<T>(this IQueryable<T> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var method = ((Func<IQueryable<T>, TableExpressionConsumerQueryable<T>>)Consume<T>).Method;
        return new(query, Expression.Call(method, query.Expression));
    }

    internal static MethodCallExpression RootCall<TIn, TOut>(
        IQueryable<TIn> query,
        Expression<Func<IQueryable<TIn>, TableExpressionContinuation<TOut>>> setup)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(setup);
        CteBoundary.Validate(query.Expression);
        CteBoundary.Validate(setup);
        var method = ((Func<IQueryable<TIn>, Expression<Func<IQueryable<TIn>, TableExpressionContinuation<TOut>>>,
            RootTableExpressionQueryable<TIn, TOut>>)ToCte<TIn, TOut>).Method;
        return Expression.Call(method, query.Expression, Expression.Quote(setup));
    }

    internal static MethodCallExpression SubCall<TIn, TOut>(
        IQueryable<TIn> query,
        Expression<Func<IQueryable<TIn>, TableExpressionContinuation<TOut>>> setup)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(setup);
        CteBoundary.Validate(query.Expression);
        CteBoundary.Validate(setup);
        var method = ((Func<IQueryable<TIn>, Expression<Func<IQueryable<TIn>, TableExpressionContinuation<TOut>>>,
            TableExpressionQueryable<TIn, TOut>>)AsCte<TIn, TOut>).Method;
        return Expression.Call(method, query.Expression, Expression.Quote(setup));
    }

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
