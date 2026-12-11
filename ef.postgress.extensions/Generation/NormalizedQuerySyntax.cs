using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;

namespace ef.postgress.extensions.Generation;

// Prepared roots are created by recursively preprocessing their sources.
// The outer EF query sees them as opaque query roots; the relational
// visitor subsequently opens them via double dispatch.
internal abstract class RelationalQuerySyntax(Expression source, Type elementType) : QueryRootExpression(elementType)
{
    internal Expression Source { get; } = source;
    internal abstract ShapedQueryExpression Accept(CteTranslatingVisitor visitor);

    public sealed override Expression DetachQueryProvider() => this;

    // This is a preprocessed, opaque query boundary. The nested Source is
    // already normalized; outer navigation expansion must not visit it again.
    protected sealed override Expression VisitChildren(ExpressionVisitor visitor) => this;
    protected sealed override void Print(ExpressionPrinter printer)
        => printer.Append(GetType().Name).Append("(").Append(ElementType.Name).Append(")");

    // Prepared roots are compilation-local; identity equality prevents EF
    // from equating different CTEs simply because they return the same type.
    public sealed override bool Equals(object? obj) => ReferenceEquals(this, obj);
    public sealed override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
}

internal sealed class CteQueryExpression(Expression source, Type elementType, string name, CteMaterialization mode)
    : RelationalQuerySyntax(source, elementType)
{
    internal string Name { get; } = name;
    internal CteMaterialization Mode { get; } = mode;
    internal override ShapedQueryExpression Accept(CteTranslatingVisitor visitor) => visitor.TranslateCte(this);
}

internal sealed class RowLockQueryExpression(Expression source, Type elementType, RowLockMode mode, RowLockWait wait,
    LambdaExpression? target = null)
    : RelationalQuerySyntax(source, elementType)
{
    internal RowLockMode Mode { get; } = mode;
    internal RowLockWait Wait { get; } = wait;
    internal LambdaExpression? Target { get; } = target;
    internal override ShapedQueryExpression Accept(CteTranslatingVisitor visitor) => visitor.TranslateRowLock(this);
}

internal abstract class ReturningQueryExpression(Expression source, Type elementType, string name, string entity)
    : RelationalQuerySyntax(source, elementType)
{
    internal string Name { get; } = name;
    internal string Entity { get; } = entity;
}

internal sealed class DeleteReturningQueryExpression(Expression source, Type elementType, string name, string entity)
    : ReturningQueryExpression(source, elementType, name, entity)
{
    internal override ShapedQueryExpression Accept(CteTranslatingVisitor visitor) => visitor.TranslateDeleteReturning(this);
}

internal sealed class InsertReturningQueryExpression(Expression source, Type elementType, string name, string entity)
    : ReturningQueryExpression(source, elementType, name, entity)
{
    internal override ShapedQueryExpression Accept(CteTranslatingVisitor visitor) => visitor.TranslateInsertReturning(this);
}

internal sealed class UpdateReturningQueryExpression(Expression source, Type elementType, string name, string entity, bool both)
    : ReturningQueryExpression(source, elementType, name, entity)
{
    internal bool BothImages { get; } = both;
    internal override ShapedQueryExpression Accept(CteTranslatingVisitor visitor) => visitor.TranslateUpdateReturning(this);
}

