using ef.postgress.extensions.Generation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;

namespace ef.postgress.extensions.Tests.Generation;

public class SqlGenerationTests
{
    [Fact]
    public void Generates_One_With_Block_And_Reuses_Ef_Parameters()
    {
        using var db = CreateContext();
        var mapping = db.GetService<IRelationalTypeMappingSource>().FindMapping(typeof(int))!;
        var parameter = new SqlParameterExpression("request_id", typeof(int), mapping);
        var request = Select([], [new ProjectionExpression(parameter, "id")]);
        var reference = new CteReferenceExpression("request", "r");
        var id = new ColumnExpression("id", "r", typeof(int), mapping, false);
        var filtered = Select([reference], [new ProjectionExpression(id, "id")]);
        var finalRef = new CteReferenceExpression("filtered", "f");
        var resultId = new ColumnExpression("id", "f", typeof(int), mapping, false);
        var consumer = Select([finalRef],
            [new ProjectionExpression(resultId, "id"), new ProjectionExpression(parameter, "requested")]);

        var tree = new WithBlockExpression(
            [new("request", request), new("filtered", filtered)],
            new CteConsumerExpression(consumer));

        var command = db.GetService<IQuerySqlGeneratorFactory>().Create().GetCommand(tree);
        var sql = command.CommandText;
        Assert.StartsWith("WITH ", sql);
        Assert.Contains("request AS (", sql);
        Assert.Contains("filtered AS (", sql);
        Assert.Contains("FROM request AS r", sql);
        Assert.Contains("FROM filtered AS f", sql);
        Assert.Contains("@request_id", sql);
        Assert.Single(command.Parameters);
        Assert.Equal("request_id", command.Parameters[0].InvariantName);
        Assert.Equal(2, sql.Split("@request_id").Length - 1);
    }

    [Fact]
    public void For_Update_Modifies_Only_Its_Select_Within_With()
    {
        using var db = CreateContext();
        var mapping = db.GetService<IRelationalTypeMappingSource>().FindMapping(typeof(int))!;
        var table = db.Model.GetRelationalModel().FindTable("messages", null)!;
        var id = new ColumnExpression("id", "m", typeof(int), mapping, false);
        var source = Select([new TableExpression("m", table)], [new ProjectionExpression(id, "id")]);
        var consumerId = new ColumnExpression("id", "l", typeof(int), mapping, false);
        var consumer = Select([new CteReferenceExpression("locked", "l")],
            [new ProjectionExpression(consumerId, "id")]);
        var block = new WithBlockExpression([new("locked", new ForUpdateExpression(source))],
            new CteConsumerExpression(consumer));

        var sql = db.GetService<IQuerySqlGeneratorFactory>().Create().GetCommand(block).CommandText;
        Assert.Contains("FROM messages AS m", sql);
        Assert.Contains("FOR UPDATE", sql);
        Assert.True(sql.IndexOf("FOR UPDATE", StringComparison.Ordinal)
            < sql.IndexOf("FROM locked", StringComparison.Ordinal));
        Assert.EndsWith("AS l", sql.TrimEnd());
    }

    [Fact]
    public void Update_Returning_Reuses_Npgsql_Update_Generation()
    {
        using var db = CreateContext();
        var mapping = db.GetService<IRelationalTypeMappingSource>().FindMapping(typeof(int))!;
        var table = new TableExpression("m", db.Model.GetRelationalModel().FindTable("messages", null)!);
        var id = new ColumnExpression("id", "m", typeof(int), mapping, false);
        var value = new SqlParameterExpression("new_id", typeof(int), mapping);
        var update = new UpdateExpression(table, Select([table], []), [new ColumnValueSetter(id, value)]);
        var returning = new UpdateReturningExpression(update, [new ProjectionExpression(id, "id")]);

        var command = db.GetService<IQuerySqlGeneratorFactory>().Create().GetCommand(returning);
        Assert.StartsWith("UPDATE messages AS m", command.CommandText);
        Assert.Contains("SET id = @new_id", command.CommandText);
        Assert.Contains("RETURNING m.id", command.CommandText);
        Assert.Single(command.Parameters);
    }

