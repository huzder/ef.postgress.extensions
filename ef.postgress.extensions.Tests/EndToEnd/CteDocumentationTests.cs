using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ef.postgress.extensions.Tests.EndToEnd;

// Each named snippet is executable test code and the only source of the docs.
public sealed class CteDocumentationTests
{
    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Single_definition()
    {
        await using var db = await OpenAsync("single");
        // snippet: single
        var min = 2;
        var messages = db.Messages.Where(m => m.Id > min).AsCte();
        var rows = await messages.OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { 3, 4, 5 }, rows);
        await CaptureAsync(db, "single", 1);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Dependent_definitions()
    {
        await using var db = await OpenAsync("dependent");
        // snippet: dependent
        var min = 1;
        var max = 5;
        var initial = db.Messages.Where(m => m.Id > min).AsCte();
        var pending = initial.Where(m => m.State == 0).AsCte();
        var limited = pending.Where(m => m.Id < max).AsCte();
        var rows = await limited.OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { 2, 4 }, rows);
        await CaptureAsync(db, "dependent", 1);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Independent_definitions_join()
    {
        await using var db = await OpenAsync("independent");
        // snippet: independent
        var pending = db.Messages.Where(m => m.State == 0).AsCte();
        var processed = db.Messages.Where(m => m.State == 1).AsCte();
        var query = from p in pending
                    join done in processed on p.Id equals done.Id + 1
                    orderby p.Id
                    select new { p.Id, done.Text };
        var rows = await query.ToListAsync();
        // end-snippet
        Assert.Equal(new[] { (4, "three") }, rows.Select(x => (x.Id, x.Text)));
        await CaptureAsync(db, "independent", 1);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Repeated_reference()
    {
        await using var db = await OpenAsync("reuse");
        // snippet: reuse
        var pending = db.Messages.Where(m => m.State == 0 && m.Id > 2).AsCte();
        var query = from left in pending
                    join right in pending on left.State equals right.State
                    where left.Id < right.Id
                    orderby left.Id, right.Id
                    select new { LeftId = left.Id, RightId = right.Id };
        var rows = await query.ToListAsync();
        // end-snippet
        Assert.Equal(new[] { (4, 5) }, rows.Select(x => (x.LeftId, x.RightId)));
        await CaptureAsync(db, "reuse", 1);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Aggregate_consumer()
    {
        await using var db = await OpenAsync("aggregate");
        // snippet: aggregate
        var messages = db.Messages.AsCte();
        var rows = await messages.GroupBy(m => m.State)
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                State = g.Key,
                Count = g.Count(),
                AverageId = g.Average(m => m.Id)
            }).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { (0, 4, 3d), (1, 1, 3d) },
            rows.Select(x => (x.State, x.Count, x.AverageId)));
        await CaptureAsync(db, "aggregate", 1);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Set_operator_consumer()
    {
        await using var db = await OpenAsync("union");
        // snippet: union
        var early = db.Messages.Where(m => m.Id <= 3).AsCte();
        var pending = db.Messages.Where(m => m.State == 0).AsCte();
        var rows = await early.Select(m => m.Id)
            .Union(pending.Select(m => m.Id))
            .OrderBy(id => id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, rows);
        await CaptureAsync(db, "union", 1);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Parameter_changes()
    {
        await using var db = await OpenAsync("parameters");
        // snippet: parameters
        var state = 1;
        var query = db.Messages.Where(m => m.State == state).AsCte()
            .OrderBy(m => m.Id).Select(m => m.Id);

        var first = await query.ToListAsync();
        state = 0;
        var second = await query.ToListAsync();
        state = 99;
        var empty = await query.ToListAsync();
        // end-snippet
        Assert.Equal(new[] { 3 }, first);
        Assert.Equal(new[] { 1, 2, 4, 5 }, second);
        Assert.Empty(empty);
        await CaptureAsync(db, "parameters", 3);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Only_reachable_definitions_are_emitted()
    {
        await using var db = await OpenAsync("earlier");
        // snippet: earlier
        var all = db.Messages.AsCte();
        var unused = all.Where(m => m.State == 0).AsCte();
        // The unused expression does not participate in the final query.
        var rows = await all.OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, rows);
        Assert.NotNull(unused);
        await CaptureAsync(db, "earlier", 1);
    }

    private static string? OutputDirectory => Environment.GetEnvironmentVariable("POSTGRES_CTE_DOCS_DIRECTORY");

    private static async Task<ExampleContext> OpenAsync(string id)
    {
        var cs = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable(PostgresFactAttribute.ConnectionVariable)!)
        {
            Pooling = false,
            ApplicationName = $"cte-docs-{id}-{Guid.NewGuid():N}"
        };
        var db = new ExampleContext(new DbContextOptionsBuilder<ExampleContext>()
            .UseNpgsql(cs.ConnectionString).UsePostgresExtensions().Options);
        try
        {
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TEMP TABLE cte_docs_messages (
                    id integer PRIMARY KEY, state integer NOT NULL, text text NOT NULL
                );
                INSERT INTO cte_docs_messages VALUES
                    (1, 0, 'one'), (2, 0, 'two'), (3, 1, 'three'), (4, 0, 'four'), (5, 0, 'five');
                """);
            // Opt-in only, in CI's disposable database with synthetic data.
            // Duration logging records completed Execute messages, not Parse/Bind.
            if (!string.IsNullOrWhiteSpace(OutputDirectory))
                await db.Database.ExecuteSqlRawAsync("""
                    SET log_min_duration_statement = 0;
                    SET log_parameter_max_length = -1;
                    """);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private sealed record ServerEntry(string Sql, string Message, string? Detail, string? Timestamp);

    private static async Task CaptureAsync(ExampleContext db, string id, int expectedExecutions)
    {
        var output = OutputDirectory;
        if (string.IsNullOrWhiteSpace(output))
            return;

        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var application = new NpgsqlConnectionStringBuilder(connection.ConnectionString).ApplicationName;
        // Stop logging before reading the log; otherwise polling would log itself.
        await using (var stop = new NpgsqlCommand("SET log_min_duration_statement = -1", connection))
            await stop.ExecuteNonQueryAsync();

        // The database logging collector is asynchronous. Poll its actual JSON file
        // using a server-side SQL function, never the EF command's CommandText.
        for (var attempt = 0; attempt < 50; attempt++)
        {
            await using var read = new NpgsqlCommand(
                "SELECT pg_read_file(pg_current_logfile('jsonlog'))", connection);
            var raw = await read.ExecuteScalarAsync() as string
                ?? throw new InvalidOperationException("Enable PostgreSQL logging_collector and jsonlog for documentation.");
            var entries = new List<ServerEntry>();
            foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); }
                catch (JsonException) { continue; } // collector may be writing the final line
                using (doc)
                {
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("application_name", out var app) || app.GetString() != application
                        || !root.TryGetProperty("message", out var msg))
                        continue;
                    var message = msg.GetString()!;
                    var match = Regex.Match(message, @"\b(?:execute [^:]+|statement):\s*(WITH\b[\s\S]*)$",
                        RegexOptions.IgnoreCase);
                    if (!match.Success)
                        continue;
                    entries.Add(new(match.Groups[1].Value, message,
                        root.TryGetProperty("detail", out var detail) ? detail.GetString() : null,
                        root.TryGetProperty("timestamp", out var stamp) ? stamp.GetString() : null));
                }
            }
            if (entries.Count >= expectedExecutions)
            {
                Assert.Equal(expectedExecutions, entries.Count);
                if (id is "reuse" or "earlier")
                    Assert.All(entries, entry => Assert.DoesNotContain("__ef_cte_1 AS (", entry.Sql));
                if (id == "parameters")
                {
                    Assert.All(entries, entry => Assert.Contains("$1", entry.Sql));
                    Assert.Contains("1", entries[0].Detail ?? "");
                    Assert.Contains("0", entries[1].Detail ?? "");
                    Assert.Contains("99", entries[2].Detail ?? "");
                }
                Directory.CreateDirectory(output);
                await File.WriteAllTextAsync(Path.Combine(output, id + ".json"),
                    JsonSerializer.Serialize(new { Id = id, PostgreSql = connection.PostgreSqlVersion.ToString(),
                        Executions = entries }, new JsonSerializerOptions { WriteIndented = true }));
                return;
            }
            await Task.Delay(100);
        }
        throw new InvalidOperationException($"Missing server Execute log for '{id}' ({expectedExecutions} expected).");
    }

    private sealed class ExampleContext(DbContextOptions<ExampleContext> options) : DbContext(options)
    {
        public DbSet<Message> Messages => Set<Message>();
        protected override void OnModelCreating(ModelBuilder model)
        {
            var entity = model.Entity<Message>().ToTable("cte_docs_messages");
            entity.HasKey(m => m.Id);
            entity.Property(m => m.Id).HasColumnName("id");
            entity.Property(m => m.State).HasColumnName("state");
            entity.Property(m => m.Text).HasColumnName("text");
        }
    }

    private sealed class Message
    {
        public int Id { get; set; }
        public int State { get; set; }
        public string Text { get; set; } = string.Empty;
    }
}
