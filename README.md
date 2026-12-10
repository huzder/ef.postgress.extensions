# ef.postgress.extensions

PostgreSQL query composition over expression trees. A draft LINQ-to-SQL bridge
supports nonrecursive entity CTE blocks; execution/materialization is not implemented.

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

.NET 10 SDK or newer. Tests verify expression composition, facade boundaries and SQL generation.
Enumeration and scalar execution are intentionally unsupported.

## SQL generator draft

The Generation namespace contains a first, isolated SQL AST extension for
Npgsql 10.0.4. The CTE facade can be translated via ToCteCommand(context).

Register the generator with
`ReplaceService<IQuerySqlGeneratorFactory, PostgresQuerySqlGeneratorFactory>()`.
Call the factory's `Create().GetCommand(sqlTree)` with an already-translated
SQL tree. Standard EF SelectExpression, ColumnExpression and SqlParameterExpression
nodes are rendered by Npgsql, including parameter registration in one command.

Custom nodes: WithBlockExpression, CteDefinitionExpression, CteConsumerExpression,
CteReferenceExpression, ForUpdateExpression, UpdateReturningExpression.
The draft supports unaliased statement bodies, nonrecursive WITH and basic
FOR UPDATE; it does not validate all PostgreSQL semantics, integrate the
materializer, or translate INSERT RETURNING. No database is needed
for the generator tests.

## LINQ query syntax

```csharp
using ef.postgress.extensions;
using ef.postgress.extensions.Generation;

var query =
    from messages in db.Messages.ToCte()
    from pending in messages.Where(m => m.State == 0).AsCte()
    select pending.Select(m => m.Id);

var command = query.ToCteCommand(db);
// command.CommandText: one WITH statement
// command.ParameterValues: EF-extracted values for the relational command
```

Register the generator as shown above. Both continuation syntax and query
syntax use the same translator. The outer query syntax builds CTE definitions,
while the final select produces an ordinary relational query.

The current bridge supports mapped single-table entity definitions and a
normal EF SELECT consumer. It runs the provider preprocessor, translator,
postprocessor and parameter processor per SELECT, then replaces temporary
CTE query roots with CteReferenceExpression. Arbitrary projected CTE row
shapes, model global filters on CTE entities, inheritance, owned navigations,
user FromSql and source modification markers are not supported yet. The
consumer is translated to SQL only, without EF shaper execution.
