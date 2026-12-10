using System.Linq.Expressions;
using ef.postgress.extensions;

namespace ef.postgress.extensions.Tests.TableExpressionsTests;

public class CompositionTests
{
    private readonly IQueryable<Row> rows = Array.Empty<Row>().AsQueryable();
    private readonly IQueryable<int> ids = Array.Empty<int>().AsQueryable();

    [Fact]
    public void Root_Opens_One_Block_With_Ordered_Definitions_And_Consumer()
    {
        var query = rows.ToCte(root =>
            ids.AsCte(sub =>
                root.Where(row => row.State).AsCte(filtered =>
                    (from row in filtered
                     join id in sub on row.Id equals id
                     select row.Id).Consume())));

        Assert.IsType<RootTableExpressionQueryable<Row, int>>(query);
        Assert.Same(rows, query.Source);
        var rootCall = query.Expression;
        Assert.Equal(nameof(Extensions.ToCte), rootCall.Method.Name);
        Assert.Same(rows.Expression, rootCall.Arguments[0]);
        var first = Unquote(rootCall.Arguments[1]);
        Assert.Same(query.Setup, first);
        var sub = Call(first.Body, nameof(Extensions.AsCte));
        var second = Unquote(sub.Arguments[1]);
        var filtered = Call(second.Body, nameof(Extensions.AsCte));
        var where = Call(filtered.Arguments[0], nameof(Queryable.Where));
        Assert.Same(first.Parameters[0], where.Arguments[0]);
        var third = Unquote(filtered.Arguments[1]);
        var consume = Call(third.Body, nameof(Extensions.Consume));
        var join = Call(consume.Arguments[0], nameof(Queryable.Join));
        Assert.Same(third.Parameters[0], join.Arguments[0]);
        Assert.Same(second.Parameters[0], join.Arguments[1]);
    }

    [Fact]
    public void Consumer_Can_Close_With_An_Unrelated_Query()
    {
        var query = rows.ToCte(root => ids.Where(id => id > 0).Consume());
        var consume = Call(Unquote(query.Expression.Arguments[1]).Body, nameof(Extensions.Consume));
        Call(consume.Arguments[0], nameof(Queryable.Where));
        var terminal = ids.Consume();
        Assert.Same(ids, terminal.Source);
        Assert.Same(ids.Expression, terminal.Expression.Arguments[0]);
    }

    [Fact]
    public void Facades_Expose_Distinct_Boundaries()
    {
        Assert.False(typeof(TableExpressionContinuation<int>)
            .IsAssignableFrom(typeof(RootTableExpressionQueryable<Row, int>)));
        Assert.False(typeof(TableExpressionConsumerQueryable<int>)
            .IsAssignableFrom(typeof(TableExpressionQueryable<Row, int>)));
        Assert.True(typeof(TableExpressionContinuation<int>)
            .IsAssignableFrom(typeof(TableExpressionQueryable<Row, int>)));
        Assert.True(typeof(TableExpressionContinuation<int>)
            .IsAssignableFrom(typeof(TableExpressionConsumerQueryable<int>)));
        Assert.False(typeof(TableExpressionContinuation<int>)
            .IsAssignableFrom(typeof(SourceModifiedQueryable<int>)));
        Assert.False(typeof(IQueryable).IsAssignableFrom(typeof(RootTableExpressionQueryable<Row, int>)));
        Assert.False(typeof(IQueryable).IsAssignableFrom(typeof(TableExpressionQueryable<Row, int>)));
        Assert.False(typeof(IQueryable).IsAssignableFrom(typeof(TableExpressionConsumerQueryable<int>)));
        Assert.True(typeof(IQueryable<int>).IsAssignableFrom(typeof(SourceModifiedQueryable<int>)));
    }

    [Fact]
    public void Root_Hidden_In_Projection_Is_Rejected()
    {
        Assert.Throws<ArgumentException>(() =>
            rows.ToCte(root => root.Select(row =>
                ids.ToCte(nested => nested.Consume())).Consume()));
    }

    [Fact]
    public void Row_Lock_Is_A_Source_Modification_Not_A_Consumer()
    {
        var locked = rows.AsForUpdate();
        Assert.IsType<SourceModifiedQueryable<Row>>(locked);
        Call(locked.Expression, nameof(Extensions.AsForUpdate));

        var query = rows.ToCte(cte => cte.Select(row => row.ForUpdate()).Consume());
        var consume = Call(Unquote(query.Expression.Arguments[1]).Body, nameof(Extensions.Consume));
        var projection = Call(consume.Arguments[0], nameof(Queryable.Select));
        Call(Unquote(projection.Arguments[1]).Body, nameof(Extensions.ForUpdate));

        var composed = locked.Where(row => row.State).OrderBy(row => row.Id);
        Assert.IsType<QueryableBuilder<Row>>(composed);
        Assert.Same(locked.Provider, composed.Provider);
        Assert.Throws<NotSupportedException>(() => composed.ToList());
        Assert.Throws<NotSupportedException>(() => composed.Count());
    }

    [Fact]
    public void Update_Returning_Opens_Source_Scope_And_Can_Be_A_Cte_Definition()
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

        var block = rows.ToCte(root =>
            root.AsReturningUpdate(set => set.Set(row => row.State, row => true))
                .AsCte(changed => changed.Select(row => row.Updated.Id).Consume()));
        var sub = Call(Unquote(block.Expression.Arguments[1]).Body, nameof(Extensions.AsCte));
        Call(sub.Arguments[0], nameof(Extensions.AsReturningUpdate));
        Call(Unquote(sub.Arguments[1]).Body, nameof(Extensions.Consume));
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
