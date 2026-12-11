using System.Linq.Expressions;
using ef.postgress.extensions.Generation;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace ef.postgress.extensions.Syntax;

// A real EF query root, not a reducible extension. The root carries its
// provider until EF's parameter extractor detaches it. Every operand remains
// visible through VisitChildren, including captured values in SET lambdas.
internal abstract class PostgresQueryRoot : QueryRootExpression
{
    protected PostgresQueryRoot(Type element, IAsyncQueryProvider? provider,
        Expression source, IReadOnlyList<Expression> operands) : base(element)
    {
        QueryProvider = provider;
        Source = source;
        Operands = operands;
    }

    public sealed override IAsyncQueryProvider? QueryProvider { get; }
    internal Expression Source { get; }
    internal IReadOnlyList<Expression> Operands { get; }
    protected virtual object? SemanticKey => null;

    internal abstract PostgresQueryRoot Rebuild(IAsyncQueryProvider? provider,
        Expression source, IReadOnlyList<Expression> operands);

    internal abstract RelationalQuerySyntax Prepare(
        IModel model, Expression source, IReadOnlyList<Expression> operands,
        Func<Expression, string> name, Func<Expression, Expression> preprocess);

    public sealed override Expression DetachQueryProvider()
        => QueryProvider is null ? this : Rebuild(null, Source, Operands);

    protected sealed override Expression VisitChildren(ExpressionVisitor visitor)
    {
        var source = visitor.Visit(Source)!;
        var operands = Operands.Select(e => visitor.Visit(e)!).ToArray();
        return ReferenceEquals(source, Source) && operands.SequenceEqual(Operands)
            ? this : Rebuild(QueryProvider, source, operands);
    }

    protected sealed override void Print(ExpressionPrinter printer)
    {
        printer.Append(GetType().Name).Append("(");
        printer.Visit(Source);
        foreach (var operand in Operands)
        {
            printer.Append(", ");
            printer.Visit(operand);
        }
        printer.Append(")");
    }

    // EF's cache key comparer delegates extension-node equality to the node.
    // Explicit definitions carry identity, and other read operators compare structurally.
    public sealed override bool Equals(object? obj)
    {
        if (ReferenceEquals(this, obj)) return true;
        if (obj is not PostgresQueryRoot other || GetType() != other.GetType()
            || !object.Equals(SemanticKey, other.SemanticKey)
            || Operands.Count != other.Operands.Count)
            return false;
        var comparer = ExpressionEqualityComparer.Instance;
        return comparer.Equals(Source, other.Source)
            && Operands.Zip(other.Operands).All(p => comparer.Equals(p.First, p.Second));
    }

    public sealed override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(GetType());
        hash.Add(SemanticKey);
        var comparer = ExpressionEqualityComparer.Instance;
        hash.Add(comparer.GetHashCode(Source));
        foreach (var operand in Operands) hash.Add(comparer.GetHashCode(operand));
        return hash.ToHashCode();
    }
}

internal abstract class QuerySyntax<TResult>(IAsyncQueryProvider? provider,
    Expression source, IReadOnlyList<Expression> operands)
    : PostgresQueryRoot(typeof(TResult), provider, source, operands)
{
    public sealed override Type Type => typeof(IQueryable<TResult>);
}

internal interface ICteIdentity
{
    object Identity { get; }
    Expression WithCacheSlot(int slot);
}

internal sealed class CteExpression<T>(IAsyncQueryProvider? provider, Expression source, CteMaterialization mode, object identity)
    : QuerySyntax<T>(provider, source, []), ICteIdentity
{
    internal CteMaterialization Mode { get; } = mode;
    public object Identity { get; } = identity;
    protected override object SemanticKey => (Mode, Identity);

    public Expression WithCacheSlot(int slot) => new CteExpression<T>(null, Source, Mode, slot);

    internal override PostgresQueryRoot Rebuild(IAsyncQueryProvider? provider, Expression source,
        IReadOnlyList<Expression> operands) => new CteExpression<T>(provider, source, Mode, Identity);

    internal override RelationalQuerySyntax Prepare(IModel model, Expression source,
        IReadOnlyList<Expression> operands, Func<Expression, string> name, Func<Expression, Expression> preprocess)
        => new CteQueryExpression(preprocess(source), ElementType, name(this), Mode);
}