    [Fact]
    public void Standard_Linq_Still_Uses_Npgsql_Generator()
    {
        using var db = CreateContext();
        var sql = db.Messages.Where(m => m.Id > 0).ToQueryString();
        Assert.Contains("SELECT", sql);
        Assert.Contains("WHERE", sql);
        Assert.DoesNotContain("WITH ", sql);
    }

    [Fact]
    public void With_Block_Rejects_Nested_Root_And_Duplicate_Names()
    {
        var source = Select([], []);
        var consumer = new CteConsumerExpression(source);
        var block = new WithBlockExpression([new("cte", source)], consumer);
        Assert.Throws<ArgumentException>(() => new CteDefinitionExpression("nested", block));
        Assert.Throws<ArgumentException>(() => new WithBlockExpression(
            [new("cte", source), new("cte", source)], consumer));
    }


    [Fact]
    public void Linq_Cte_Uses_One_With_And_Ordinary_Ef_Parameters()
    {
        using var db = CreateContext();
        var min = 3;
        var max = 20;
        var initial = db.Messages.Where(m => m.Id > min).AsCte();
        var pending = initial.Where(m => m.Id < max).AsCte();
        var query = from m in pending
                    join original in initial on m.Id equals original.Id
                    select m.Id;

        using var command = query.CreateDbCommand();
        var sql = command.CommandText;
        Assert.StartsWith("WITH ", sql);
        Assert.Equal(1, sql.Split("WITH ").Length - 1);
        Assert.Equal(1, sql.Split("__ef_cte_0 AS (").Length - 1);
        Assert.Equal(1, sql.Split("__ef_cte_1 AS (").Length - 1);
        Assert.Contains("FROM __ef_cte_0 AS", sql);
        Assert.Contains("FROM __ef_cte_1 AS", sql);
        Assert.Contains("JOIN __ef_cte_0 AS", sql);
        Assert.Equal(2, command.Parameters.Count);
        Assert.Contains(3, command.Parameters.Cast<System.Data.Common.DbParameter>().Select(p => p.Value));
        Assert.Contains(20, command.Parameters.Cast<System.Data.Common.DbParameter>().Select(p => p.Value));
    }

    [Fact]
    public void Direct_Repeated_Marker_Is_Idempotent()
    {
        using var db = CreateContext();
        var query = db.Messages.AsCte();
        Assert.Same(query, query.AsCte());
        Assert.Equal(1, query.ToQueryString().Split(" AS (").Length - 1);
    }

    [Fact]
    public void Projected_Cte_Is_A_Normal_Query()
    {
        using var db = CreateContext();
        var ids = db.Messages.Select(m => m.Id).AsCte();
        var sql = ids.Where(id => id > 0).ToQueryString();
        Assert.Contains("WITH ", sql);
        Assert.Contains("FROM __ef_cte_0 AS", sql);
    }

    [Fact]
    public void Row_Lock_Uses_Ordinary_Ef_Query_And_Stays_Inside_Its_Source()
    {
        using var db = CreateContext();
        var min = 1;
        var query = db.Messages.Where(m => m.Id > min).OrderBy(m => m.Id).Take(2)
            .AsForUpdate(RowLockWait.SkipLocked);
        Assert.Same(((IQueryable<Message>)db.Messages).Provider, query.Provider);
        var sql = query.ToQueryString();
        Assert.DoesNotContain("WITH ", sql);
        Assert.Contains("FOR UPDATE SKIP LOCKED", sql);
        Assert.True(sql.IndexOf("ORDER BY", StringComparison.Ordinal) < sql.IndexOf("FOR UPDATE", StringComparison.Ordinal));
        Assert.True(sql.IndexOf("LIMIT", StringComparison.Ordinal) < sql.IndexOf("FOR UPDATE", StringComparison.Ordinal));

        var cte = query.AsCte().Select(m => m.Id).ToQueryString();
        Assert.Contains("WITH ", cte);
        Assert.Equal(1, cte.Split("FOR UPDATE").Length - 1);
        Assert.True(cte.IndexOf("FOR UPDATE", StringComparison.Ordinal)
            < cte.LastIndexOf("FROM __ef_cte_0", StringComparison.Ordinal));
    }

