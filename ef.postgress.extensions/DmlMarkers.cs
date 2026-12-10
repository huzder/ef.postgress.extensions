using System.Linq.Expressions;
using System.Reflection;

namespace ef.postgress.extensions;

// Markers never execute. They keep expression arguments visible to EF parameter
// extraction and are lowered by the preprocessor before navigation expansion.
internal static class DmlMarkers
{
    internal static IQueryable<ReturningUpdate<T>> Update<T>(IQueryable<T> source,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters, string identity) => Throw<ReturningUpdate<T>>();
    internal static IQueryable<T> UpdateNew<T>(IQueryable<T> source,
        Expression<Func<UpdateSetters<T>, UpdateSetters<T>>> setters, string identity) => Throw<T>();
    internal static IQueryable<T> Delete<T>(IQueryable<T> source, string identity) => Throw<T>();
    internal static IQueryable<TEntity> Insert<TSource, TEntity>(IQueryable<TSource> source,
        IQueryable<TEntity> target, Expression<Func<TSource, TEntity>> values, string identity) => Throw<TEntity>();

    internal static IQueryable<ReturningUpdate<TEntity>> UpdateJoined<TSource, TEntity>(
        IQueryable<TSource> source, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters,
        string identity) => Throw<ReturningUpdate<TEntity>>();
    internal static IQueryable<TEntity> UpdateNewJoined<TSource, TEntity>(
        IQueryable<TSource> source, Expression<Func<TSource, TEntity>> target,
        Expression<Func<UpdateSetters<TSource, TEntity>, UpdateSetters<TSource, TEntity>>> setters,
        string identity) => Throw<TEntity>();
    internal static IQueryable<TEntity> DeleteJoined<TSource, TEntity>(
        IQueryable<TSource> source, Expression<Func<TSource, TEntity>> target,
        string identity) => Throw<TEntity>();

    internal static readonly MethodInfo NamedMethod =
        ((Func<IQueryable<int>, string, string, string, IQueryable<int>>)Named<int>).Method.GetGenericMethodDefinition();
    internal static readonly MethodInfo ValueMethod =
        ((Func<string, string, int, int, int>)Value<int>).Method.GetGenericMethodDefinition();

    private static IQueryable<T> Named<T>(IQueryable<T> source, string name, string operation, string entity)
        => Throw<T>();
    private static T Value<T>(string entity, string property, int role, T value)
        => throw new InvalidOperationException("Untranslated RETURNING value.");

    private static IQueryable<T> Throw<T>() => throw new InvalidOperationException("Untranslated RETURNING query.");
}

internal enum DmlValueRole { Current, Previous, Assignment, InsertValue, InsertDefault, Key }
