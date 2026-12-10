using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ef.postgress.extensions.Tests.EndToEnd;

public sealed class RowLockExecutionTests
{
    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Independent_transactions_skip_locked_fail_nowait_and_release_on_commit()
    {
        var cs = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable(PostgresFactAttribute.ConnectionVariable)!)
            { Pooling = false, CommandTimeout = 5 }.ConnectionString;
        await using var owner = Open(cs);
        await using var other = Open(cs);
        await owner.Database.OpenConnectionAsync();
        await other.Database.OpenConnectionAsync();
        await owner.Database.ExecuteSqlRawAsync("""
            CREATE TABLE row_lock_e2e_messages (id integer PRIMARY KEY);
            INSERT INTO row_lock_e2e_messages VALUES (1), (2), (3);
            """);
        try
        {
            await using (var first = await owner.Database.BeginTransactionAsync())
            {
                Assert.Equal(1, (await owner.Messages.Where(m => m.Id == 1)
                    .AsForUpdate().SingleAsync()).Id);
                await using (var second = await other.Database.BeginTransactionAsync())
                {
                    var rows = await other.Messages.OrderBy(m => m.Id).Take(2)
                        .AsForUpdate(RowLockWait.SkipLocked).AsCte()
                        .OrderBy(m => m.Id).Select(m => m.Id).ToListAsync();
                    Assert.Equal(new[] { 2, 3 }, rows);
                    await second.RollbackAsync();
                }
                await using (var second = await other.Database.BeginTransactionAsync())
                {
                    var error = await Record.ExceptionAsync(async () =>
                    {
                        await other.Messages.Where(m => m.Id == 1)
                            .AsForShare(RowLockWait.NoWait).ToListAsync();
                    });
                    // Npgsql EF9/10 wraps transient SQLSTATE 55P03 in InvalidOperationException;
                    // EF11 can expose PostgresException directly.
                    var postgres = Assert.IsType<PostgresException>(error?.GetBaseException());
                    Assert.Equal(PostgresErrorCodes.LockNotAvailable, postgres.SqlState);
                    await second.RollbackAsync();
                }
                await first.CommitAsync();
            }
            await using (var second = await other.Database.BeginTransactionAsync())
            {
                Assert.Equal(1, (await other.Messages.Where(m => m.Id == 1)
                    .AsForUpdate(RowLockWait.NoWait).SingleAsync()).Id);
                await second.CommitAsync();
            }
            // KEY SHARE is compatible with NO KEY UPDATE; SHARE is not.
            await using (var first = await owner.Database.BeginTransactionAsync())
            {
                await owner.Messages.Where(m => m.Id == 1).AsForNoKeyUpdate().ToListAsync();
                await using (var second = await other.Database.BeginTransactionAsync())
                {
                    Assert.Single(await other.Messages.Where(m => m.Id == 1)
                        .AsForKeyShare(RowLockWait.NoWait).ToListAsync());
                    await second.RollbackAsync();
                }
                await using (var second = await other.Database.BeginTransactionAsync())
                {
                    Assert.Empty(await other.Messages.Where(m => m.Id == 1)
                        .AsForShare(RowLockWait.SkipLocked).ToListAsync());
                    await second.RollbackAsync();
                }
                await first.RollbackAsync();
            }
        }
        finally
        {
            await owner.Database.ExecuteSqlRawAsync("DROP TABLE row_lock_e2e_messages");
        }
    }

    private static LockContext Open(string cs) => new(new DbContextOptionsBuilder<LockContext>()
        .UseNpgsql(cs, pg => pg.SetPostgresVersion(18, 0)).UsePostgresExtensions().Options);

    private sealed class LockContext(DbContextOptions<LockContext> options) : DbContext(options)
    {
        public DbSet<Message> Messages => Set<Message>();
        protected override void OnModelCreating(ModelBuilder model)
            => model.Entity<Message>().ToTable("row_lock_e2e_messages").Property(m => m.Id).HasColumnName("id");
    }

    private sealed class Message
    {
        public int Id { get; set; }
    }
}
