using System.Data;
using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace ef.postgress.extensions.Generation;

/// <summary>Metadata for a scalar PostgreSQL provider parameter of a prepared SQL shape.</summary>
public sealed record PreparedCteParameter(
    string Name, NpgsqlDbType Type, int Size = 0, byte Precision = 0, byte Scale = 0);

/// <summary>
/// A fixed SQL shape prepared on a JIT build host. Execution needs only Npgsql,
/// not EF metadata, reflection, expression compilation or a runtime DbContext.
/// Values must already be in provider representation and fit this SQL shape.
/// </summary>
public sealed class PreparedCteCommand
{
    public PreparedCteCommand(string commandText, IEnumerable<PreparedCteParameter> parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);
        ArgumentNullException.ThrowIfNull(parameters);
        CommandText = commandText;
        Parameters = Array.AsReadOnly(parameters.ToArray());
        if (Parameters.Any(p => string.IsNullOrWhiteSpace(p.Name) || !Supports(p.Type))
            || Parameters.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Parameters.Count)
            throw new ArgumentException("Expected unique, named, supported scalar PostgreSQL parameters.", nameof(parameters));
    }

    public string CommandText { get; }
    public IReadOnlyList<PreparedCteParameter> Parameters { get; }

    /// <summary>Creates an ordinary Npgsql command; the caller owns the command and connection.</summary>
    public NpgsqlCommand CreateCommand(NpgsqlConnection connection,
        IReadOnlyDictionary<string, object?> providerValues, NpgsqlTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(providerValues);
        if (providerValues.Count != Parameters.Count ||
            Parameters.Any(p => !providerValues.ContainsKey(p.Name)))
            throw new ArgumentException("Provide exactly the prepared provider parameter names.", nameof(providerValues));

        var command = new NpgsqlCommand(CommandText, connection, transaction);
        try
        {
            foreach (var p in Parameters)
                command.Parameters.Add(new NpgsqlParameter(p.Name, p.Type)
                {
                    Size = p.Size, Precision = p.Precision, Scale = p.Scale,
                    Value = providerValues[p.Name] ?? DBNull.Value
                });
            return command;
        }
        catch
        {
            command.Dispose();
            throw;
        }
    }

    internal static bool Supports(NpgsqlDbType type) => type is
        NpgsqlDbType.Boolean or NpgsqlDbType.Smallint or NpgsqlDbType.Integer or NpgsqlDbType.Bigint
        or NpgsqlDbType.Real or NpgsqlDbType.Double or NpgsqlDbType.Numeric
        or NpgsqlDbType.Text or NpgsqlDbType.Varchar or NpgsqlDbType.Uuid or NpgsqlDbType.Bytea
        or NpgsqlDbType.Date or NpgsqlDbType.Timestamp or NpgsqlDbType.TimestampTz;
}

/// <summary>Snapshot of the provider-side SQL and already converted parameter values.</summary>
public sealed record PreparedCteSnapshot(
    PreparedCteCommand Command, IReadOnlyDictionary<string, object?> ProviderValues);

public static class CtePreparationExtensions
{
    /// <summary>
    /// Freeze a translated command on the build host. SQL may have been specialized
    /// for the supplied EF parameter values (e.g. nulls or collection expansion).
    /// The snapshot preserves those exact provider values; reuse with other values
    /// is only valid when the caller knows that the SQL shape remains equivalent.
    /// </summary>
    [RequiresUnreferencedCode("Preparing a query uses EF runtime translation.")]
    [RequiresDynamicCode("Preparing a query uses EF runtime translation.")]
    public static PreparedCteSnapshot Prepare(this IQueryable source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var prototype = source.CreateDbCommand();
        if (prototype is not NpgsqlCommand)
            throw new NotSupportedException("Expected a PostgreSQL command.");

        var metadata = new List<PreparedCteParameter>();
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (NpgsqlParameter p in prototype.Parameters)
        {
            if (p.Direction != ParameterDirection.Input || !PreparedCteCommand.Supports(p.NpgsqlDbType))
                throw new NotSupportedException("The prepared path currently supports built-in scalar input parameters only.");
            metadata.Add(new(p.ParameterName, p.NpgsqlDbType, p.Size, p.Precision, p.Scale));
            values.Add(p.ParameterName, p.Value is DBNull ? null : p.Value);
        }
        return new(new PreparedCteCommand(prototype.CommandText, metadata),
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>(values));
    }
}
