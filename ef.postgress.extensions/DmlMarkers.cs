using System.Linq.Expressions;
using System.Reflection;

namespace ef.postgress.extensions;

// Scalar-only transport through EF's projection binder. Query-level
// operators no longer use marker methods.
internal static class DmlMarkers
{
    internal static readonly MethodInfo ValueMethod =
        ((Func<string, string, int, object?, object?>)Value).Method;

    internal static Expression MarkValue(string entity, string property, DmlValueRole role, Expression value)
        => Expression.Convert(Expression.Call(ValueMethod, Expression.Constant(entity),
            Expression.Constant(property), Expression.Constant((int)role),
            Expression.Convert(value, typeof(object))), value.Type);

    private static object? Value(string entity, string property, int role, object? value)
        => throw new InvalidOperationException("Untranslated RETURNING value.");

}

internal enum DmlValueRole { Current, Previous, Assignment, InsertValue, InsertDefault, Key }

internal enum DmlOperation { Insert, Update, UpdateNew, Delete }
