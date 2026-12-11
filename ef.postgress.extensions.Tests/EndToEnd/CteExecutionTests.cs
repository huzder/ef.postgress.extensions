using ef.postgress.extensions.Generation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;

namespace ef.postgress.extensions.Tests.EndToEnd;

public sealed class PostgresFactAttribute : FactAttribute
{
    internal const string ConnectionVariable = "POSTGRES_E2E_CONNECTION";

    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)))
            Skip = $"Set {ConnectionVariable} to run against a real PostgreSQL instance.";
    }
}

public partial class CteExecutionTests
{
    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Query_Syntax_Executes_Parameterized_Cte_And_Reuses_References()
    {
        await using var db = await OpenSeededContext();
        var min = 1;
        var max = 5;
        var initial = db.Messages.Where(m => m.Id > min).AsCte();
        var pending = initial.Where(m => m.Id < max && m.State == 0).AsCte();
        var query = from message in pending
                    join original in initial on message.Id equals original.Id
                    orderby message.Id
                    select new { message.Id, original.Text };

        var result = await query.ToListAsync();
        Assert.Equal(new[] { (2, "two"), (4, "four") }, result.Select(m => (m.Id, m.Text)));

        // Reuse the query and EF's cached translation with changed captured values.
        min = 3;
        max = 6;
        var updated = (await query.ToListAsync()).Select(m => (m.Id, m.Text)).ToArray();
        Assert.Equal(new[] { (4, "four"), (5, "five") }, updated);

        // Compare against normal EF execution on the same physical connection.
        var expected = await db.Messages
            .Where(m => m.Id > min && m.Id < max && m.State == 0)
            .OrderBy(m => m.Id)
            .Select(m => new { m.Id, m.Text })
            .ToListAsync();
        Assert.Equal(expected.Select(m => (m.Id, m.Text)).ToArray(), updated);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Projected_Cte_And_Standard_Terminal_Operators()
    {
        await using var db = await OpenSeededContext();
        var state = 1;
        var query = db.Messages.Where(m => m.State == state)
            .Select(m => new { m.Id, m.Text }).AsCte();

        Assert.Equal(3, (await query.SingleAsync()).Id);
        Assert.Equal(1, await query.CountAsync());
        state = 99;
        Assert.False(await query.AnyAsync());
        Assert.Empty(await query.ToListAsync());
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Different_Consumers_Reuse_Full_Cte_Projection_And_Materialize_Entities()
    {
        await using var db = await OpenSeededContext();
        var pending = db.Messages.Where(m => m.State == 0).AsCte();
        var query = from a in pending
                    join b in pending on a.Id equals b.Id
                    orderby a.Id
                    select new { a.Id, b.Text };
        var sql = query.ToQueryString();
        Assert.Equal(1, sql.Split("__ef_cte_0 AS (").Length - 1);
        Assert.DoesNotContain("__ef_cte_1 AS (", sql);
        Assert.Equal(new[] { "one", "two", "four", "five" },
            (await query.ToListAsync()).Select(x => x.Text));
        var entity = await pending.SingleAsync(m => m.Id == 1);
        Assert.Equal("one", entity.Text);
        Assert.Same(entity, db.Messages.Local.Single(m => m.Id == 1));
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Custom_Roots_Are_NonReducible_And_Keep_Captured_Set_Values()
    {
        await using var db = await OpenSeededContext();
        var id = 1;
        var increment = 2;
        var source = db.Messages.Where(m => m.Id == id).AsCte();
        var query = source.AsReturningUpdateNew(set =>
            set.Set(m => m.State, m => m.State + increment));

        foreach (var expression in new[] { source.Expression, query.Expression,
                     db.Messages.AsForUpdate().Expression, db.Messages.AsReturningDelete().Expression,
                     db.Messages.AsReturningInsert(db.Messages, m => new Message { Id = m.Id + 100 }).Expression })
        {
            var root = Assert.IsAssignableFrom<QueryRootExpression>(expression);
            Assert.False(root.CanReduce);
            Assert.Same(((IQueryable<Message>)db.Messages).Provider, root.QueryProvider);
            var detached = Assert.IsAssignableFrom<QueryRootExpression>(root.DetachQueryProvider());
            Assert.Null(detached.QueryProvider);
            Assert.Equal(root, detached);
            Assert.Equal(root.GetHashCode(), detached.GetHashCode());
        }

        // The same mutation root must extract the new predicate and SET value
        // on each execution, even though its compiled query shape is reusable.
        var first = Assert.Single(await query.ToListAsync());
        Assert.Equal((1, 2), (first.Id, first.State));
        id = 2;
        increment = 3;
        var second = Assert.Single(await query.ToListAsync());
        Assert.Equal((2, 3), (second.Id, second.State));
        Assert.Equal(new[] { 2, 3 }, await db.Messages.AsNoTracking()
            .Where(m => m.Id <= 2).OrderBy(m => m.Id).Select(m => m.State).ToArrayAsync());
    }

    [Fact]
    public void Root_Equality_Distinguishes_Semantics_Without_Reflection()
    {
        using var db = new TestContext(new DbContextOptionsBuilder<TestContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=unused;Password=unused")
            .UsePostgresExtensions().Options);

        var source = db.Messages.Where(m => m.Id > 1);
        var first = source.AsCte();
        var second = source.AsCte();
        Assert.NotEqual(first.Expression, second.Expression);
        var keys = db.GetService<ICompiledQueryCacheKeyGenerator>();
        Assert.Equal(keys.GenerateCacheKey(first.Expression, false), keys.GenerateCacheKey(second.Expression, false));
        Assert.NotEqual(keys.GenerateCacheKey(first.Concat(first).Expression, false),
            keys.GenerateCacheKey(first.Concat(second).Expression, false));
        Assert.Same(first, first.AsCte());
        Assert.NotEqual(keys.GenerateCacheKey(first.Expression, false),
            keys.GenerateCacheKey(source.AsCte(CteMaterialization.Materialized).Expression, false));
        Assert.NotEqual(source.AsCte().Expression, source.Where(m => m.Id < 4).AsCte().Expression);
        Assert.Equal(source.AsForUpdate().Expression, source.AsForUpdate().Expression);
        Assert.NotEqual(source.AsForUpdate().Expression, source.AsForShare().Expression);
        Assert.NotEqual(source.AsForUpdate().Expression, source.AsForUpdate(RowLockWait.SkipLocked).Expression);
        Assert.NotEqual(source.AsReturningDelete().Expression, source.AsReturningDelete().Expression);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task DistinctBy_preserves_the_first_row_and_source_order_through_composition()
    {
        await using var db = await OpenSeededContext();
        var ordered = db.Messages.OrderByDescending(m => m.Id);
        var winners = ordered.DistinctBy(m => m.State);
        var sql = winners.ToQueryString();
        Assert.Contains("DISTINCT ON (", sql);
        Assert.Equal(new[] { 5, 3 }, await winners.Select(m => m.Id).ToArrayAsync());
        Assert.Equal(3, await winners.Skip(1).Select(m => m.Id).FirstAsync());
        Assert.Equal(3, await winners.Where(m => m.Id < 5).Select(m => m.Id).SingleAsync());
        Assert.Equal(5, (await ordered.Take(2).DistinctBy(m => m.State).SingleAsync()).Id);
        Assert.Equal(5, (await ordered.DistinctBy(m => 0).SingleAsync()).Id);
        Assert.Equal(2, await winners.AsCte().CountAsync());
        Assert.Equal(new[] { 5, 3 }, await ordered.DistinctBy(m => m.State == 0 ? (int?)null : m.State)
            .Select(m => m.Id).ToArrayAsync());

        var minimum = 1;
        var captured = ordered.Where(m => m.Id > minimum).DistinctBy(m => m.State);
        Assert.Equal(2, await captured.CountAsync());
        minimum = 3;
        Assert.Equal(1, await captured.CountAsync());

        var projected = db.Messages.Select(m => new { m.Id, m.State, Parity = m.Id % 2 });
        var native = projected.OrderBy(x => x.Parity).ThenByDescending(x => x.State).ThenByDescending(x => x.Id)
            .DistinctOn(x => new { x.State, x.Parity });
        Assert.Equal(new[] { 4, 3, 5 }, await native.Select(x => x.Id).ToArrayAsync());
        Assert.Throws<NotSupportedException>(() => projected.OrderBy(x => x.Parity).ThenBy(x => x.Id)
            .DistinctOn(x => new { x.State, x.Parity }).ToQueryString());
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Native_and_grouped_first_select_the_same_rows_using_different_plans()
    {
        await using var db = await OpenSeededContext();
        var native = db.Messages.OrderBy(m => m.State).ThenByDescending(m => m.Id).DistinctOn(m => m.State);
        var grouped = db.Messages.GroupBy(m => m.State).Select(g => g.OrderByDescending(m => m.Id).First());
        var expected = (await grouped.ToListAsync()).OrderBy(m => m.State).Select(m => m.Id);
        Assert.Equal(expected, await native.Select(m => m.Id).ToArrayAsync());

        async Task<string> Plan(IQueryable<Message> query)
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "EXPLAIN (FORMAT JSON) " + query.ToQueryString();
            return (string)(await command.ExecuteScalarAsync())!;
        }
        Assert.Contains("\"Node Type\": \"Unique\"", await Plan(native));
        Assert.Contains("\"Node Type\": \"WindowAgg\"", await Plan(grouped));
    }

    private static async Task<TestContext> OpenSeededContext()
    {
        var connectionString = Environment.GetEnvironmentVariable(PostgresFactAttribute.ConnectionVariable)
            ?? throw new InvalidOperationException("PostgreSQL E2E connection is missing.");
        var db = new TestContext(new DbContextOptionsBuilder<TestContext>()
            .UseNpgsql(connectionString)
            .UsePostgresExtensions()
            .Options);
        try
        {
            // The temp table lives only on this connection, so parallel runs never
            // mutate permanent tables or each other's test data.
            await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TEMP TABLE cte_e2e_messages (
                    id integer PRIMARY KEY,
                    state integer NOT NULL,
                    text text NOT NULL
                );
                INSERT INTO cte_e2e_messages (id, state, text) VALUES
                    (1, 0, 'one'),
                    (2, 0, 'two'),
                    (3, 1, 'three'),
                    (4, 0, 'four'),
                    (5, 0, 'five');
                """);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private sealed class TestContext(DbContextOptions<TestContext> options) : DbContext(options)
    {
        public DbSet<Message> Messages => Set<Message>();

        protected override void OnModelCreating(ModelBuilder model)
        {
            var entity = model.Entity<Message>().ToTable("cte_e2e_messages");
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
