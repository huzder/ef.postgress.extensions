using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;

namespace ef.postgress.extensions.Generation;

// These nodes are created AFTER EF navigation expansion. EF's ordinary
// LINQ nodes remain untouched; only PostgreSQL operators are converted.
// Their Type is inherited from the normalized input, not reconstructed
// with MakeGenericType. Dispatch is double dispatch via Accept.
internal abstract class RelationalQuerySyntax(Expression source, Type type) : Expression
{
    internal Expression Source { get; } = source;
    public sealed override ExpressionType NodeType => ExpressionType.Extension;
    public sealed override Type Type { get; } = type;
    internal abstract ShapedQueryExpression Accept(CteTranslatingVisitor visitor);
    protected abstract RelationalQuerySyntax WithSource(Expression source);

    protected sealed override Expression VisitChildren(ExpressionVisitor visitor)
    {
        var visited = visitor.Visit(Source)!;
        return ReferenceEquals(visited, Source) ? this : WithSource(visited);
    }
}

internal sealed class CteQueryExpression(Expression source, Type type, string name)
    : RelationalQuerySyntax(source, type)
{
    internal string Name { get; } = name;
    internal override ShapedQueryExpression Accept(CteTranslatingVisitor visitor) => visitor.TranslateCte(this);
    protected override RelationalQuerySyntax WithSource(Expression source) => new CteQueryExpression(source, Type, Name);
}

internal sealed class RowLockQueryExpression(Expression source, Type type, RowLockMode mode, RowLockWait wait)
    : RelationalQuerySyntax(source, type)
{
    internal RowLockMode Mode { get; } = mode;
    internal RowLockWait Wait { get; } = wait;
    internal override ShapedQueryExpression Accept(CteTranslatingVisitor visitor) => visitor.TranslateRowLock(this);
    protected override RelationalQuerySyntax WithSource(Expression source) => new RowLockQueryExpression(source, Type, Mode, Wait);
}

internal abstract class ReturningQueryExpression(Expression source, Type type, string name, string entity)
    : RelationalQuerySyntax(source, type)
{
    internal string Name { get; } = name;
    internal string Entity { get; } = entity;
}

internal sealed class DeleteReturningQueryExpression(Expression source, Type type, string name, string entity)
    : ReturningQueryExpression(source, type, name, entity)
{
    internal override ShapedQueryExpression Accept(CteTranslatingVisitor visitor) => visitor.TranslateDeleteReturning(this);
    protected override RelationalQuerySyntax WithSource(Expression source) => new DeleteReturningQueryExpression(source, Type, Name, Entity);
}

internal sealed class InsertReturningQueryExpression(Expression source, Type type, string name, string entity)
    : ReturningQueryExpression(source, type, name, entity)
{
    internal override ShapedQueryExpression Accept(CteTranslatingVisitor visitor) => visitor.TranslateInsertReturning(this);
    protected override RelationalQuerySyntax WithSource(Expression source) => new InsertReturningQueryExpression(source, Type, Name, Entity);
}

internal sealed class UpdateReturningQueryExpression(Expression source, Type type, string name, string entity, bool both)
    : ReturningQueryExpression(source, type, name, entity)
{
    internal bool BothImages { get; } = both;
    internal override ShapedQueryExpression Accept(CteTranslatingVisitor visitor) => visitor.TranslateUpdateReturning(this);
    protected override RelationalQuerySyntax WithSource(Expression source) => new UpdateReturningQueryExpression(source, Type, Name, Entity, BothImages);
}

// EF's unknown generic operators are only a transport across navigation
// expansion. Decode them once here; the relational visitor never inspects
// MethodInfo for a PostgreSQL operator.
internal sealed class NormalizePostgresSyntax : ExpressionVisitor
{
    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var method = node.Method.IsGenericMethod ? node.Method.GetGenericMethodDefinition() : node.Method;
        if (method == RowLockMarker.Method)
            return new RowLockQueryExpression(Visit(node.Arguments[0])!, node.Type,
                (RowLockMode)(int)((ConstantExpression)node.Arguments[1]).Value!,
                (RowLockWait)(int)((ConstantExpression)node.Arguments[2]).Value!);

        if (method == CteMarker.Method)
            return new CteQueryExpression(Visit(node.Arguments[0])!, node.Type, Text(node, 1));

        if (method != DmlMarkers.NamedMethod)
            return base.VisitMethodCall(node);

        var source = Visit(node.Arguments[0])!;
        var name = Text(node, 1);
        var entity = Text(node, 3);
        var operation = (DmlOperation)(int)((ConstantExpression)node.Arguments[2]).Value!;
        return operation switch
        {
            DmlOperation.Delete => new DeleteReturningQueryExpression(source, node.Type, name, entity),
            DmlOperation.Insert => new InsertReturningQueryExpression(source, node.Type, name, entity),
            DmlOperation.Update => new UpdateReturningQueryExpression(source, node.Type, name, entity, true),
            DmlOperation.UpdateNew => new UpdateReturningQueryExpression(source, node.Type, name, entity, false),
            _ => throw new InvalidOperationException("Unknown PostgreSQL mutation.")
        };
    }

    private static string Text(MethodCallExpression node, int index)
        => ((ConstantExpression)node.Arguments[index]).Value as string
            ?? throw new InvalidOperationException("Expected PostgreSQL syntax metadata.");
}
