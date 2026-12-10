using System.Linq.Expressions;
using ef.postgress.extensions;

namespace ef.postgress.extensions.Tests.TableExpressionsTests;

public class CompositionTests
{
    private readonly IQueryable<(int id, bool state)> Query1 =
        Array.Empty<(int id, bool state)>().AsQueryable();
    private readonly IQueryable<(int id, string name)> Query2 =
        Array.Empty<(int id, string name)>().AsQueryable();

    [Fact]
    public void First_Call_Opens_Root()
    {
        var cte1 = Query1.ToCte(rootCte =>
            Query2.ToCte(subCte =>
                rootCte.Select()));

        Assert.IsType<RootTableExpressionQueryable<(int, bool), (int, bool)>>(cte1);
        Assert.Same(Query1, cte1.Source);
        var root = Assert.IsAssignableFrom<MethodCallExpression>(cte1.Expression);
        Assert.Equal(nameof(Extensions.ToCte), root.Method.Name);
        Assert.Same(Query1.Expression, root.Arguments[0]);
        var continuation = Unquote(root.Arguments[1]);
        Assert.Same(cte1.Setup, continuation);
        var nested = Assert.IsAssignableFrom<MethodCallExpression>(continuation.Body);
        Assert.Equal(nameof(Extensions.ToCte), nested.Method.Name);
        var consume = Assert.IsAssignableFrom<MethodCallExpression>(Unquote(nested.Arguments[1]).Body);
        Assert.Same(continuation.Parameters[0], consume.Object);
    }

    [Fact]
    public void Ctes_And_Linq_Compose_Without_Executing_Continuations()
    {
        var rows = Array.Empty<Row>().AsQueryable();
        var query = rows.ToCte(root =>
            root.Where(row => row.State).AsCte(filtered =>
                from row in filtered
                join other in root on row.Id equals other.Id
                select row.Id));

        var root = Assert.IsAssignableFrom<MethodCallExpression>(query.Expression);
        var nested = Assert.IsAssignableFrom<MethodCallExpression>(Unquote(root.Arguments[1]).Body);
        Assert.Equal(nameof(Extensions.AsCte), nested.Method.Name);
        var where = Assert.IsAssignableFrom<MethodCallExpression>(nested.Arguments[0]);
        Assert.Equal(nameof(Queryable.Where), where.Method.Name);
        Assert.Equal(nameof(Queryable.Join),
            Assert.IsAssignableFrom<MethodCallExpression>(Unquote(nested.Arguments[1]).Body).Method.Name);

        var final = query.Where(id => id > 0).OrderBy(id => id);
        Assert.Same(query.Provider, final.Provider);
        Assert.Throws<NotSupportedException>(() => final.ToList());
        Assert.Throws<NotSupportedException>(() => final.Count());
    }

    [Fact]
    public void Row_Lock_Is_Preserved_In_Projection_And_As_Query_Marker()
    {
        var rows = Array.Empty<Row>().AsQueryable();
        var query = rows.ToCte(cte => from row in cte select row.ForUpdate())
            .AsForUpdate();
        var locked = Assert.IsAssignableFrom<MethodCallExpression>(query.Expression);
        Assert.Equal(nameof(Extensions.AsForUpdate), locked.Method.Name);
        var root = Assert.IsAssignableFrom<MethodCallExpression>(locked.Arguments[0]);
        var projection = Assert.IsAssignableFrom<MethodCallExpression>(Unquote(root.Arguments[1]).Body);
        var marker = Assert.IsAssignableFrom<MethodCallExpression>(Unquote(projection.Arguments[projection.Object is null ? 1 : 0]).Body);
        Assert.Equal(nameof(Extensions.ForUpdate), marker.Method.Name);
    }

    [Fact]
    public void Update_Returning_Is_Composable_And_Setters_Are_Quoted()
    {
        var rows = Array.Empty<Row>().AsQueryable();
        var update = rows.AsReturningUpdate(set => set
            .Set(row => row.State, row => !row.State)
            .Set(row => row.Id, row => row.Id + 1));

        var query = update.Select(result => new { result.Updated.Id, WasActive = result.Prev.State });
        var call = Assert.IsAssignableFrom<MethodCallExpression>(update.Expression);
        Assert.Equal(nameof(Extensions.AsReturningUpdate), call.Method.Name);
        var lastSetter = Assert.IsAssignableFrom<MethodCallExpression>(Unquote(call.Arguments[1]).Body);
        Assert.Equal(nameof(UpdateSetters<Row>.Set), lastSetter.Method.Name);
        Assert.IsAssignableFrom<MethodCallExpression>(lastSetter.Object);
        Assert.Same(update.Expression,
            Assert.IsAssignableFrom<MethodCallExpression>(query.Expression).Arguments[0]);
    }

    [Fact]
    public void Insert_Returning_Preserves_Source_Target_And_Projection()
    {
        var ids = new[] { 1 }.AsQueryable();
        var rows = Array.Empty<Row>().AsQueryable();
        var insert = ids.AsReturningInsert(rows, id => new Row { Id = id, State = true });
        var call = Assert.IsAssignableFrom<MethodCallExpression>(insert.Expression);
        Assert.Equal(nameof(Extensions.AsReturningInsert), call.Method.Name);
        Assert.Same(ids.Expression, call.Arguments[0]);
        Assert.Same(rows.Expression, call.Arguments[1]);
        Assert.IsAssignableFrom<MemberInitExpression>(Unquote(call.Arguments[2]).Body);
    }

    [Fact]
    public void Non_Generic_Provider_Creates_A_Typed_Facade()
    {
        var query = Query1.ToCte(root => root.Select());
        var rebuilt = query.Provider.CreateQuery(query.Expression);
        Assert.IsAssignableFrom<IQueryable<(int, bool)>>(rebuilt);
        Assert.Same(query.Expression, rebuilt.Expression);
    }

    private static LambdaExpression Unquote(Expression expression)
    {
        // An instance facade Select call already has a quoted selector, just
        // like Queryable.Select. Its selector is argument zero.
        return Assert.IsAssignableFrom<LambdaExpression>(
            Assert.IsAssignableFrom<UnaryExpression>(expression).Operand);
    }

    private sealed class Row
    {
        public int Id { get; set; }
        public bool State { get; set; }
    }
}
