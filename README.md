# ef.postgress.extensions

Typed PostgreSQL query composition for EF-style LINQ sources. This revision builds
expression trees; it does not translate or execute SQL yet. The original source
provider is not used to execute PostgreSQL-specific operations.

## CTE composition

```csharp
var query = db.Messages.ToCte(messages =>
    messages.Where(m => m.State == 0).AsCte(pending =>
        from message in pending
        select message.ForUpdate()));
```

`ToCte` marks a root; `AsCte` marks a CTE stage. Continuations are quoted
expressions over typed CTE facades, so a nested continuation can capture
an earlier CTE parameter. LINQ operators remain in the expression tree.
`query.Expression` is the input to a future translator.

## Row locking

```csharp
var locked = db.Messages.Where(m => m.State == 0).AsForUpdate();

var projectedLock = db.Messages.ToCte(messages =>
    from message in messages
    select message.ForUpdate());
```

`ForUpdate` is a row marker inside an expression; `AsForUpdate` marks a
query. Neither acquires locks before SQL translation and execution.

## RETURNING

```csharp
var updated = db.Messages.Where(m => m.State == 0)
    .AsReturningUpdate(set => set.Set(m => m.State, m => 1));

var result = from row in updated
             select new { row.Updated.Id, PreviousState = row.Prev.State };

var inserted = source.AsReturningInsert(db.Messages,
    item => new Message { Id = item.Id, State = 0 });
```

Setter chains are expression-only. The update result exposes updated and
previous row images. Their SQL implementation and PostgreSQL version
compatibility are translator responsibilities. Insert takes an explicit
target and a source-to-entity projection.

## Build

```sh
dotnet test ef.postgress.extensions.slnx
```

Requires the .NET 10 SDK. Enumeration and scalar execution intentionally
throw until the PostgreSQL translator/execution layer is implemented.
No EF Core package or PostgreSQL connection is required for composition tests.
