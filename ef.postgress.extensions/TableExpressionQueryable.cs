using System.Linq.Expressions;

namespace ef.postgress.extensions;

// The continuation grammar of one WITH block:
// continuation := sub-CTE continuation | consumer
// Neither a root nor an ordinary SQL source is a continuation.
public abstract class TableExpressionContinuation<T>
{
    internal TableExpressionContinuation(MethodCallExpression expression)
        => Expression = expression;

    public MethodCallExpression Expression { get; }
}

// Closes the WITH block with an arbitrary SQL query. This is a boundary
// marker, not an IQueryable or a source modifier.
public sealed class TableExpressionConsumerQueryable<T> : TableExpressionContinuation<T>
{
    internal TableExpressionConsumerQueryable(IQueryable<T> source, MethodCallExpression expression)
        : base(expression) => Source = source;

    public IQueryable<T> Source { get; }
}

// Appends one definition to an already open WITH block.
public sealed class TableExpressionQueryable<TIn, TOut> : TableExpressionContinuation<TOut>
{
    internal TableExpressionQueryable(
        IQueryable<TIn> source,
        Expression<Func<IQueryable<TIn>, TableExpressionContinuation<TOut>>> setup)
        : base(Extensions.SubCall(source, setup))
    {
        Source = source;
        Setup = setup;
    }

    public IQueryable<TIn> Source { get; }
    public Expression<Func<IQueryable<TIn>, TableExpressionContinuation<TOut>>> Setup { get; }
}

// Opens a WITH block. Deliberately not a continuation, not a sub-CTE,
// and not IQueryable: it cannot be supplied as another definition's source.
public sealed class RootTableExpressionQueryable<TIn, TOut>
{
    internal RootTableExpressionQueryable(
        IQueryable<TIn> source,
        Expression<Func<IQueryable<TIn>, TableExpressionContinuation<TOut>>> setup)
    {
        Expression = Extensions.RootCall(source, setup);
        Source = source;
        Setup = setup;
    }

    public IQueryable<TIn> Source { get; }
    public Expression<Func<IQueryable<TIn>, TableExpressionContinuation<TOut>>> Setup { get; }
    public MethodCallExpression Expression { get; }
}

// The types exclude roots as continuations. Also reject a root hidden
// inside a source/selector of the same block (e.g. in a projection).
internal sealed class CteBoundary : ExpressionVisitor
{
    internal static void Validate(Expression expression) => new CteBoundary().Visit(expression);

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (node.Method.DeclaringType == typeof(Extensions)
            && node.Method.Name == nameof(Extensions.ToCte))
            throw new ArgumentException("A WITH block cannot contain another root CTE.");

        return base.VisitMethodCall(node);
    }
}
