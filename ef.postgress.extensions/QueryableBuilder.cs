using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Linq.Expressions;
using System.Reflection;

namespace ef.postgress.extensions;

// The provider builds expressions only. In particular it never delegates a
// PostgreSQL-specific marker to the source query's provider.
public class QueryableBuilder<T> : IOrderedQueryable<T>
{
    public QueryableBuilder(IQueryable<T> queryable)
        : this((queryable ?? throw new ArgumentNullException(nameof(queryable))).Expression)
    {
    }

    internal QueryableBuilder(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (!typeof(IQueryable<T>).IsAssignableFrom(expression.Type))
            throw new ArgumentException("Expression must represent a query of the specified element type.", nameof(expression));
        Expression = expression;
    }

    public Type ElementType => typeof(T);
    public Expression Expression { get; }
    public IQueryProvider Provider => ExpressionQueryProvider.Instance;

    public IEnumerator<T> GetEnumerator() => throw QueryableBuilderExecution.NotSupported();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

internal sealed class ExpressionQueryProvider : IQueryProvider
{
    internal static ExpressionQueryProvider Instance { get; } = new();

    public IQueryable<TElement> CreateQuery<TElement>(Expression expression)
        => new QueryableBuilder<TElement>(expression);

    // Non-generic IQueryProvider.CreateQuery is a runtime-only fallback.
    // Generic Queryable operators use CreateQuery<T>, which needs no reflection.
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "NativeAOT exits before reflection; generic CreateQuery<T> remains available.")]
    [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Only closes the known, unconstrained QueryableBuilder<> type.")]
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Preserve the non-public constructor of QueryableBuilder<> explicitly.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "Preserve the non-public constructor of QueryableBuilder<> explicitly.")]
    [DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicConstructors, typeof(QueryableBuilder<>))]
    public IQueryable CreateQuery(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (!RuntimeFeature.IsDynamicCodeSupported)
            throw new PlatformNotSupportedException("Use IQueryProvider.CreateQuery<T> rather than the non-generic overload under NativeAOT.");
        var elementType = expression.Type.GetInterfaces().Append(expression.Type)
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IQueryable<>))
            .Select(type => type.GetGenericArguments()[0])
            .Distinct()
            .Single();

        var facade = typeof(QueryableBuilder<>).MakeGenericType(elementType);
        return (IQueryable)Activator.CreateInstance(
            facade, BindingFlags.Instance | BindingFlags.NonPublic, null,
            new object[] { expression }, null)!;
    }

    public object? Execute(Expression expression) => throw QueryableBuilderExecution.NotSupported();
    public TResult Execute<TResult>(Expression expression) => throw QueryableBuilderExecution.NotSupported();
}

internal static class QueryableBuilderExecution
{
    internal static NotSupportedException NotSupported() =>
        new("This API builds an expression tree only. PostgreSQL translation and execution are not implemented.");
}
