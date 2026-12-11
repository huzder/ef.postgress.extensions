using Microsoft.EntityFrameworkCore;

namespace ef.postgress.extensions.Tests.EndToEnd;

public partial class CteExecutionTests
{
    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Materialization_hints_preserve_rows_and_change_the_PostgreSQL_plan()
    {
        await using var db = await OpenSeededContext();
        foreach (var mode in Enum.GetValues<CteMaterialization>())
        {
            var pending = db.Messages.Where(m => m.State == 0).AsCte(mode);
            Assert.Same(pending, pending.AsCte());
            Assert.Same(pending, pending.AsCte(mode));
            var query = pending.Join(pending, m => m.Id, m => m.Id, (a, b) => b.Text).OrderBy(x => x);
            var sql = query.ToQueryString();
            var hint = mode switch
            {
                CteMaterialization.Materialized => "MATERIALIZED ",
                CteMaterialization.NotMaterialized => "NOT MATERIALIZED ",
                _ => ""
            };
            Assert.Contains("__ef_cte_0 AS " + hint + "(", sql);
            Assert.DoesNotContain("__ef_cte_1 AS ", sql);
            Assert.Equal(new[] { "five", "four", "one", "two" }, await query.ToArrayAsync());
            await using var explain = db.Database.GetDbConnection().CreateCommand();
            explain.CommandText = "EXPLAIN (FORMAT JSON) " + sql;
            var plan = (string)(await explain.ExecuteScalarAsync())!;
            Assert.Equal(mode != CteMaterialization.NotMaterialized, plan.Contains("\"Node Type\": \"CTE Scan\""));

            var embedded = db.Messages.Where(m => db.Messages.Where(n => n.State == 1)
                .Select(n => n.Id).AsCte(mode).Contains(m.Id));
            Assert.Contains(" AS " + hint + "(", embedded.ToQueryString());
            Assert.Equal(3, (await embedded.SingleAsync()).Id);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => db.Messages.AsCte((CteMaterialization)10));
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Volatile_CTEs_share_one_evaluation_only_for_the_same_explicit_definition()
    {
        await using var db = await OpenSeededContext();
        await db.Database.ExecuteSqlRawAsync("CREATE TEMP SEQUENCE cte_ticks");
        var ticks = db.Database.SqlQueryRaw<int>("SELECT nextval('pg_temp.cte_ticks')::integer AS \"Value\"");
        var first = ticks.AsCte(CteMaterialization.NotMaterialized);
        var second = ticks.AsCte(CteMaterialization.NotMaterialized);
        var shared = first.Join(first, a => 1, b => 1, (a, b) => new { a, b }).WithCteReuse();
        var separate = first.Join(second, a => 1, b => 1, (a, b) => new { a, b }).WithCteReuse();
        var sharedRow = await shared.SingleAsync();
        Assert.Equal(sharedRow.a, sharedRow.b);
        var independent = await separate.SingleAsync();
        Assert.NotEqual(independent.a, independent.b);
        Assert.Equal(2, separate.ToQueryString().Split(" AS NOT MATERIALIZED (").Length - 1);
        var unmarked = ticks.Join(ticks, a => 1, b => 1, (a, b) => new { a, b }).WithCteReuse();
        Assert.DoesNotContain("WITH ", unmarked.ToQueryString());
        var ordinary = await unmarked.SingleAsync();
        Assert.NotEqual(ordinary.a, ordinary.b);
    }

    [PostgresFact]
    [Trait("Category", "PostgreSQL")]
    public async Task Opt_in_reuse_factors_repeated_closed_filters_and_leaves_correlated_queries_local()
    {
        await using var db = await OpenSeededContext();
        var min = 1;
        var ids = db.Messages.Where(m => m.Id > min).Select(m => m.Id);
        var repeated = db.Messages.Where(m => ids.Contains(m.Id) && ids.Contains(m.Id + 1))
            .OrderBy(m => m.Id).Select(m => m.Id);
        var factored = repeated.WithCteReuse();
        Assert.DoesNotContain("WITH ", repeated.ToQueryString());
        Assert.Equal(1, factored.ToQueryString().Split(" AS (").Length - 1);
        Assert.Equal(new[] { 2, 3, 4 }, await factored.ToArrayAsync());
        min = 3;
        Assert.Equal(new[] { 4 }, await factored.ToArrayAsync());

        var volatileIds = db.Messages.Where(m => EF.Functions.Random() > 0.5).Select(m => m.Id);
        var volatileQuery = volatileIds.Concat(volatileIds).WithCteReuse();
        Assert.DoesNotContain("WITH ", volatileQuery.ToQueryString());
        var correlated = db.Messages.Where(m =>
            db.Messages.Where(n => n.State == m.Id).Any() || db.Messages.Where(n => n.State == m.Id).Any()).WithCteReuse();
        Assert.DoesNotContain("WITH ", correlated.ToQueryString());
        Assert.Equal(new[] { 1 }, await correlated.Select(m => m.Id).ToArrayAsync());
    }
}
