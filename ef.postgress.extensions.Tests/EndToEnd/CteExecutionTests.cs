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

public class CteExecutionTests
{
    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Query_Syntax_Executes_Parameterized_Cte_And_Reuses_References()
    {
        await using var db = await OpenSeededContext();
        var min = 1;
        var max = 5;
        var query =
            from initial in db.Messages.Where(m => m.Id > min).ToCte()
            from pending in initial.Where(m => m.Id < max && m.State == 0).AsCte()
            select (from message in pending
                    join original in initial on message.Id equals original.Id
                    orderby message.Id
                    select new { message.Id, original.Text });

        var result = await ReadRows(db, query.ToCteCommand(db));
        Assert.Equal(new[] { (2, "two"), (4, "four") }, result);

        // The expression is built once. New captured values must reach the server.
        min = 3;
        max = 6;
        var updated = await ReadRows(db, query.ToCteCommand(db));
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
    public async Task Continuation_Syntax_Executes_And_Returns_Empty_When_No_Rows_Match()
    {
        await using var db = await OpenSeededContext();
        var state = 1;
        var query = db.Messages.ToCte(messages =>
            messages.Where(m => m.State == state).AsCte(filtered =>
                filtered.OrderBy(m => m.Id)
                    .Select(m => new { m.Id, m.Text }).Consume()));

        Assert.Equal(new[] { (3, "three") }, await ReadRows(db, query.ToCteCommand(db)));

        state = 99;
        Assert.Empty(await ReadRows(db, query.ToCteCommand(db)));
    }

    private static async Task<(int Id, string Text)[]> ReadRows(DbContext db, CteCommand command)
    {
        Assert.StartsWith("WITH ", command.CommandText);
        var parameterObject = new RelationalCommandParameterObject(
            db.GetService<IRelationalConnection>(), command.ParameterValues,
            readerColumns: null, context: db,
            logger: db.GetService<IRelationalCommandDiagnosticsLogger>());

        // Execute the exact generated EF command with EF's own parameter bindings.
        // No reconstruction of SQL, NpgsqlParameters or interpolation.
        await using var reader = await command.Command.ExecuteReaderAsync(parameterObject, CancellationToken.None);
        var result = new List<(int, string)>();
        while (await reader.ReadAsync())
            result.Add((reader.DbDataReader.GetInt32(0), reader.DbDataReader.GetString(1)));
        return result.ToArray();
    }

    private static async Task<TestContext> OpenSeededContext()
    {
        var connectionString = Environment.GetEnvironmentVariable(PostgresFactAttribute.ConnectionVariable)
            ?? throw new InvalidOperationException("PostgreSQL E2E connection is missing.");
        var db = new TestContext(new DbContextOptionsBuilder<TestContext>()
            .UseNpgsql(connectionString)
            .ReplaceService<IQuerySqlGeneratorFactory, PostgresQuerySqlGeneratorFactory>()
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
