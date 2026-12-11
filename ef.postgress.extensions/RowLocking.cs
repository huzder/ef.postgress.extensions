using System.Linq.Expressions;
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
        var provider = RequireEf(query);
        if (!Enum.IsDefined(wait))
            throw new ArgumentOutOfRangeException(nameof(wait));
        return provider.CreateQuery<T>(new RowLockExpression<T>(provider, query.Expression, mode, wait));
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
