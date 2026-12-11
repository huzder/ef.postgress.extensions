using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using ef.postgress.extensions.Syntax;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace ef.postgress.extensions.Generation;

// Assign a canonical name BEFORE EF navigation expansion clones and renames
// lambda parameters. Names are deterministic within the query cache key.
public sealed class CtePreprocessorFactory(
    QueryTranslationPreprocessorDependencies dependencies,
    RelationalQueryTranslationPreprocessorDependencies relationalDependencies)
    : IQueryTranslationPreprocessorFactory
{
    public QueryTranslationPreprocessor Create(QueryCompilationContext context)
        => new Preprocessor(dependencies, relationalDependencies, context);

    private sealed class Preprocessor(
        QueryTranslationPreprocessorDependencies dependencies,
        RelationalQueryTranslationPreprocessorDependencies relationalDependencies,
        QueryCompilationContext context)
        : RelationalQueryTranslationPreprocessor(dependencies, relationalDependencies, context)
    {
        public override Expression Process(Expression query)
        {
            var roots = new PrepareRoots(context.Model, Preprocess);
            return Preprocess(roots.Visit(query)!);
        }

        private Expression Preprocess(Expression query) => base.Process(query);
    }

    private sealed class PrepareRoots(Microsoft.EntityFrameworkCore.Metadata.IModel model,
        Func<Expression, Expression> preprocess) : ExpressionVisitor
    {
        private readonly Dictionary<Expression, string> definitions = new(ExpressionEqualityComparer.Instance);
        private readonly Dictionary<PostgresQueryRoot, RelationalQuerySyntax> preparedCtes = new();
        private int nextName;
        private string NewName() => $"__ef_cte_{nextName++}";

        private string Name(Expression node)
        {
            if (!definitions.TryGetValue(node, out var name))
            {
                name = NewName();
                definitions.Add(node, name);
            }
            return name;
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is not PostgresQueryRoot root)
                return base.VisitExtension(node);

            if (root is ICteIdentity && preparedCtes.TryGetValue(root, out var previous)) return previous;
            var source = Visit(root.Source)!;
            var operands = root.Operands.Select(e => Visit(e)!).ToArray();
            // Dependencies have already been named. Compose the inner query
            // with ordinary EF preprocessing, then expose an opaque root.
            var prepared = root.Prepare(model, source, operands, Name, preprocess);
            if (root is ICteIdentity) preparedCtes.Add(root, prepared);
            return prepared;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var postgresOrder = node.Method.DeclaringType == typeof(Extensions) && node.Method.Name == nameof(Extensions.DistinctOn);
            if (postgresOrder || node.Method.DeclaringType == typeof(Queryable) && node.Method.Name == nameof(Queryable.DistinctBy))
            {
                if (node.Arguments.Count > 2 && node.Arguments[2] is not ConstantExpression { Value: null })
                    throw new NotSupportedException("DistinctBy with a custom .NET comparer cannot be translated to PostgreSQL.");
                var key = (LambdaExpression)((UnaryExpression)Visit(node.Arguments[1])!).Operand;
                return new DistinctOnQueryExpression(preprocess(Visit(node.Arguments[0])!), key, postgresOrder);
            }

            // Quoted shorthand arrives as a CLR call, not as an executed
            // extension. Normalize it directly to a prepared root.
            if (node.Method.DeclaringType == typeof(Queryable) && node.Method.Name == nameof(Queryable.Select)
                && node.Arguments[1] is UnaryExpression { Operand: LambdaExpression selector }
                && selector.Parameters.Count == 1
                && selector.Body is MethodCallExpression rowMarker
                && RowLockMarker.TryGetRowMode(rowMarker, out var mode)
                && ReferenceEquals(rowMarker.Arguments[0], selector.Parameters[0]))
                return new RowLockQueryExpression(preprocess(Visit(node.Arguments[0])!),
                    selector.ReturnType, mode, RowLockWait.Wait);
            if (RowLockMarker.TryGetRowMode(node, out _))
                throw RowLockMarker.Untranslated();

            if (node.Method.DeclaringType == typeof(Extensions) && node.Method.Name == nameof(Extensions.AsCte))
            {
                var source = Visit(node.Arguments[0])!;
                var materialization = CteMaterialization.Default;
                if (node.Arguments.Count == 2)
                {
                    if (node.Arguments[1] is not ConstantExpression { Value: CteMaterialization value } || !Enum.IsDefined(value))
                        throw new ArgumentException("Expected a valid CTE materialization mode.");
                    materialization = value;
                }
                if (source is CteQueryExpression existing)
                    return node.Arguments.Count == 1 || existing.Mode == materialization ? existing
                        : new CteQueryExpression(existing.Source, existing.ElementType, NewName(), materialization);
                return new CteQueryExpression(preprocess(source), node.Method.GetGenericArguments()[0], NewName(), materialization);
            }
            if (node.Method.DeclaringType == typeof(Extensions) && node.Method.Name == nameof(Extensions.WithCteReuse))
                return RepeatedCteReads.Rewrite(Visit(node.Arguments[0])!, preprocess, Name);

            return base.VisitMethodCall(node);
        }
    }
}

