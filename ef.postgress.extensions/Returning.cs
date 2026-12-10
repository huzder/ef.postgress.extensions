using System.Linq.Expressions;

namespace ef.postgress.extensions;

// The setter chain is a DSL inside a quoted lambda. It is never evaluated.
public sealed class UpdateSetters<T>
{
    internal UpdateSetters() { }

    public UpdateSetters<T> Set<TProperty>(
        Expression<Func<T, TProperty>> property,
        Expression<Func<T, TProperty>> value)
        => throw new InvalidOperationException("SET is an expression-tree marker and must be translated by EF.");
}

// The translator must supply both row images; this type is only their shape.
public sealed record ReturningUpdate<T>(T Updated, T Prev);

/// <summary>SET expressions whose values can reference the complete joined row.</summary>
public sealed class UpdateSetters<TSource, TEntity>
{
    internal UpdateSetters() { }

    public UpdateSetters<TSource, TEntity> Set<TProperty>(
        Expression<Func<TEntity, TProperty>> property,
        Expression<Func<TSource, TProperty>> value)
        => throw new InvalidOperationException("SET is an expression-tree marker and must be translated by EF.");
}
