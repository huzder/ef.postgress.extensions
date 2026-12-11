using System.Linq.Expressions;
using System.Reflection;
using ef.postgress.extensions.Generation;

namespace ef.postgress.extensions.Syntax;

// Public LINQ operators build these nodes, not marker calls. EF9-11's
// parameter extractor/navigation expander know MethodCallExpression, not this
// grammar. Reduce is the explicit, temporary compatibility boundary.
// The default VisitChildren reduces and visits the transport, so EF sees
// every parameter-bearing operand and builds its normal cache key.
internal abstract class QuerySyntax<TResult> : Expression
{
    public sealed override ExpressionType NodeType => ExpressionType.Extension;
    public sealed override Type Type => typeof(IQueryable<TResult>);
    public sealed override bool CanReduce => true;
}

internal sealed class CteExpression<T>(Expression source) : QuerySyntax<T>
{
    internal Expression Source { get; } = source;
    public override Expression Reduce() => CteMarker.Create<T>(Source);
}

internal sealed class RowLockExpression<T>(Expression source, RowLockMode mode, RowLockWait wait) : QuerySyntax<T>
{
    internal Expression Source { get; } = source;
    internal RowLockMode Mode { get; } = mode;
    internal RowLockWait Wait { get; } = wait;
    public override Expression Reduce() => RowLockMarker.Call<T>(Source, Mode, Wait);
}

internal abstract class ReturningExpression<TResult>(Expression source, DmlLowering builder, MethodInfo transport)
    : QuerySyntax<TResult>
{
    internal Expression Source { get; } = source;
    internal string Identity { get; } = Guid.NewGuid().ToString("N");
    protected abstract IEnumerable<Expression> Operands { get; }

    public sealed override Expression Reduce()
        => Expression.Call(transport, new[] { Source }.Concat(Operands)
            .Append(Expression.Constant(Identity))
            .Append(Expression.Constant(builder, typeof(DmlLowering))));
}

internal sealed class DeleteReturningExpression<TSource, TEntity>(
    Expression source, Expression<Func<TSource, TEntity>>? target,
    DmlLowering builder, MethodInfo transport)
    : ReturningExpression<TEntity>(source, builder, transport)
{
    internal Expression<Func<TSource, TEntity>>? Target { get; } = target;
    protected override IEnumerable<Expression> Operands
        => Target is null ? [] : [Expression.Quote(Target)];
}

internal sealed class UpdateReturningExpression<TSource, TEntity, TResult>(
    Expression source, Expression<Func<TSource, TEntity>>? target, LambdaExpression setters,
    DmlLowering builder, MethodInfo transport)
    : ReturningExpression<TResult>(source, builder, transport)
{
    internal Expression<Func<TSource, TEntity>>? Target { get; } = target;
    internal LambdaExpression Setters { get; } = setters;
    protected override IEnumerable<Expression> Operands
        => Target is null ? [Expression.Quote(Setters)] : [Expression.Quote(Target), Expression.Quote(Setters)];
}

internal sealed class InsertReturningExpression<TSource, TEntity>(
    Expression source, Expression target, Expression<Func<TSource, TEntity>> values)
    : ReturningExpression<TEntity>(source, SingleImageLowering<TSource, TEntity>.Insert,
        ((Func<IQueryable<TSource>, IQueryable<TEntity>, Expression<Func<TSource, TEntity>>,
            string, DmlLowering, IQueryable<TEntity>>)DmlMarkers.Insert<TSource, TEntity>).Method)
{
    internal Expression Target { get; } = target;
    internal Expression<Func<TSource, TEntity>> Values { get; } = values;
    protected override IEnumerable<Expression> Operands => [Target, Expression.Quote(Values)];
}