internal sealed class RowLockExpression<T>(IAsyncQueryProvider? provider,
    Expression source, RowLockMode mode, RowLockWait wait, IReadOnlyList<Expression> targets)
    : QuerySyntax<T>(provider, source, targets)
{
    internal RowLockMode Mode { get; } = mode;
    internal RowLockWait Wait { get; } = wait;
    protected override object SemanticKey => (Mode, Wait);

    internal override PostgresQueryRoot Rebuild(IAsyncQueryProvider? provider, Expression source,
        IReadOnlyList<Expression> operands) => new RowLockExpression<T>(provider, source, Mode, Wait, operands);

    internal override RelationalQuerySyntax Prepare(IModel model, Expression source,
        IReadOnlyList<Expression> operands, Func<Expression, string> name, Func<Expression, Expression> preprocess)
        => new RowLockQueryExpression(preprocess(source), ElementType, Mode, Wait,
            operands.Count == 0 ? null : (LambdaExpression)((UnaryExpression)operands[0]).Operand);
}

internal abstract class ReturningExpression<TResult>(IAsyncQueryProvider? provider,
    Expression source, IReadOnlyList<Expression> operands, DmlLowering builder, Guid identity)
    : QuerySyntax<TResult>(provider, source, operands)
{
    protected DmlLowering Builder { get; } = builder;
    protected Guid Identity { get; } = identity;
    protected override object SemanticKey => (Identity, Builder);
    protected abstract RelationalQuerySyntax CreatePrepared(Expression source, string name, string entity);

    internal sealed override RelationalQuerySyntax Prepare(IModel model, Expression source,
        IReadOnlyList<Expression> operands, Func<Expression, string> name, Func<Expression, Expression> preprocess)
    {
        // Compose the projection with the source BEFORE expanding navigation
        // and binding the shape. No query marker methods are needed.
        var (projection, entity) = Builder.Lower(model, source, operands);
        return CreatePrepared(preprocess(projection), name(this), entity);
    }
}

internal sealed class DeleteReturningExpression<TSource, TEntity>(IAsyncQueryProvider? provider,
    Expression source, IReadOnlyList<Expression> operands, DmlLowering builder, Guid identity)
    : ReturningExpression<TEntity>(provider, source, operands, builder, identity)
{
    internal override PostgresQueryRoot Rebuild(IAsyncQueryProvider? provider, Expression source,
        IReadOnlyList<Expression> operands) => new DeleteReturningExpression<TSource, TEntity>(provider, source, operands, Builder, Identity);

    protected override RelationalQuerySyntax CreatePrepared(Expression source, string name, string entity)
        => new DeleteReturningQueryExpression(source, ElementType, name, entity);
}

internal sealed class UpdateReturningExpression<TSource, TEntity, TResult>(IAsyncQueryProvider? provider,
    Expression source, IReadOnlyList<Expression> operands, DmlLowering builder, Guid identity, bool both)
    : ReturningExpression<TResult>(provider, source, operands, builder, identity)
{
    internal override PostgresQueryRoot Rebuild(IAsyncQueryProvider? provider, Expression source,
        IReadOnlyList<Expression> operands) => new UpdateReturningExpression<TSource, TEntity, TResult>(provider, source, operands, Builder, Identity, both);

    protected override RelationalQuerySyntax CreatePrepared(Expression source, string name, string entity)
        => new UpdateReturningQueryExpression(source, ElementType, name, entity, both);
}

internal sealed class InsertReturningExpression<TSource, TEntity>(IAsyncQueryProvider? provider,
    Expression source, IReadOnlyList<Expression> operands, Guid identity)
    : ReturningExpression<TEntity>(provider, source, operands, SingleImageLowering<TSource, TEntity>.Insert, identity)
{
    internal override PostgresQueryRoot Rebuild(IAsyncQueryProvider? provider, Expression source,
        IReadOnlyList<Expression> operands) => new InsertReturningExpression<TSource, TEntity>(provider, source, operands, Identity);

    protected override RelationalQuerySyntax CreatePrepared(Expression source, string name, string entity)
        => new InsertReturningQueryExpression(source, ElementType, name, entity);
}
