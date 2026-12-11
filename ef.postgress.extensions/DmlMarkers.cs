using System.Linq.Expressions;
using System.Reflection;
using ef.postgress.extensions.Generation;
using Microsoft.EntityFrameworkCore.Query;

namespace ef.postgress.extensions;

// Markers never execute. They keep expression arguments visible to EF parameter
// extraction and are lowered by the preprocessor before navigation expansion.
internal static class DmlMarkers
{
    internal static IQueryable<ReturningUpdate<T>> Update<T>(IQueryable<T> source,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters, string identity, [NotParameterized] DmlLowering builder) => Throw<ReturningUpdate<T>>();
    internal static IQueryable<T> UpdateNew<T>(IQueryable<T> source,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters, string identity, [NotParameterized] DmlLowering builder) => Throw<T>();
    internal static IQueryable<T> Delete<T>(IQueryable<T> source, string identity, [NotParameterized] DmlLowering builder) => Throw<T>();
    internal static IQueryable<TEntity> Insert<TSource, TEntity>(IQueryable<TSource> source,
        IQueryable<TEntity> target, Expression<Func<TSource, TEntity>> values, string identity, [NotParameterized] DmlLowering builder) => Throw<TEntity>();

    internal static IQueryable<ReturningUpdate<TEntity>> UpdateJoined<TSource, TEntity>(
        IQueryable<TSource> source, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters,
        string identity, [NotParameterized] DmlLowering builder) => Throw<ReturningUpdate<TEntity>>();
    internal static IQueryable<TEntity> UpdateNewJoined<TSource, TEntity>(
        IQueryable<TSource> source, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters,
        string identity, [NotParameterized] DmlLowering builder) => Throw<TEntity>();
    internal static IQueryable<TEntity> DeleteJoined<TSource, TEntity>(
        IQueryable<TSource> source, Expression<Func<TSource, TEntity>> target,
        string identity, [NotParameterized] DmlLowering builder) => Throw<TEntity>();

    internal static readonly MethodInfo NamedMethod =
        ((Func<IQueryable<int>, string, int, string, IQueryable<int>>)Named<int>).Method.GetGenericMethodDefinition();
    internal static readonly MethodInfo ValueMethod =
        ((Func<string, string, int, object?, object?>)Value).Method;

    internal static MethodCallExpression Name<T>(Expression source, string name, DmlOperation operation, string entity)
        => Expression.Call(((Func<IQueryable<T>, string, int, string, IQueryable<T>>)Named<T>).Method,
            source, Expression.Constant(name), Expression.Constant((int)operation), Expression.Constant(entity));

    internal static Expression MarkValue(string entity, string property, DmlValueRole role, Expression value)
        => Expression.Convert(Expression.Call(ValueMethod, Expression.Constant(entity),
            Expression.Constant(property), Expression.Constant((int)role),
            Expression.Convert(value, typeof(object))), value.Type);

    private static IQueryable<T> Named<T>(IQueryable<T> source, string name, int operation, string entity)
        => Throw<T>();
    private static object? Value(string entity, string property, int role, object? value)
        => throw new InvalidOperationException("Untranslated RETURNING value.");

    private static IQueryable<T> Throw<T>() => throw new InvalidOperationException("Untranslated RETURNING query.");
}

internal enum DmlValueRole { Current, Previous, Assignment, InsertValue, InsertDefault, Key }

internal enum DmlOperation { Insert, Update, UpdateNew, Delete }
