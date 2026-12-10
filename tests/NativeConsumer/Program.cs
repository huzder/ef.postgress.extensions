using System.Runtime.CompilerServices;
using Npgsql;

var connectionString = Environment.GetEnvironmentVariable("POSTGRES_E2E_CONNECTION")
    ?? throw new InvalidOperationException("E2E connection missing.");
if (Environment.GetEnvironmentVariable("EXPECT_NATIVE") == "true" && RuntimeFeature.IsDynamicCodeSupported)
    throw new InvalidOperationException("Expected an actual NativeAOT executable.");

await using var dataSource = new NpgsqlSlimDataSourceBuilder(connectionString).Build();
await using var connection = await dataSource.OpenConnectionAsync();
await using (var seed = new NpgsqlCommand(
    "CREATE TEMP TABLE package_messages (id integer PRIMARY KEY); INSERT INTO package_messages VALUES (1), (2), (3);", connection))
    await seed.ExecuteNonQueryAsync();

var plan = PreparedQuery.Create();
var name = plan.Parameters.Single().Name;
foreach (var min in new[] { 1, 2, 3 })
{
    await using var command = plan.CreateCommand(connection, new Dictionary<string, object?> { [name] = min });
    await using var reader = await command.ExecuteReaderAsync();
    var rows = new List<int>();
    while (await reader.ReadAsync()) rows.Add(reader.GetInt32(0));
    if (!rows.OrderBy(x => x).SequenceEqual(Enumerable.Range(min + 1, 3 - min)))
        throw new InvalidOperationException("Incorrect prepared CTE results.");
}
Console.WriteLine($"Prepared CTE execution passed; dynamic code supported: {RuntimeFeature.IsDynamicCodeSupported}");
