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

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Update_returning_both_images()
    {
        await using var db = await OpenAsync("update");
        // snippet: update
        var delta = 10;
        var updated = db.Messages.Where(m => m.Id <= 2)
            .AsReturningUpdate(set => set
                .Set(m => m.State, m => m.State + delta)
                .Set(m => m.Text, m => m.Text + "!"));

        var rows = await updated.OrderBy(m => m.Updated.Id)
            .Select(m => new { m.Updated.Id, Before = m.Prev.State, After = m.Updated.State, m.Updated.Text })
            .ToListAsync();
        // end-snippet
        Assert.Equal(new[] { (1, 0, 10, "one!"), (2, 0, 10, "two!") },
            rows.Select(r => (r.Id, r.Before, r.After, r.Text)));
        await CaptureAsync(db, "update", 1);
        Assert.Equal(2, await db.Messages.CountAsync(m => m.State == 10));
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Update_returning_new_and_reuse()
    {
        await using var db = await OpenAsync("update-new");
        // snippet: update-new
        var updated = db.Messages.Where(m => m.Id == 3)
            .AsReturningUpdateNew(set => set.Set(m => m.State, m => m.State + 1));

        var query = from a in updated
                    join b in updated on a.Id equals b.Id
                    select new { a.Id, a.State, b.Text };
        var rows = await query.ToListAsync();
        // end-snippet
        Assert.Equal((3, 2, "three"), rows.Select(r => (r.Id, r.State, r.Text)).Single());
        await CaptureAsync(db, "update-new", 1);
        Assert.Equal(2, await db.Messages.Where(m => m.Id == 3).Select(m => m.State).SingleAsync());
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Delete_returning()
    {
        await using var db = await OpenAsync("delete");
        // snippet: delete
        var deleted = db.Messages.Where(m => m.State == 0 && m.Id > 2)
            .AsReturningDelete();
        var rows = await deleted.OrderBy(m => m.Id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { 4, 5 }, rows.Select(r => r.Id));
        await CaptureAsync(db, "delete", 1);
        Assert.Equal(3, await db.Messages.CountAsync());
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Insert_select_returning()
    {
        await using var db = await OpenAsync("insert");
        // snippet: insert
        var source = db.Messages.Where(m => m.Id <= 2).AsCte();
        var offset = 100;
        var inserted = source.AsReturningInsert(db.Messages, m => new Message
        {
            Id = m.Id + offset,
            State = m.State + 1,
            Text = m.Text + " copy"
        });

        var rows = await inserted.OrderBy(m => m.Id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { (101, 1, "one copy"), (102, 1, "two copy") },
            rows.Select(r => (r.Id, r.State, r.Text)));
        await CaptureAsync(db, "insert", 1);
        Assert.Equal(7, await db.Messages.CountAsync());
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Insert_returns_database_defaults()
    {
        await using var db = await OpenAsync("insert-default");
        // snippet: insert-default
        var inserted = db.Messages.Where(m => m.Id == 1)
            .AsReturningInsert(db.Messages, m => new Message { Id = m.Id + 200 });
        var rows = await inserted.ToListAsync();
        // end-snippet
        Assert.Equal((201, 42, "default"), rows.Select(r => (r.Id, r.State, r.Text)).Single());
        await CaptureAsync(db, "insert-default", 1);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Update_joined_source()
    {
        await using var db = await OpenAsync("update-join");
        // snippet: update-join
        var joined = from m in db.Messages
                     join p in db.Messages.Where(p => p.Id <= 2)
                         on m.Id equals p.Id + 2
                     select new { Target = m, Source = p };

        var updated = joined.AsReturningUpdate(x => x.Target,
            set => set.Set(m => m.State, x => x.Target.State + x.Source.Id)
                      .Set(m => m.Text, x => x.Source.Text));

        var rows = await updated.OrderBy(x => x.Updated.Id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { (3, 1, 2, "one"), (4, 0, 2, "two") },
            rows.Select(x => (x.Updated.Id, x.Prev.State, x.Updated.State, x.Updated.Text)));
        Assert.Equal(new[] { "three", "four" }, rows.Select(x => x.Prev.Text));
        await CaptureAsync(db, "update-join", 1);
        Assert.Equal(2, await db.Messages.CountAsync(m => m.State == 2));
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Update_target_selected_from_inner_side()
    {
        await using var db = await OpenAsync("update-join-target");
        // snippet: update-join-target
        var targets = from p in db.Messages.Where(p => p.Id <= 2)
                      join m in db.Messages on p.Id + 2 equals m.Id
                      select m;
        var rows = await targets.AsReturningUpdate(set => set.Set(m => m.State, m => m.State + 5))
            .OrderBy(x => x.Updated.Id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { (3, 1, 6), (4, 0, 5) },
            rows.Select(x => (x.Updated.Id, x.Prev.State, x.Updated.State)));
        await CaptureAsync(db, "update-join-target", 1);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Delete_joined_source()
    {
        await using var db = await OpenAsync("delete-join");
        // snippet: delete-join
        var joined = from p in db.Messages.Where(p => p.Id <= 2)
                     join m in db.Messages on p.Id + 2 equals m.Id
                     select new { p, m };
        var rows = await joined.AsReturningDelete(x => x.m).OrderBy(x => x.Id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { 3, 4 }, rows.Select(x => x.Id));
        await CaptureAsync(db, "delete-join", 1);
        Assert.Equal(new[] { 1, 2, 5 }, await db.Messages.OrderBy(x => x.Id).Select(x => x.Id).ToListAsync());
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Update_left_join()
    {
        await using var db = await OpenAsync("update-left");
        // snippet: update-left
        var joined = from m in db.Messages.Where(m => m.Id >= 4)
                     join p in db.Messages.Where(p => p.Id == 1)
                         on m.Id equals p.Id + 3 into matches
                     from p in matches.DefaultIfEmpty()
                     select new { Target = m, Source = p };
        var rows = await joined.AsReturningUpdate(x => x.Target,
                set => set.Set(m => m.State, x => x.Source == null ? 99 : x.Source.Id))
            .OrderBy(x => x.Updated.Id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { (4, 0, 1), (5, 0, 99) },
            rows.Select(x => (x.Updated.Id, x.Prev.State, x.Updated.State)));
        await CaptureAsync(db, "update-left", 1);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Update_joined_cte()
    {
        await using var db = await OpenAsync("update-cte");
        // snippet: update-cte
        var candidates = db.Messages.Where(m => m.Id <= 2).AsCte();
        var joined = from m in db.Messages
                     join p in candidates on m.Id equals p.Id + 3
                     select new { Target = m, Source = p };
        var rows = await joined.AsReturningUpdate(x => x.Target,
                set => set.Set(m => m.State, x => x.Source.Id + 20))
            .OrderBy(x => x.Updated.Id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { (4, 0, 21), (5, 0, 22) },
            rows.Select(x => (x.Updated.Id, x.Prev.State, x.Updated.State)));
        await CaptureAsync(db, "update-cte", 1);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Row_lock_modes()
    {
        await using var db = await OpenAsync("row-locks");
        // snippet: row-locks
        await using var transaction = await db.Database.BeginTransactionAsync();
        var batch = db.Messages.Where(m => m.State == 0).OrderBy(m => m.Id).Take(2)
            .AsForUpdate(RowLockWait.SkipLocked).AsCte();
        var rows = await batch.OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
        var noKey = await db.Messages.Where(m => m.Id == 3)
            .AsForNoKeyUpdate(RowLockWait.NoWait).AsCte().ToListAsync();
        var shared = await db.Messages.Where(m => m.Id == 4)
            .AsForShare().AsCte().ToListAsync();
        var keyShared = await db.Messages.Where(m => m.Id == 5)
            .AsForKeyShare().AsCte().ToListAsync();
        await transaction.CommitAsync();
        // end-snippet
        Assert.Equal(new[] { 1, 2 }, rows);
        Assert.Equal(3, Assert.Single(noKey).Id);
        Assert.Equal(4, Assert.Single(shared).Id);
        Assert.Equal(5, Assert.Single(keyShared).Id);
        await CaptureAsync(db, "row-locks", 4);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Locked_batch_update_returning()
    {
        await using var db = await OpenAsync("lock-update");
        // snippet: lock-update
        var batch = db.Messages.Where(m => m.State == 0)
            .OrderBy(m => m.Id).Take(2)
            .AsForUpdate(RowLockWait.SkipLocked).AsCte();

        var changed = await batch.AsReturningUpdate(set => set.Set(m => m.State, m => m.State + 1))
            .OrderBy(m => m.Updated.Id).ToListAsync();
        // end-snippet
        Assert.Equal(new[] { (1, 0, 1), (2, 0, 1) },
            changed.Select(r => (r.Updated.Id, r.Prev.State, r.Updated.State)));
        await CaptureAsync(db, "lock-update", 1);
        Assert.Equal(3, await db.Messages.CountAsync(m => m.State == 1));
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
            .UseNpgsql(cs.ConnectionString, pg => pg.SetPostgresVersion(18, 0)).UsePostgresExtensions().Options);
        try
        {
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TEMP TABLE cte_docs_messages (
                    id integer PRIMARY KEY, state integer NOT NULL DEFAULT 42, text text NOT NULL DEFAULT 'default'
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
                if (id == "update-new")
                    Assert.All(entries, entry => Assert.Equal(1, Regex.Matches(entry.Sql, @"\bUPDATE\s", RegexOptions.IgnoreCase).Count));
                if (id.StartsWith("update", StringComparison.Ordinal) || id.StartsWith("insert", StringComparison.Ordinal) || id.StartsWith("delete", StringComparison.Ordinal))
                    Assert.All(entries, entry => Assert.Contains("RETURNING ", entry.Sql));
                if (id is "update-join" or "update-join-target" or "update-cte")
                    Assert.All(entries, entry =>
                    {
                        Assert.Contains("FROM ", entry.Sql);
                        Assert.Contains("WITH (OLD AS", entry.Sql);
                        Assert.DoesNotContain("AS __ef_source", entry.Sql);
                    });
                if (id == "delete-join")
                    Assert.All(entries, entry => Assert.Contains("USING ", entry.Sql));
                if (id == "update-left")
                    Assert.All(entries, entry => Assert.Contains("LEFT JOIN", entry.Sql));
                if (id == "row-locks")
                {
                    Assert.Contains("FOR UPDATE SKIP LOCKED", entries[0].Sql);
                    Assert.Contains("FOR NO KEY UPDATE NOWAIT", entries[1].Sql);
                    Assert.Contains("FOR SHARE", entries[2].Sql);
                    Assert.Contains("FOR KEY SHARE", entries[3].Sql);
                }
                if (id == "lock-update")
                {
                    Assert.Contains("FOR UPDATE SKIP LOCKED", entries[0].Sql);
                    Assert.Contains("RETURNING WITH (OLD AS", entries[0].Sql);
                }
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
