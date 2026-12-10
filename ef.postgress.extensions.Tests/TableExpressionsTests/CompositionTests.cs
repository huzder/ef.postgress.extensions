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
    public void Returning_Requires_Ef_Provider()
    {
        Assert.Throws<NotSupportedException>(() => rows.AsReturningUpdate(set => set.Set(r => r.State, r => !r.State)));
        Assert.Throws<NotSupportedException>(() => rows.AsReturningUpdateNew(set => set.Set(r => r.State, r => !r.State)));
        Assert.Throws<NotSupportedException>(() => rows.AsReturningDelete());
        Assert.Throws<NotSupportedException>(() => ids.AsReturningInsert(rows, id => new Row { Id = id, State = true }));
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