    [Fact]
    public void Row_Lock_Modes_And_Identity_Projection()
    {
        using var db = CreateContext();
        Assert.Contains("FOR NO KEY UPDATE NOWAIT", db.Messages.AsForNoKeyUpdate(RowLockWait.NoWait).ToQueryString());
        Assert.Contains("FOR SHARE SKIP LOCKED", db.Messages.AsForShare(RowLockWait.SkipLocked).ToQueryString());
        Assert.Contains("FOR KEY SHARE", db.Messages.AsForKeyShare().ToQueryString());
        Assert.Contains("FOR UPDATE", db.Messages.Select(m => m.ForUpdate()).ToQueryString());
        Assert.Contains("FOR SHARE", db.Messages.Select(m => m.ForShare()).ToQueryString());
        Assert.Throws<ArgumentOutOfRangeException>(() => db.Messages.AsForUpdate((RowLockWait)123));
        Assert.Throws<NotSupportedException>(() => db.Messages.AsCte().AsForUpdate().ToQueryString());
        Assert.Throws<NotSupportedException>(() => db.Messages.Distinct().AsForUpdate().ToQueryString());
    }

    [Fact]
    public void Row_lock_OF_binds_each_side_of_a_self_join()
    {
        using var db = CreateContext();
        var joined = from a in db.Messages
                     join b in db.Messages on a.Id + 1 equals b.Id
                     select new { a, b };
        Assert.Contains("FOR UPDATE OF m NOWAIT", joined.AsForUpdateOf(x => x.a, RowLockWait.NoWait).ToQueryString());
        Assert.Contains("FOR SHARE OF m0 SKIP LOCKED", joined.AsForShareOf(x => x.b, RowLockWait.SkipLocked).ToQueryString());
        Assert.Contains("FOR NO KEY UPDATE OF m, m0", joined.AsForNoKeyUpdateOf(x => new { x.b, x.a }).ToQueryString());
        Assert.Contains("FOR KEY SHARE OF m0", joined.AsForKeyShareOf(x => x.b).AsCte().ToQueryString());
        Assert.Throws<NotSupportedException>(() => joined.AsForUpdateOf(x => x.a.Id).ToQueryString());
        Assert.Throws<NotSupportedException>(() => db.Messages.AsCte().AsForUpdateOf(x => x).ToQueryString());
    }

    [Fact]
    public void Outer_join_only_allows_locks_on_the_preserved_side()
    {
        using var db = CreateContext();
        var joined = from a in db.Messages
                     join b in db.Messages on a.Id + 1 equals b.Id into matches
                     from b in matches.DefaultIfEmpty()
                     select new { a, b };
        Assert.Contains("FOR UPDATE OF m", joined.AsForUpdateOf(x => x.a).ToQueryString());
        Assert.Throws<NotSupportedException>(() => joined.AsForUpdateOf(x => x.b).ToQueryString());
        Assert.Throws<NotSupportedException>(() => joined.AsForShareOf(x => new { x.a, x.b }).ToQueryString());
        Assert.Throws<NotSupportedException>(() => joined.AsForUpdate().ToQueryString());
#if !EFCORE9
        var right = db.Messages.RightJoin(db.Messages, a => a.Id + 1, b => b.Id, (a, b) => new { a, b });
        Assert.Contains("FOR KEY SHARE OF m0", right.AsForKeyShareOf(x => x.b).ToQueryString());
        Assert.Throws<NotSupportedException>(() => right.AsForKeyShareOf(x => x.a).ToQueryString());
#endif
    }

    private static SelectExpression Select(
        IReadOnlyList<TableExpressionBase> tables, IReadOnlyList<ProjectionExpression> projections)
        => new(alias: null, tables: tables, predicate: null, groupBy: [], having: null,
            projections: projections, distinct: false, orderings: [], offset: null, limit: null
#if !EFCORE9
            , sqlAliasManager: new SqlAliasManager()
#endif
        );

    private static TestContext CreateContext() => new(new DbContextOptionsBuilder<TestContext>()
        .UseNpgsql("Host=localhost;Database=draft;Username=draft;Password=draft")
        .UsePostgresExtensions()
        .Options);

    private sealed class TestContext(DbContextOptions<TestContext> options) : DbContext(options)
    {
        public DbSet<Message> Messages => Set<Message>();
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<Message>().ToTable("messages").Property(m => m.Id).HasColumnName("id");
        }
    }

    private sealed class Message
    {
        public int Id { get; set; }
    }
}
