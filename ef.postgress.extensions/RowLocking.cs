using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Query;
using ef.postgress.extensions.Syntax;

namespace ef.postgress.extensions;

/// <summary>PostgreSQL row-lock wait behavior.</summary>
public enum RowLockWait
{
    Wait,
    NoWait,
    SkipLocked
}

public static partial class Extensions
{
    /// <summary>Locks selected rows with FOR UPDATE.</summary>
    public static IQueryable<T> AsForUpdate<T>(this IQueryable<T> query, RowLockWait wait = RowLockWait.Wait)
        => Lock(query, RowLockMode.Update, wait);

    public static IQueryable<T> AsForNoKeyUpdate<T>(this IQueryable<T> query, RowLockWait wait = RowLockWait.Wait)
        => Lock(query, RowLockMode.NoKeyUpdate, wait);

    public static IQueryable<T> AsForShare<T>(this IQueryable<T> query, RowLockWait wait = RowLockWait.Wait)
        => Lock(query, RowLockMode.Share, wait);

    public static IQueryable<T> AsForKeyShare<T>(this IQueryable<T> query, RowLockWait wait = RowLockWait.Wait)
        => Lock(query, RowLockMode.KeyShare, wait);

    // Identity projection syntax: query.Select(row => row.ForUpdate()).
    // These markers are never allowed to execute as CLR methods.
    public static T ForUpdate<T>(this T row) => throw RowLockMarker.Untranslated();
    public static T ForNoKeyUpdate<T>(this T row) => throw RowLockMarker.Untranslated();
    public static T ForShare<T>(this T row) => throw RowLockMarker.Untranslated();
    public static T ForKeyShare<T>(this T row) => throw RowLockMarker.Untranslated();

    private static IQueryable<T> Lock<T>(IQueryable<T> query, RowLockMode mode, RowLockWait wait)
    {
        RequireEf(query);
        if (!Enum.IsDefined(wait))
            throw new ArgumentOutOfRangeException(nameof(wait));
        return query.Provider.CreateQuery<T>(new RowLockExpression<T>(query.Expression, mode, wait));
    }
}

internal enum RowLockMode
{
    Update,
    NoKeyUpdate,
    Share,
    KeyShare
}

internal static class RowLockMarker
{
    internal const string ModeAnnotation = "PostgresExtensions:RowLockMode";
    internal const string WaitAnnotation = "PostgresExtensions:RowLockWait";

    internal static readonly MethodInfo Method =
        ((Func<IQueryable<int>, int, int, IQueryable<int>>)Apply<int>).Method.GetGenericMethodDefinition();

    private static IQueryable<T> Apply<T>(IQueryable<T> query, [NotParameterized] int mode, [NotParameterized] int wait)
        => throw Untranslated();

    internal static MethodCallExpression Call<T>(Expression source, RowLockMode mode, RowLockWait wait)
        => Expression.Call(((Func<IQueryable<T>, int, int, IQueryable<T>>)Apply<T>).Method,
            source, Expression.Constant((int)mode), Expression.Constant((int)wait));

    // Only the identity-projection shorthand is first encountered with erased types.
    internal static MethodCallExpression Call(Expression source, Type element, RowLockMode mode, RowLockWait wait)
        => Expression.Call(Method.MakeGenericMethod(element), source,
            Expression.Constant((int)mode), Expression.Constant((int)wait));

    internal static bool TryGetRowMode(MethodCallExpression call, out RowLockMode mode)
    {
        mode = call.Method.Name switch
        {
            nameof(Extensions.ForUpdate) => RowLockMode.Update,
            nameof(Extensions.ForNoKeyUpdate) => RowLockMode.NoKeyUpdate,
            nameof(Extensions.ForShare) => RowLockMode.Share,
            nameof(Extensions.ForKeyShare) => RowLockMode.KeyShare,
            _ => (RowLockMode)(-1)
        };
        return call.Method.DeclaringType == typeof(Extensions) && call.Arguments.Count == 1
            && Enum.IsDefined(mode);
    }

    internal static InvalidOperationException Untranslated()
        => new("A row-lock marker is only supported as an identity SELECT projection; use AsForUpdate/AsForShare on the query source.");
}
