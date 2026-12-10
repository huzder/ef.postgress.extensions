using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace ef.postgress.extensions.Generation;

public sealed class DmlSqlTranslatingVisitorFactory(RelationalSqlTranslatingExpressionVisitorDependencies dependencies)
    : IRelationalSqlTranslatingExpressionVisitorFactory
{
    public RelationalSqlTranslatingExpressionVisitor Create(QueryCompilationContext context,
        QueryableMethodTranslatingExpressionVisitor queryableVisitor)
        => new Visitor(dependencies, context, queryableVisitor);

    private sealed class Visitor(RelationalSqlTranslatingExpressionVisitorDependencies dependencies,
        QueryCompilationContext context, QueryableMethodTranslatingExpressionVisitor queryableVisitor)
        : NpgsqlSqlTranslatingExpressionVisitor(dependencies, context, queryableVisitor)
    {
        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method != DmlMarkers.ValueMethod)
                return base.VisitMethodCall(node);

            if (node.Arguments[0] is not ConstantExpression { Value: string entityName }
                || node.Arguments[1] is not ConstantExpression { Value: string propertyName }
                || node.Arguments[2] is not ConstantExpression { Value: int role }
                || node.Arguments[3] is not UnaryExpression { NodeType: ExpressionType.Convert, Type: var boxedType } boxed
                || boxedType != typeof(object))
                throw new NotSupportedException("RETURNING values must be SQL-translatable scalar expressions.");

            var entity = context.Model.FindEntityType(entityName)!;
            var property = entity.FindProperty(propertyName)!;
            var mapping = property.GetRelationalTypeMapping();
            var column = property.GetColumnName(StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema()))!;
            var factory = dependencies.SqlExpressionFactory;
            // The untyped marker's boxing is expression metadata only.
            // Default columns need a typed placeholder, not a constructed CLR default.
            var value = (DmlValueRole)role == DmlValueRole.InsertDefault
                ? factory.Constant(null, property.ClrType, mapping)
                : Visit(boxed.Operand) as SqlExpression
                    ?? throw new NotSupportedException("RETURNING values must be SQL-translatable scalar expressions.");
            value = factory.ApplyTypeMapping(value, mapping)!;
            // A standard SQL function node keeps the value visible to all EF
            // optimizers and parameter processors. It is never emitted as a function.
            return new SqlFunctionExpression(DmlSqlPlan.Prefix + role,
                [factory.ApplyDefaultTypeMapping(factory.Constant(column))!, value], property.IsNullable,
                [false, false], Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType, mapping);
        }
    }
}
