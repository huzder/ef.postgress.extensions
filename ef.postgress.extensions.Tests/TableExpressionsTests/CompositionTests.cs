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
    public void Row_Locks_Require_Ef_Provider()
    {
        Assert.Throws<NotSupportedException>(() => rows.AsForUpdate());
        Assert.Throws<NotSupportedException>(() => rows.AsForNoKeyUpdate());
        Assert.Throws<NotSupportedException>(() => rows.AsForShare());
        Assert.Throws<NotSupportedException>(() => rows.AsForKeyShare());
    }

    [Fact]
    public void Returning_Requires_Ef_Provider()
    {
        Assert.Throws<NotSupportedException>(() => rows.AsReturningUpdate(set => set.Set(r => r.State, r => !r.State)));
        Assert.Throws<NotSupportedException>(() => rows.AsReturningUpdateNew(set => set.Set(r => r.State, r => !r.State)));
        Assert.Throws<NotSupportedException>(() => rows.AsReturningDelete());
        Assert.Throws<NotSupportedException>(() => ids.AsReturningInsert(rows, id => new Row { Id = id, State = true }));
    }

    private sealed class Row
    {
        public int Id { get; set; }
        public bool State { get; set; }
    }
}
