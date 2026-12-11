using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace ef.postgress.extensions.Generation;

// Opt-in, positive recognition: only closed filters and scalar projections of a
// mapped table qualify. Correlation, raw SQL, arbitrary methods, pagination and
// explicit query boundaries have evaluation semantics we cannot infer here.
internal sealed class RepeatedCteReads(Func<Expression, Expression> preprocess, Func<Expression, string> name)
    : ExpressionVisitor
{
    private readonly Dictionary<Expression, int> counts = new(ExpressionEqualityComparer.Instance);
    private readonly HashSet<ParameterExpression> lambdaParameters = new();
    private bool rewriting;

    internal static Expression Rewrite(Expression query, Func<Expression, Expression> preprocess, Func<Expression, string> name)
    {
        var visitor = new RepeatedCteReads(preprocess, name);
        visitor.Visit(query);
        visitor.rewriting = true;
        return visitor.Visit(query)!;
    }

    protected override Expression VisitLambda<T>(Expression<T> lambda)
    {
        if (!rewriting) lambdaParameters.UnionWith(lambda.Parameters);
        return base.VisitLambda(lambda);
    }

    protected override Expression VisitMethodCall(MethodCallExpression call)
    {
        if (rewriting)
        {
            if (counts.GetValueOrDefault(call) > 1)
                return new CteQueryExpression(preprocess(call), call.Method.ReturnType.GetGenericArguments()[0],
                    name(call), CteMaterialization.Default);
        }
        else if (IsTableRead(call))
            counts[call] = counts.GetValueOrDefault(call) + 1;
        return base.VisitMethodCall(call);
    }

    private bool IsTableRead(MethodCallExpression call)
    {
        // Where(...).Where(...).Select(...) with an optional final projection.
        Expression source = call;
        while (source is MethodCallExpression step && step.Method.DeclaringType == typeof(Queryable)
            && (step.Method.Name == nameof(Queryable.Where) || step == call && step.Method.Name == nameof(Queryable.Select)))
            source = step.Arguments[0];
        if (source is not EntityQueryRootExpression root || root.GetType() != typeof(EntityQueryRootExpression))
            return false;
        var entity = root.EntityType;
        if (entity.GetTableName() is null || entity.GetViewName() is not null || entity.GetSqlQuery() is not null
            || entity.GetFunctionName() is not null
            || entity.BaseType is not null || entity.GetDerivedTypes().Any()
            || entity.GetNavigations().Any(n => n.IsEagerLoaded) || entity.GetSkipNavigations().Any(n => n.IsEagerLoaded)
#if EFCORE9
            || entity.GetQueryFilter() is not null
#else
            || entity.GetDeclaredQueryFilters().Any()
#endif
            ) return false;
        for (Expression step = call; step is MethodCallExpression op; step = op.Arguments[0])
        {
            if (op.Arguments[1] is not UnaryExpression { Operand: LambdaExpression lambda }
                || lambda.Parameters.Count != 1 || !IsScalar(lambda.Body, lambda.Parameters[0], entity))
                return false;
        }
        return true;
    }

    private bool IsScalar(Expression value, ParameterExpression row, IEntityType entity) => value switch
    {
        MemberExpression member when member.Expression == row => entity.FindProperty(member.Member.Name) is { } property
            && (property.PropertyInfo == member.Member || property.FieldInfo == member.Member),
        ConstantExpression => true,
#if EFCORE9
        ParameterExpression p => !lambdaParameters.Contains(p) && p.Name?.StartsWith("__", StringComparison.Ordinal) == true,
#else
        QueryParameterExpression => true,
#endif
        BinaryExpression { Method: null, NodeType: ExpressionType.Equal or ExpressionType.NotEqual
            or ExpressionType.LessThan or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan
            or ExpressionType.GreaterThanOrEqual or ExpressionType.AndAlso or ExpressionType.OrElse } binary
            => IsScalar(binary.Left, row, entity) && IsScalar(binary.Right, row, entity),
        UnaryExpression { Method: null, NodeType: ExpressionType.Not } unary => IsScalar(unary.Operand, row, entity),
        NewExpression { Members: not null } projection => projection.Arguments.All(a => IsScalar(a, row, entity)),
        _ => false
    };
}
