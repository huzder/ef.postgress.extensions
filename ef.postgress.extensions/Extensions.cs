using System.Linq.Expressions;
using System.Reflection;

namespace ef.postgress.extensions;

public static class Extensions
{
    public static RootTableExpressionQueryable<TIn, TOut> ToCte<TIn, TOut>(
        this IQueryable<TIn> query,
        Expression<Func<TableExpressionQueryable<TIn>, IQueryable<TOut>>> setup)
        => new(query, setup);

    public static TableExpressionQueryable<TIn, TOut> AsCte<TIn, TOut>(
        this IQueryable<TIn> query,
        Expression<Func<TableExpressionQueryable<TIn>, IQueryable<TOut>>> setup)
        => new(query, setup);

    internal static MethodCallExpression CteCall<TIn, TOut>(
        IQueryable<TIn> query,
        Expression<Func<TableExpressionQueryable<TIn>, IQueryable<TOut>>> setup,
        bool root)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(setup);
        MethodInfo method = root
            ? ((Func<IQueryable<TIn>, Expression<Func<TableExpressionQueryable<TIn>, IQueryable<TOut>>>,
                RootTableExpressionQueryable<TIn, TOut>>)ToCte<TIn, TOut>).Method
            : ((Func<IQueryable<TIn>, Expression<Func<TableExpressionQueryable<TIn>, IQueryable<TOut>>>,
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
public class SourceModifiedQueryable<T> : QueryableBuilder<T>
{
    internal SourceModifiedQueryable(Expression expression) : base(expression)
    {
    }
}
