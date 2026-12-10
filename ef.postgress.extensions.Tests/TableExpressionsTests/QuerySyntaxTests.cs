using System.Linq.Expressions;
using ef.postgress.extensions;

namespace ef.postgress.extensions.Tests.TableExpressionsTests;

public class QuerySyntaxTests
{
    private readonly IQueryable<int> ids = Array.Empty<int>().AsQueryable();

    [Fact]
    public void Query_Syntax_Lowers_To_Existing_Continuation_Grammar()
    {
        var query =
            from root in ids.ToCte()
            from filtered in root.Where(id => id > 0).AsCte()
            from independent in ids.AsCte()
            from combined in (from left in filtered
                              join right in independent on left equals right
                              select left).AsCte()
            select (from item in combined
                    join original in root on item equals original
                    select item);

        var first = query.Setup;
        var filteredCall = Call(first.Body, nameof(Extensions.AsCte));
        var where = Call(filteredCall.Arguments[0], nameof(Queryable.Where));
        Assert.Same(first.Parameters[0], where.Arguments[0]);

        var second = Unquote(filteredCall.Arguments[1]);
        var independentCall = Call(second.Body, nameof(Extensions.AsCte));
        var third = Unquote(independentCall.Arguments[1]);
        var combinedCall = Call(third.Body, nameof(Extensions.AsCte));
        var combinedJoin = Call(combinedCall.Arguments[0], nameof(Queryable.Join));
        Assert.Same(second.Parameters[0], combinedJoin.Arguments[0]);
        Assert.Same(third.Parameters[0], combinedJoin.Arguments[1]);

        var fourth = Unquote(combinedCall.Arguments[1]);
        var consumer = Call(fourth.Body, nameof(Extensions.Consume));
        var finalJoin = Call(consumer.Arguments[0], nameof(Queryable.Join));
        Assert.Same(fourth.Parameters[0], finalJoin.Arguments[0]);
        Assert.Same(first.Parameters[0], finalJoin.Arguments[1]);
    }

    [Fact]
    public void Single_Definition_And_Arbitrary_Consumer()
    {
        var query =
            from root in ids.ToCte()
            select ids.Where(id => id > 0);

        var consumer = Call(query.Setup.Body, nameof(Extensions.Consume));
        Call(consumer.Arguments[0], nameof(Queryable.Where));
    }

    [Fact]
    public void Direct_Reference_Can_Be_Consumed()
    {
        var query =
            from root in ids.ToCte()
            select root;

        var consumer = Call(query.Setup.Body, nameof(Extensions.Consume));
        Assert.Same(query.Setup.Parameters[0], consumer.Arguments[0]);
    }

    [Fact]
    public void Scope_Branches_Do_Not_Mutate_Each_Other()
    {
        var root = ids.ToCte();
        var first = from source in root
                    from filtered in source.Where(id => id > 0).AsCte()
                    select filtered;
        var second = from source in root
                     select source;

        Call(first.Setup.Body, nameof(Extensions.AsCte));
        Call(second.Setup.Body, nameof(Extensions.Consume));
    }

    [Fact]
    public void Root_Hidden_In_Consumer_Is_Rejected()
    {
        Assert.Throws<ArgumentException>(() =>
            from root in ids.ToCte()
            select root.Select(id => ids.ToCte()));
    }

    [Fact]
    public void Source_Modification_Remains_A_Definition_Source()
    {
        var query =
            from root in ids.ToCte()
            from locked in root.AsForUpdate().AsCte()
            select locked;

        var sub = Call(query.Setup.Body, nameof(Extensions.AsCte));
        var lockedCall = Call(sub.Arguments[0], nameof(Extensions.AsForUpdate));
        Assert.Same(query.Setup.Parameters[0], lockedCall.Arguments[0]);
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
}
