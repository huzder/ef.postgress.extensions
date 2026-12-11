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

    /// <summary>Lock rows of the selected table, or tables in an anonymous projection, with FOR UPDATE OF.</summary>
    public static IQueryable<T> AsForUpdateOf<T, TTarget>(this IQueryable<T> query,
        Expression<Func<T, TTarget>> target, RowLockWait wait = RowLockWait.Wait)
        => Lock(query, RowLockMode.Update, wait, [Expression.Quote(target)]);

    public static IQueryable<T> AsForNoKeyUpdateOf<T, TTarget>(this IQueryable<T> query,
        Expression<Func<T, TTarget>> target, RowLockWait wait = RowLockWait.Wait)
        => Lock(query, RowLockMode.NoKeyUpdate, wait, [Expression.Quote(target)]);

    public static IQueryable<T> AsForShareOf<T, TTarget>(this IQueryable<T> query,
        Expression<Func<T, TTarget>> target, RowLockWait wait = RowLockWait.Wait)
        => Lock(query, RowLockMode.Share, wait, [Expression.Quote(target)]);

    public static IQueryable<T> AsForKeyShareOf<T, TTarget>(this IQueryable<T> query,
        Expression<Func<T, TTarget>> target, RowLockWait wait = RowLockWait.Wait)
        => Lock(query, RowLockMode.KeyShare, wait, [Expression.Quote(target)]);

    // Identity projection syntax: query.Select(row => row.ForUpdate()).
    // These markers are never allowed to execute as CLR methods.
    public static T ForUpdate<T>(this T row) => throw RowLockMarker.Untranslated();
    public static T ForNoKeyUpdate<T>(this T row) => throw RowLockMarker.Untranslated();
    public static T ForShare<T>(this T row) => throw RowLockMarker.Untranslated();
    public static T ForKeyShare<T>(this T row) => throw RowLockMarker.Untranslated();

    private static IQueryable<T> Lock<T>(IQueryable<T> query, RowLockMode mode, RowLockWait wait,
        IReadOnlyList<Expression>? operands = null)
    {
        var provider = RequireEf(query);
        if (!Enum.IsDefined(wait))
            throw new ArgumentOutOfRangeException(nameof(wait));
        return provider.CreateQuery<T>(new RowLockExpression<T>(provider, query.Expression, mode, wait, operands ?? []));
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
    internal const string TargetAnnotation = "PostgresExtensions:RowLockTarget";
    internal const string TargetCountAnnotation = "PostgresExtensions:RowLockTargetCount";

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
