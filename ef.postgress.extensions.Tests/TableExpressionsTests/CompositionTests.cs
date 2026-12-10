using System.Linq.Expressions;
using ef.postgress.extensions;

namespace ef.postgress.extensions.Tests.TableExpressionsTests;

public class CompositionTests
{
    private readonly IQueryable<Row> rows = Array.Empty<Row>().AsQueryable();
    private readonly IQueryable<int> ids = Array.Empty<int>().AsQueryable();

    [Fact]
    public void Non_Ef_Provider_Is_Explicitly_Rejected()
        => Assert.Throws<NotSupportedException>(() => rows.AsCte());

    [Fact]
    public void Row_Lock_Is_A_Source_Modification_Not_A_Consumer()
    {
        var locked = rows.AsForUpdate();
        Assert.IsType<SourceModifiedQueryable<Row>>(locked);
        Call(locked.Expression, nameof(Extensions.AsForUpdate));

        var query = locked.Select(row => row.ForUpdate());
        var projection = Call(query.Expression, nameof(Queryable.Select));
        Call(Unquote(projection.Arguments[1]).Body, nameof(Extensions.ForUpdate));

        var composed = locked.Where(row => row.State).OrderBy(row => row.Id);
        Assert.IsType<QueryableBuilder<Row>>(composed);
        Assert.Same(locked.Provider, composed.Provider);
        Assert.Throws<NotSupportedException>(() => composed.ToList());
        Assert.Throws<NotSupportedException>(() => composed.Count());
    }

    [Fact]
    public void Update_Returning_Opens_Source_Scope()
    {
        var update = rows.AsReturningUpdate(set => set
            .Set(row => row.State, row => !row.State)
            .Set(row => row.Id, row => row.Id + 1));

        Assert.IsType<SourceModifiedQueryable<ReturningUpdate<Row>>>(update);
        var call = Call(update.Expression, nameof(Extensions.AsReturningUpdate));
        var setter = Call(Unquote(call.Arguments[1]).Body, nameof(UpdateSetters<Row>.Set));
        Call(setter.Object!, nameof(UpdateSetters<Row>.Set));

        var projected = update.Select(result => result.Updated.Id);
        Assert.IsType<QueryableBuilder<int>>(projected);
        Assert.Same(update.Expression, Call(projected.Expression, nameof(Queryable.Select)).Arguments[0]);


    }

    [Fact]
    public void Insert_Returning_Preserves_Source_Target_And_Projection()
    {
        var insert = ids.AsReturningInsert(rows, id => new Row { Id = id, State = true });
        Assert.IsType<SourceModifiedQueryable<Row>>(insert);
        var call = Call(insert.Expression, nameof(Extensions.AsReturningInsert));
        Assert.Same(ids.Expression, call.Arguments[0]);
        Assert.Same(rows.Expression, call.Arguments[1]);
        Assert.IsAssignableFrom<MemberInitExpression>(Unquote(call.Arguments[2]).Body);
    }

    [Fact]
    public void Provider_Creates_Ordinary_Query_Not_A_Block_Consumer()
    {
        var source = rows.AsForUpdate();
        var rebuilt = source.Provider.CreateQuery(source.Expression);
        Assert.IsType<QueryableBuilder<Row>>(rebuilt);
        Assert.Same(source.Expression, rebuilt.Expression);
    }

    private static MethodCallExpression Call(Expression expression, string name)
    {
        var call = Assert.IsAssignableFrom<MethodCallExpression>(expression);
        Assert.Equal(name, call.Method.Name);
        return call;
    }

    private static LambdaExpression Unquote(Expression expression)
        => Assert.IsAssignableFrom<LambdaExpression>(
            Assert.IsAssignableFrom<UnaryExpression>(expression).Operand);

    private sealed class Row
    {
        public int Id { get; set; }
        public bool State { get; set; }
    }
}
