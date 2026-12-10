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
    public void Linq_Cte_Syntax_Produces_A_Single_Parameterized_Command()
    {
        using var db = CreateContext();
        var min = 3;
        var max = 20;
        var query =
            from initial in db.Messages.Where(m => m.Id > min).ToCte()
            from pending in initial.Where(m => m.Id < max).AsCte()
            select (from m in pending
                    join original in initial on m.Id equals original.Id
                    select m.Id);

        var result = query.ToCteCommand(db);
        var sql = result.CommandText;
        Assert.StartsWith("WITH ", sql);
        Assert.Contains("__ef_cte_0 AS (", sql);
        Assert.Contains("__ef_cte_1 AS (", sql);
        Assert.Contains("FROM __ef_cte_0 AS", sql);
        Assert.Contains("FROM __ef_cte_1 AS", sql);
        Assert.Contains("JOIN __ef_cte_0 AS", sql);
        Assert.Contains("WHERE", sql);
        Assert.Equal(2, result.Command.Parameters.Count);
        Assert.Contains(3, result.ParameterValues.Values);
        Assert.Contains(20, result.ParameterValues.Values);
        Assert.All(result.Command.Parameters,
            p => Assert.True(result.ParameterValues.ContainsKey(p.InvariantName)));
    }

    [Fact]
    public void Continuation_Syntax_Uses_The_Same_Translator()
    {
        using var db = CreateContext();
        var query = db.Messages.ToCte(messages =>
            messages.Where(m => m.Id > 0).AsCte(filtered =>
                filtered.Select(m => m.Id).Consume()));
        var sql = query.ToCteCommand(db).CommandText;
        Assert.StartsWith("WITH ", sql);
        Assert.Contains("FROM __ef_cte_0 AS", sql);
        Assert.Contains("FROM __ef_cte_1 AS", sql);
    }

    [Fact]
    public void Projected_Cte_Definitions_Are_Explicitly_Unsupported()
    {
        using var db = CreateContext();
        var query = db.Messages.Select(m => m.Id).ToCte(ids => ids.Consume());
        Assert.Throws<NotSupportedException>(() => query.ToCteCommand(db));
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
        .ReplaceService<IQuerySqlGeneratorFactory, PostgresQuerySqlGeneratorFactory>()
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
