using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace ef.postgress.extensions.Generation;

// Intermediate, already translated SQL tree. These nodes are consumed by
// PostgresQuerySqlGenerator directly, not yet by EF's translation pipeline.
public abstract class PostgresSqlExpression : Expression
{
    public sealed override ExpressionType NodeType => ExpressionType.Extension;
    public sealed override Type Type => typeof(void);
}

public sealed class WithBlockExpression : PostgresSqlExpression
{
    public WithBlockExpression(IEnumerable<CteDefinitionExpression> definitions, CteConsumerExpression consumer)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(consumer);
        Definitions = Array.AsReadOnly(definitions.ToArray());
        if (Definitions.Count == 0)
            throw new ArgumentException("WITH requires at least one definition.", nameof(definitions));
        if (Definitions.Select(d => d.Name).Distinct(StringComparer.Ordinal).Count() != Definitions.Count)
            throw new ArgumentException("Duplicate CTE names.", nameof(definitions));
        Consumer = consumer;
    }

    public IReadOnlyList<CteDefinitionExpression> Definitions { get; }
    public CteConsumerExpression Consumer { get; }

    protected override Expression VisitChildren(ExpressionVisitor visitor)
    {
        var definitions = Definitions.Select(d => (CteDefinitionExpression)visitor.Visit(d)!).ToArray();
        var consumer = (CteConsumerExpression)visitor.Visit(Consumer)!;
        return Definitions.SequenceEqual(definitions) && ReferenceEquals(consumer, Consumer)
            ? this : new WithBlockExpression(definitions, consumer);
    }
}

public sealed class CteDefinitionExpression : PostgresSqlExpression
{
    public CteDefinitionExpression(string name, Expression source)
        : this(name, source, CteMaterialization.Default) { }

    public CteDefinitionExpression(string name, Expression source, CteMaterialization mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Mode = mode;
        Name = name;
        Source = SqlBody.Require(source);
    }

    public string Name { get; }
    public CteMaterialization Mode { get; }
    public Expression Source { get; }

    protected override Expression VisitChildren(ExpressionVisitor visitor)
    {
        var source = visitor.Visit(Source)!;
        return ReferenceEquals(source, Source) ? this : new CteDefinitionExpression(Name, source, Mode);
    }
}

public sealed class CteConsumerExpression : PostgresSqlExpression
{
    public CteConsumerExpression(Expression source) => Source = SqlBody.Require(source);

    public Expression Source { get; }

    protected override Expression VisitChildren(ExpressionVisitor visitor)
    {
        var source = visitor.Visit(Source)!;
        return ReferenceEquals(source, Source) ? this : new CteConsumerExpression(source);
    }
}

internal static class SqlBody
{
    // A body must not have its own WITH boundary or a derived-table alias.
    internal static Expression Require(Expression source) => source switch
    {
        SelectExpression { Alias: null } or UpdateExpression or DeleteExpression
            or SourceModifiedExpression => source,
        _ => throw new ArgumentException("Expected an unaliased SQL statement or source modifier.", nameof(source))
    };
}

public sealed class CteReferenceExpression : TableExpressionBase
{
    public CteReferenceExpression(string name, string alias)
        : this(name, alias, null) { }

    public CteReferenceExpression(string name, string alias, IReadOnlyDictionary<string, IAnnotation>? annotations)
        : base(alias, annotations)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);
        Name = name;
    }

    public string Name { get; }

    public override TableExpressionBase Clone(string? alias, ExpressionVisitor cloningExpressionVisitor)
        => new CteReferenceExpression(Name, alias ?? Alias!, Annotations);

    public override TableExpressionBase WithAlias(string newAlias)
        => new CteReferenceExpression(Name, newAlias, Annotations);

    protected override TableExpressionBase WithAnnotations(IReadOnlyDictionary<string, IAnnotation> annotations)
        => new CteReferenceExpression(Name, Alias!, annotations);

    private static readonly Expression<Func<string, string, IReadOnlyDictionary<string, IAnnotation>, CteReferenceExpression>> QuoteTemplate =
        (name, alias, annotations) => new CteReferenceExpression(name, alias, annotations);

    public override Expression Quote()
        => Expression.New(((NewExpression)QuoteTemplate.Body).Constructor!,
            Expression.Constant(Name), Expression.Constant(Alias, typeof(string)),
            Expression.Constant(Annotations, typeof(IReadOnlyDictionary<string, IAnnotation>)));

    protected override void Print(ExpressionPrinter expressionPrinter)
        => expressionPrinter.Append(Name).Append(" AS ").Append(Alias!);

    public override bool Equals(object? obj)
        => obj is CteReferenceExpression other && Name == other.Name && base.Equals(other);

    public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), Name);
}

public abstract class SourceModifiedExpression : PostgresSqlExpression
{
    private protected SourceModifiedExpression() { }
}

public sealed class ForUpdateExpression : SourceModifiedExpression
{
    public ForUpdateExpression(SelectExpression source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Alias is not null)
            throw new ArgumentException("Expected an unaliased SELECT.", nameof(source));
        Source = source;
    }

    public SelectExpression Source { get; }

    protected override Expression VisitChildren(ExpressionVisitor visitor)
    {
        var source = (SelectExpression)visitor.Visit(Source)!;
        return ReferenceEquals(source, Source) ? this : new ForUpdateExpression(source);
    }
}

public sealed class UpdateReturningExpression : SourceModifiedExpression
{
    public UpdateReturningExpression(UpdateExpression source, IEnumerable<ProjectionExpression> returning)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(returning);
        Source = source;
        Returning = Array.AsReadOnly(returning.ToArray());
        if (Returning.Count == 0)
            throw new ArgumentException("RETURNING requires a projection.", nameof(returning));
    }

    public UpdateExpression Source { get; }
    public IReadOnlyList<ProjectionExpression> Returning { get; }

    protected override Expression VisitChildren(ExpressionVisitor visitor)
    {
        var source = (UpdateExpression)visitor.Visit(Source)!;
        var returning = Returning.Select(p => (ProjectionExpression)visitor.Visit(p)!).ToArray();
        return ReferenceEquals(source, Source) && Returning.SequenceEqual(returning)
            ? this : new UpdateReturningExpression(source, returning);
    }
}
