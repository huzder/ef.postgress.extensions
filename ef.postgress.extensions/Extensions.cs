using System.Collections;
using System.Linq.Expressions;

namespace ef.postgress.extensions;

public static class Extensions
{
    
    public static RootTableExpressionQueryable<TIn, TOut> ToCte<TIn, TOut>(
        this IQueryable<TIn> query, Expression<Func<TIn, TOut>> setup)
    {
        return new RootTableExpressionQueryable<TIn, TOut>(query, setup);
    }
    
    
}


public class QueryableBuilder<T>(IQueryable<T> queryable)
{
    
}
public class TableExpressionConsumerQueryable<T> : QueryableBuilder<T>
{
}

public class TableExpressionQueryable<T>
{
    public TableExpressionConsumerQueryable<TOut> Select<TOut>(Expression<Func<T, TOut>> query)
    {
    }
    public TableExpressionQueryable<TOut> AsCte<TOut>(Expression<Func<T, TOut>> setup)
    {
    }
}

public class TableExpressionQueryable<TIn, TOut>(
    QueryableBuilder<TIn> source,
    Expression<Func<TIn, TOut>> setup) : TableExpressionQueryable<TOut>
{
}


public class RootTableExpressionQueryable<TIn, TOut>(
    IQueryable<TIn> queryable, 
    Expression<Func<TIn, TOut>> setup) :
    TableExpressionQueryable<TIn, TOut>(
    new QueryableBuilder(queryable),
    setup);
{
}
