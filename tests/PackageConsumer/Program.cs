using ef.postgress.extensions;
using ef.postgress.extensions.Generation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

var connection = Environment.GetEnvironmentVariable("POSTGRES_E2E_CONNECTION")
    ?? throw new InvalidOperationException("E2E connection missing.");
var enabled = Environment.GetEnvironmentVariable("EXPECTED_AUTOREGISTRATION") != "false";

void Verify(AppDbContext db)
{
    var actual = db.GetService<IQuerySqlGeneratorFactory>() is PostgresQuerySqlGeneratorFactory;
    if (actual != enabled)
        throw new InvalidOperationException($"Expected automatic registration = {enabled}, got {actual}.");
}

var services = new ServiceCollection();
var called = false;
services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connection, pg =>
{
    called = true;
    pg.CommandTimeout(15);
}));
using var provider = services.BuildServiceProvider();
using var scope = provider.CreateScope();
await using var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
Verify(db);
if (!called || db.Database.GetCommandTimeout() != 15)
    throw new InvalidOperationException("Original provider callback was not preserved.");

using (var typed = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options))
    Verify(typed);

using (var staticallyCalled = new AppDbContext(
    NpgsqlDbContextOptionsBuilderExtensions.UseNpgsql(new DbContextOptionsBuilder<AppDbContext>(), connection).Options))
    Verify(staticallyCalled);

using (var externalConnection = new NpgsqlConnection(connection))
using (var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
    .UseNpgsql(externalConnection, contextOwnsConnection: false).Options))
    Verify(context);

using (var dataSource = NpgsqlDataSource.Create(connection))
using (var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(dataSource).Options))
    Verify(context);

using (var generic = new AppDbContext(Configure<AppDbContext>(connection)))
    Verify(generic);

using (var empty = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
    .UseNpgsql().Options))
    Verify(empty);

using (var selfConfigured = new SelfConfiguredContext(connection))
{
    var actual = selfConfigured.GetService<IQuerySqlGeneratorFactory>() is PostgresQuerySqlGeneratorFactory;
    if (actual != enabled) throw new InvalidOperationException("OnConfiguring interception failed.");
}

if (!enabled)
{
    // Manual activation remains available if compiler interception is disabled.
    using var manual = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
        .UseNpgsql(connection).UsePostgresExtensions().Options);
    if (manual.GetService<IQuerySqlGeneratorFactory>() is not PostgresQuerySqlGeneratorFactory)
        throw new InvalidOperationException("Manual registration failed.");
    Console.WriteLine("Opt-out and explicit registration passed.");
    return;
}

await db.Database.OpenConnectionAsync();
await db.Database.ExecuteSqlRawAsync("CREATE TEMP TABLE package_messages (id integer PRIMARY KEY); INSERT INTO package_messages VALUES (1), (2), (3);");
var min = 1;
var query = db.Messages.Where(m => m.Id > min).ToCte(cte => cte.Select(m => m.Id).Consume());
var command = query.ToCteCommand(db);
await using var reader = await command.Command.ExecuteReaderAsync(
    new RelationalCommandParameterObject(db.GetService<IRelationalConnection>(),
        command.ParameterValues, null, db, null), CancellationToken.None);
var rows = new List<int>();
while (await reader.ReadAsync())
    rows.Add(reader.DbDataReader.GetInt32(0));
if (!rows.OrderBy(x => x).SequenceEqual(new[] { 2, 3 }))
    throw new InvalidOperationException("Unexpected CTE query result.");
Console.WriteLine("Package auto-registration and PostgreSQL execution passed.");

static DbContextOptions<T> Configure<T>(string cs) where T : DbContext
    => new DbContextOptionsBuilder<T>().UseNpgsql(cs).Options;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Message> Messages => Set<Message>();
    protected override void OnModelCreating(ModelBuilder model) =>
        model.Entity<Message>().ToTable("package_messages").Property(m => m.Id).HasColumnName("id");
}
public sealed class SelfConfiguredContext(string cs) : DbContext
{
    protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseNpgsql(cs);
}
public sealed class Message { public int Id { get; set; } }
