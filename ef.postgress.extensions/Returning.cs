using System.Linq.Expressions;

namespace ef.postgress.extensions;

// The setter chain is a DSL inside a quoted lambda. It is never evaluated.
public sealed class UpdateSetters<T>
{
    internal UpdateSetters() { }

    public UpdateSetters<T> Set<TProperty>(
        Expression<Func<T, TProperty>> property,
        Expression<Func<T, TProperty>> value)
        => throw QueryableBuilderExecution.NotSupported();
}

// The translator must supply both row images; this type is only their shape.
public sealed record ReturningUpdate<T>(T Updated, T Prev);
