# ef.postgress.extensions

Expression-only PostgreSQL query composition. SQL translation and execution
are not implemented yet.

## Block grammar

```text
RootTableExpressionQueryable     WITH cte AS (...),
  TableExpressionQueryable       subcte AS (...),
    TableExpressionQueryable     another AS (...)
      TableExpressionConsumerQueryable  SELECT ... / final SQL

SourceModifiedQueryable          independent SQL source modification scope
```

The root and CTE definitions are not IQueryable sources. Their quoted
continuations receive an ordinary IQueryable representing a CTE reference.
Only a sub-CTE or a consumer is a valid continuation. A root cannot be nested
in a block. A consumer closes a block, not a LINQ projection or source modifier.

```csharp
var query = db.Messages.ToCte(messages =>
    messages.Where(m => m.State == 0).AsCte(pending =>
        (from message in pending
         select message.Id).Consume()));
```

The final query can be arbitrary and need not read the last CTE.
`Consume()` explicitly marks the boundary. `query.Expression` is the input
to the future translator. The root is intentionally not IQueryable; normal
LINQ belongs inside the block, before Consume.

## Source modifications

```csharp
var locked = db.Messages.Where(m => m.State == 0).AsForUpdate();

var query = db.Messages.ToCte(messages =>
    messages.Select(message => message.ForUpdate()).AsCte(locked =>
        locked.Consume()));

var updated = db.Messages.Where(m => m.State == 0)
    .AsReturningUpdate(set => set.Set(m => m.State, m => 1));

var inserted = source.AsReturningInsert(db.Messages,
    item => new Message { Id = item.Id, State = 0 });
```

AsForUpdate, AsReturningUpdate and AsReturningInsert return
SourceModifiedQueryable, not a CTE continuation. Ordinary LINQ over them
produces ordinary QueryableBuilder nodes and retains the marker in the tree.
ForUpdate is a row marker inside an expression. A modified source can become
a CTE definition or be explicitly consumed. Setter chains are quoted, and
the translator must implement SQL generation and old/new row image semantics.

## Build

```sh
dotnet test ef.postgress.extensions.slnx
```

.NET 10 SDK. Tests verify expression composition and facade boundaries.
Enumeration and scalar execution are intentionally unsupported.
