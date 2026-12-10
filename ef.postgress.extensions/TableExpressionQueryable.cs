using System.Linq.Expressions;

namespace ef.postgress.extensions;

public class TableExpressionConsumerQueryable<T> : QueryableBuilder<T>
{
    internal TableExpressionConsumerQueryable(Expression expression) : base(expression)
    {
    }
}

public class TableExpressionQueryable<T> : TableExpressionConsumerQueryable<T>
{
    internal TableExpressionQueryable(Expression expression) : base(expression)
    {
    }

    // Identity projection for consuming a CTE in its continuation.
    public TableExpressionConsumerQueryable<T> Select() => this;

    public TableExpressionConsumerQueryable<TOut> Select<TOut>(Expression<Func<T, TOut>> query)
        => (TableExpressionConsumerQueryable<TOut>)Queryable.Select(this, query);
}

public class TableExpressionQueryable<TIn, TOut> : TableExpressionQueryable<TOut>
{
    public TableExpressionQueryable(
        IQueryable<TIn> source,
        Expression<Func<TableExpressionQueryable<TIn>, IQueryable<TOut>>> setup)
        : this(source, setup, root: false)
    {
    }

    internal TableExpressionQueryable(
        IQueryable<TIn> source,
        Expression<Func<TableExpressionQueryable<TIn>, IQueryable<TOut>>> setup,
        bool root)
        : base(Extensions.CteCall(source, setup, root))
    {
        Source = source;
        Setup = setup;
    }

    public IQueryable<TIn> Source { get; }
    public Expression<Func<TableExpressionQueryable<TIn>, IQueryable<TOut>>> Setup { get; }
}

public class RootTableExpressionQueryable<TIn, TOut> : TableExpressionQueryable<TIn, TOut>
{
    public RootTableExpressionQueryable(
        IQueryable<TIn> queryable,
        Expression<Func<TableExpressionQueryable<TIn>, IQueryable<TOut>>> setup)
        : base(queryable, setup, root: true)
    {
    }
}