// Keep the complete CTE body in a standard EF SelectExpression until the SQL
// generator. Only the name is metadata; parameters and SQL nodes stay visitable.
internal sealed partial class CteTranslatingVisitor : NpgsqlQueryableMethodTranslatingExpressionVisitor
{
    internal const string AnnotationName = "PostgresExtensions:Cte";
    internal const string MaterializationAnnotation = "PostgresExtensions:CteMaterialization";
    private readonly RelationalQueryCompilationContext compilation;

    internal CteTranslatingVisitor(
        QueryableMethodTranslatingExpressionVisitorDependencies dependencies,
        RelationalQueryableMethodTranslatingExpressionVisitorDependencies relationalDependencies,
        RelationalQueryCompilationContext compilation,
        INpgsqlSingletonOptions options)
        : base(dependencies, relationalDependencies, compilation, options)
    {
        this.compilation = compilation;
    }

    private CteTranslatingVisitor(CteTranslatingVisitor parent) : base(parent)
    {
        compilation = parent.compilation;
    }

    protected override QueryableMethodTranslatingExpressionVisitor CreateSubqueryVisitor()
        => new CteTranslatingVisitor(this);

    protected override Expression VisitExtension(Expression node)
        => node is RelationalQuerySyntax syntax ? syntax.Accept(this) : base.VisitExtension(node);

    internal ShapedQueryExpression TranslateCte(CteQueryExpression syntax)
        => TranslateBoundary(syntax.Source, new Dictionary<string, IAnnotation>(StringComparer.Ordinal)
        {
            [AnnotationName] = new Annotation(AnnotationName, syntax.Name),
            [MaterializationAnnotation] = new Annotation(MaterializationAnnotation, syntax.Mode)
        });

    internal ShapedQueryExpression TranslateDeleteReturning(DeleteReturningQueryExpression syntax)
        => TranslateReturning(syntax, DmlOperation.Delete);

    internal ShapedQueryExpression TranslateInsertReturning(InsertReturningQueryExpression syntax)
        => TranslateReturning(syntax, DmlOperation.Insert);

    internal ShapedQueryExpression TranslateUpdateReturning(UpdateReturningQueryExpression syntax)
        => TranslateReturning(syntax, syntax.BothImages ? DmlOperation.Update : DmlOperation.UpdateNew);

    private ShapedQueryExpression TranslateReturning(ReturningQueryExpression syntax, DmlOperation operation)
    {
        var entity = compilation.Model.FindEntityType(syntax.Entity)
            ?? throw new InvalidOperationException("Missing RETURNING entity metadata.");
        var annotations = new Dictionary<string, IAnnotation>(StringComparer.Ordinal)
        {
            [AnnotationName] = new Annotation(AnnotationName, syntax.Name),
            [DmlLowering.OperationAnnotation] = new Annotation(DmlLowering.OperationAnnotation, operation),
            [DmlLowering.TableAnnotation] = new Annotation(DmlLowering.TableAnnotation, entity.GetTableName())
        };
        if (entity.GetSchema() is string schema)
            annotations[DmlLowering.SchemaAnnotation] = new Annotation(DmlLowering.SchemaAnnotation, schema);
        return TranslateBoundary(syntax.Source, annotations);
    }

    internal ShapedQueryExpression TranslateRowLock(RowLockQueryExpression syntax)
        => TranslateBoundary(syntax.Source, new Dictionary<string, IAnnotation>(StringComparer.Ordinal)
        {
            [RowLockMarker.ModeAnnotation] = new Annotation(RowLockMarker.ModeAnnotation, (int)syntax.Mode),
            [RowLockMarker.WaitAnnotation] = new Annotation(RowLockMarker.WaitAnnotation, (int)syntax.Wait)
        }, rowLock: true, lockTarget: syntax.Target);

