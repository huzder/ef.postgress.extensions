using System.Linq.Expressions;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace ef.postgress.extensions;

public static partial class Extensions
{
    // Opening a WITH block is intentionally distinct from appending a definition.
    public static CteQuerySyntax<T, IQueryable<T>> ToCte<T>(this IQueryable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var reference = Expression.Parameter(typeof(IQueryable<T>), "cte0");
        return new(source, reference, reference, Array.Empty<CteSyntaxDefinition>());
    }

    // Used only inside the quoted collection selector of CteQuerySyntax.SelectMany.
    public static CteDefinition<T> AsCte<T>(this IQueryable<T> source)
        => throw QueryableBuilderExecution.NotSupported();
}

// A definition marker, not a root, continuation, consumer or IQueryable.
public sealed class CteDefinition<T>
{
    private CteDefinition() { }
}

internal sealed record CteSyntaxDefinition(Expression Source, ParameterExpression Reference);

// A query-expression-pattern facade for an open WITH block.
// TScope is the compiler's transparent identifier, not a SQL row.
public sealed class CteQuerySyntax<TRoot, TScope>
{
    private readonly IQueryable<TRoot> root;
    private readonly ParameterExpression rootReference;
    private readonly Expression scope;
    private readonly CteSyntaxDefinition[] definitions;

    internal CteQuerySyntax(
        IQueryable<TRoot> root,
        ParameterExpression rootReference,
        Expression scope,
        CteSyntaxDefinition[] definitions)
    {
        this.root = root;
        this.rootReference = rootReference;
        this.scope = scope;
        this.definitions = definitions;
    }

    // Intermediate FROM: the result selector builds a transparent identifier.
    public CteQuerySyntax<TRoot, TNewScope> SelectMany<TNext, TNewScope>(
        Expression<Func<TScope, CteDefinition<TNext>>> definition,
        Expression<Func<TScope, IQueryable<TNext>, TNewScope>> resultSelector)
        => Append(definition, resultSelector);

    // Final FROM + SELECT: C# fuses both clauses into one SelectMany.
    // A query-valued result is the consumer rather than a transparent identifier.
    [RequiresDynamicCode("Lowering a heterogeneous CTE chain constructs generic methods at runtime.")]
    [RequiresUnreferencedCode("Lowering a heterogeneous CTE chain constructs generic methods at runtime.")]
    public RootTableExpressionQueryable<TRoot, TOut> SelectMany<TNext, TOut>(
        Expression<Func<TScope, CteDefinition<TNext>>> definition,
        Expression<Func<TScope, IQueryable<TNext>, IQueryable<TOut>>> resultSelector)
        => Append<TNext, IQueryable<TOut>>(definition, resultSelector)
            .Select<TOut>(query => query);

    private CteQuerySyntax<TRoot, TNewScope> Append<TNext, TNewScope>(
        Expression<Func<TScope, CteDefinition<TNext>>> definition,
        Expression<Func<TScope, IQueryable<TNext>, TNewScope>> resultSelector)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(resultSelector);

        var marker = CteScopeSubstitution.Replace(
            definition.Body, (definition.Parameters[0], scope));
        if (marker is not MethodCallExpression call
            || call.Method.DeclaringType != typeof(Extensions)
            || call.Method.Name != nameof(Extensions.AsCte)
            || call.Arguments.Count != 1)
            throw new ArgumentException("A CTE definition must be a direct AsCte() call.", nameof(definition));

        var source = call.Arguments[0];
        CteBoundary.Validate(source);
        var reference = Expression.Parameter(typeof(IQueryable<TNext>),
            $"cte{definitions.Length + 1}");
        var nextScope = CteScopeSubstitution.Replace(resultSelector.Body,
            (resultSelector.Parameters[0], scope),
            (resultSelector.Parameters[1], reference));

        CteBoundary.Validate(nextScope);
        return new(root, rootReference, nextScope,
            definitions.Append(new CteSyntaxDefinition(source, reference)).ToArray());
    }

    // A final SELECT consumes the block; its projection is a query, not a row.
    [RequiresDynamicCode("Lowering a heterogeneous CTE chain constructs generic methods at runtime.")]
    [RequiresUnreferencedCode("Lowering a heterogeneous CTE chain constructs generic methods at runtime.")]
    public RootTableExpressionQueryable<TRoot, TOut> Select<TOut>(
        Expression<Func<TScope, IQueryable<TOut>>> consumer)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        var finalSource = CteScopeSubstitution.Replace(
            consumer.Body, (consumer.Parameters[0], scope));

        var consume = ((Func<IQueryable<TOut>, TableExpressionConsumerQueryable<TOut>>)
            Extensions.Consume<TOut>).Method;
        Expression body = Expression.Call(consume, finalSource);

        // Lower to the existing continuation grammar, in reverse declaration order.
        var continuationType = typeof(TableExpressionContinuation<TOut>);
        for (var i = definitions.Length - 1; i >= 0; i--)
        {
            var definition = definitions[i];
            var elementType = definition.Reference.Type.GetGenericArguments()[0];
            var setupType = typeof(Func<,>).MakeGenericType(
                definition.Reference.Type, continuationType);
            var setup = Expression.Lambda(setupType, body, definition.Reference);
            body = Expression.Call(
                CteSyntaxMethods.SubCte.MakeGenericMethod(elementType, typeof(TOut)),
                definition.Source, Expression.Quote(setup));
        }

        var rootSetup = Expression.Lambda<
            Func<IQueryable<TRoot>, TableExpressionContinuation<TOut>>>(
                body, rootReference);
        return root.ToCte(rootSetup);
    }
}

internal static class CteSyntaxMethods
{
    internal static readonly MethodInfo SubCte = typeof(Extensions)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(method => method.Name == nameof(Extensions.AsCte)
            && method.IsGenericMethodDefinition
            && method.GetParameters().Length == 2);
}

// Reduces compiler-generated anonymous scope objects to their constituent
// CTE references. Never compiles or invokes a user lambda.
internal sealed class CteScopeSubstitution : ExpressionVisitor
{
    private readonly (ParameterExpression Parameter, Expression Value)[] replacements;

    private CteScopeSubstitution(
        (ParameterExpression Parameter, Expression Value)[] replacements)
        => this.replacements = replacements;

    internal static Expression Replace(Expression expression,
        params (ParameterExpression Parameter, Expression Value)[] replacements)
        => new CteScopeSubstitution(replacements).Visit(expression)!;

    protected override Expression VisitParameter(ParameterExpression node)
    {
        foreach (var (parameter, value) in replacements)
            if (ReferenceEquals(node, parameter))
                return value;
        return node;
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        var target = Visit(node.Expression);
        if (target is NewExpression projection && projection.Members is not null)
        {
            for (var i = 0; i < projection.Members.Count; i++)
                if (projection.Members[i].Equals(node.Member))
                    return projection.Arguments[i];
        }
        return node.Update(target);
    }
}