    // The relational primitive: preserve the EF shaper and create a local
    // SELECT boundary. Operation-specific visitors only supply the semantics.
    private ShapedQueryExpression TranslateBoundary(Expression source,
        IReadOnlyDictionary<string, IAnnotation> metadata, bool rowLock = false, LambdaExpression? lockTarget = null)
    {
        if (Visit(source) is not ShapedQueryExpression shaped
            || shaped.QueryExpression is not SelectExpression select)
            throw new NotSupportedException("PostgreSQL syntax requires a translatable relational SELECT.");

        var targets = rowLock ? RowLockTargets.Resolve(select, shaped.ShaperExpression, lockTarget) : null;
        var lockOrderings = rowLock ? select.Orderings.ToArray() : null;
        select.PushdownIntoSubquery();
        var inner = (SelectExpression)select.Tables.Single();
        var annotations = inner.GetAnnotations().ToDictionary(a => a.Name, StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
            annotations[key] = value;
        var tables = inner.Tables.ToList();
        if (targets is not null)
        {
            annotations[RowLockMarker.TargetCountAnnotation] = new Annotation(RowLockMarker.TargetCountAnnotation, targets.Count);
            tables = tables.Select(t => RowLockTargets.Mark(t, targets)).ToList();
        }
        var marked = new SelectExpression(inner.Alias, tables, inner.Predicate,
            inner.GroupBy.ToList(), inner.Having, inner.Projection.ToList(), inner.IsDistinct,
            lockOrderings?.ToList() ?? inner.Orderings.ToList(), inner.Offset, inner.Limit, inner.Tags.ToHashSet(),
            annotations, compilation.SqlAliasManager, isMutable: false);
        new ReplaceTable(inner, marked).Visit(select);
        return shaped;
    }

    private sealed class ReplaceTable(SelectExpression source, SelectExpression replacement) : ExpressionVisitor
    {
        protected override Expression VisitExtension(Expression node)
            => ReferenceEquals(node, source) ? replacement : base.VisitExtension(node);
    }
}

public sealed class CteTranslatingVisitorFactory(
    QueryableMethodTranslatingExpressionVisitorDependencies dependencies,
    RelationalQueryableMethodTranslatingExpressionVisitorDependencies relationalDependencies,
    INpgsqlSingletonOptions options) : IQueryableMethodTranslatingExpressionVisitorFactory
{
    public QueryableMethodTranslatingExpressionVisitor Create(QueryCompilationContext context)
        => new CteTranslatingVisitor(dependencies, relationalDependencies,
            (RelationalQueryCompilationContext)context, options);
}

public sealed class CtePostprocessorFactory(
    QueryTranslationPostprocessorDependencies dependencies,
    RelationalQueryTranslationPostprocessorDependencies relationalDependencies)
    : IQueryTranslationPostprocessorFactory
{
    public QueryTranslationPostprocessor Create(QueryCompilationContext context)
        => new Postprocessor(dependencies, relationalDependencies, (RelationalQueryCompilationContext)context);

    private sealed class Postprocessor(
        QueryTranslationPostprocessorDependencies dependencies,
        RelationalQueryTranslationPostprocessorDependencies relationalDependencies,
        RelationalQueryCompilationContext context)
        : NpgsqlQueryTranslationPostprocessor(dependencies, relationalDependencies, context)
    {
        protected override Expression Prune(Expression query) => new Pruner().Prune(query);
    }

    // Each occurrence of a CTE must expose the same complete projection, even
    // when different consumers reference different subsets of its columns.
    private sealed class Pruner : NpgsqlSqlTreePruner
    {
        protected override SelectExpression PruneSelect(SelectExpression select, bool preserveProjection)
        {
            if (select.FindAnnotation(DmlLowering.OperationAnnotation) is not null)
            {
                // Pushdown may add internal identifier columns which aren't
                // part of the returned image. Keep every marker, plus any
                // actually referenced projection (unsupported extras fail closed).
                var referenced = select.Alias is string alias
                    ? ReferencedColumnMap.GetValueOrDefault(alias) : null;
                var projection = select.Projection.Where(p => DmlSqlPlan.TryRead(p, out _)
                    || referenced?.Contains(p.Alias) == true).ToArray();
                select = select.Update(select.Tables, select.Predicate, select.GroupBy, select.Having,
                    projection, select.Orderings, select.Offset, select.Limit);
            }
            return base.PruneSelect(select, preserveProjection
                || select.FindAnnotation(CteTranslatingVisitor.AnnotationName) is not null
                || select.FindAnnotation(RowLockMarker.ModeAnnotation) is not null);
        }
    }
}
