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

.NET 11 SDK (with .NET 8/10 runtimes for the other targets). Tests verify expression composition, facade boundaries and SQL generation.
Enumeration and scalar execution are intentionally unsupported.

## SQL generator draft

The Generation namespace contains a first, isolated SQL AST extension for
Npgsql EF providers 9–11. The CTE facade can be translated via ToCteCommand(context).

Enable the package once in the DbContext options (see DI registration below).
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

Enable the package as shown below. Both continuation syntax and query
syntax use the same translator. The outer query syntax builds CTE definitions,
while the final select produces an ordinary relational query.

The current bridge supports mapped single-table entity definitions and a
normal EF SELECT consumer. It runs the provider preprocessor, translator,
postprocessor and parameter processor per SELECT, then replaces temporary
CTE query roots with CteReferenceExpression. Arbitrary projected CTE row
shapes, model global filters on CTE entities, inheritance, owned navigations,
user FromSql and source modification markers are not supported yet. The
consumer is translated to SQL only, without EF shaper execution.

## PostgreSQL end-to-end tests

GitHub Actions starts a real PostgreSQL 18 service before running the test suite.
The E2E tests execute the generated `IRelationalCommand` with EF's parameter
bindings through an open Npgsql connection and assert the returned rows.
They use connection-local temporary tables; no persistent schema is required.

For a local run (Docker optional if you already have a test database):

```sh
docker run --rm -d --name extensions-e2e \
  -e POSTGRES_DB=extensions_e2e -e POSTGRES_USER=extensions \
  -e POSTGRES_PASSWORD=extensions -p 5432:5432 postgres:18

# Once pg_isready reports ready:
export POSTGRES_E2E_CONNECTION='Host=127.0.0.1;Port=5432;Database=extensions_e2e;Username=extensions;Password=extensions'
dotnet test ef.postgress.extensions.slnx --filter 'Category=PostgreSQL'
docker stop extensions-e2e
```

Without `POSTGRES_E2E_CONNECTION` the E2E tests are explicitly skipped.
The tests cover query syntax, continuation syntax, repeated CTE references,
captured parameter changes, and empty results. EF shaper/materialization
integration remains out of scope: rows are read from the relational reader.

## EF Core compatibility and packing

The same public API is built against each EF Core major independently.
The package major matches the provider major; targeting a newer .NET runtime
does not automatically switch the EF adapter.

| EfCoreMajor | TFM | Npgsql EF dependency range | Package version (draft) |
| --- | --- | --- | --- |
| 9 | net8.0 | [9.0.4,10.0.0) | 9.0.0-preview.3 |
| 10 (default) | net10.0 | [10.0.4,11.0.0) | 10.0.0-preview.3 |
| 11 | net11.0 | [11.0.0,12.0.0) | 11.0.0-preview.3 |

```sh
dotnet test ef.postgress.extensions.slnx -p:EfCoreMajor=9
dotnet pack ef.postgress.extensions/ef.postgress.extensions.csproj -p:EfCoreMajor=9 -c Release -o artifacts
```

CI builds, runs the real PostgreSQL E2E suite, and packs each adapter separately.
The NuGet ID is `EF.PostgresExtensions`; choose the matching package major
explicitly and treat restore warnings about incompatible dependencies as errors.
CI publishes release packages to NuGet.org after the GitHub Release succeeds. Internal EF/Npgsql
APIs can change even in patches; the ranges are compatibility bounds, not
a claim that every future patch has been tested.

## DI registration

Enable the extension when configuring Npgsql:

```csharp
using ef.postgress.extensions;

services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString, pg => pg.UsePostgresExtensions()));
```

Alternatively use `options.UseNpgsql(connectionString).UsePostgresExtensions()`.
The same options API works with `AddDbContextPool`, `AddDbContextFactory` and
`OnConfiguring`. The extension registers the singleton SQL generator factory
in EF's internal service provider, not the application's DI container.
It is idempotent and does not replace the Npgsql provider itself. With the packaged source generator, direct UseNpgsql calls in consumer source code automatically enable it (see below).

If you explicitly supply an EF internal service provider:

```csharp
var efServices = new ServiceCollection()
    .AddEntityFrameworkPostgresExtensions()
    .BuildServiceProvider();

options.UseNpgsql(connectionString)
    .UsePostgresExtensions()
    .UseInternalServiceProvider(efServices);
```

The caller owns that service provider and its lifetime. A third-party custom
SQL generator factory is not automatically composable with this extension.

### Automatic registration from the NuGet package

The package includes an incremental Roslyn generator and a buildTransitive
targets file. A direct package reference automatically intercepts supported
Npgsql `UseNpgsql` calls in the consumer's C# source and invokes the original
provider method followed by `UsePostgresExtensions()`. No application code
changes are required:

```csharp
services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
```

The generator uses semantic binding, not text replacement. It preserves
overload selection, generic arguments and callbacks. The package requires a
Roslyn 4.12+ compiler (.NET 9 SDK or newer), even when targeting net8.0.
The compiler interceptor namespace is configured by the package itself.
Disable automatic registration if desired:

```xml
<PropertyGroup>
  <EFPostgresExtensionsAutoRegistration>false</EFPostgresExtensionsAutoRegistration>
</PropertyGroup>
```

Explicit `UsePostgresExtensions()` remains supported. Calls inside precompiled
assemblies, delegate method groups, expression trees and other generators'
output are not intercepted. Projects supplying their own EF internal service
provider still need explicit `AddEntityFrameworkPostgresExtensions()`.
Interception requires a compatible C# compiler; another interceptor targeting
the same call site is a compile-time conflict. CI builds an isolated consumer
using the actual .nupkg and verifies both automatic registration and opt-out.

## Trimming and NativeAOT

The EF runtime LINQ translation path is **not** a NativeAOT contract.
EF Core's experimental query precompilation does not recognize this custom
CTE grammar. Runtime translation and heterogeneous CTE lowering expose
RequiresDynamicCode / RequiresUnreferencedCode annotations. The NuGet is
not marked globally IsAotCompatible or IsTrimmable.

For an AOT or fully trimmed application, prepare a fixed SQL shape on an
untrimmed JIT build host using the same EF model and provider configuration:

```csharp
var snapshot = query.ToCteCommand(db).Prepare();
// Persist/generate snapshot.Command.CommandText and snapshot.Command.Parameters.
// snapshot.ProviderValues contains the EF-converted provider values.
```

Generate a C# declaration of the prepared command (or load its metadata using
your own AOT-safe serialization). In the native application:

```csharp
await using var dataSource = new NpgsqlSlimDataSourceBuilder(connectionString).Build();
await using var connection = await dataSource.OpenConnectionAsync();
await using var command = prepared.CreateCommand(connection, providerValues);
await using var reader = await command.ExecuteReaderAsync();
```

The prepared path does not initialize EF or compile expressions at runtime.
It supports built-in scalar input parameters with explicit PostgreSQL types.
The SQL shape may be specialized for original values (null semantics, inlined
constants, expanded collections); changing values is valid only if the shape
remains equivalent. EF value converters run at preparation, not execution.
Automatic CTE precompilation and EF materialization are not implemented.

CI publishes and executes a fully trimmed and a NativeAOT consumer of the
actual package against PostgreSQL. Its fixed SQL is exported from the JIT
LINQ consumer, not hand-written. The generator runs at compile time only.

## Source and symbols

The package contains Portable PDBs for runtime and generator assemblies,
embedded source and Source Link metadata, and original source files in
`src/runtime/` and `src/generator/` (not automatically compiled in consumer).
A separate `.snupkg` is built for symbol-server distribution. Both are CI
artifacts. Native executable symbols are controlled by the consuming
application's publish settings.

## Deterministic releases

After all EF 9/10/11 checks succeed on a push to main, CI builds the runtime
and generator again with fixed assembly versions, normalized paths, no PDB
and no commit-specific metadata. It compares SHA-256 fingerprints and
effective dependencies/build assets with the preceding release's
`fingerprint.json`. ZIP timestamps, README-only changes, test changes, PDB
changes and the release version itself are not release triggers.
Changes in the compiler or resolved package dependencies may change the fingerprint.
The normal packages retain full debugging assets and source files.

If the fingerprint changed (or this is the first release), the release job
increments the shared preview counter, builds the packages with that version,
and publishes a GitHub prerelease with all three .nupkg, all three .snupkg
and the comparison manifest. Tags use `v0.0.0-preview.N`; package versions
use `9.0.0-preview.N`, `10.0.0-preview.N`, and `11.0.0-preview.N`.
The first release starts at N=3. NuGet.org publication follows the GitHub Release.
If all fingerprints match, no new tag or release is created.
Only main pushes can create releases; PR jobs use read-only permissions. A manual main-branch dispatch can retry NuGet publication of an existing release.

## NuGet.org publication

The `publish-nuget` job runs after successful GitHub Release creation. It
downloads the exact three runtime packages and three symbol packages from
the release; it never rebuilds them. A successful upload adds
`nuget-published.json` to the release. Unchanged builds skip already uploaded
releases, but retry publication if the marker is missing. Upload and symbol
indexing on NuGet.org are asynchronous.

### One-time Trusted Publishing configuration

1. In your NuGet.org account, open Trusted Publishing and add a GitHub policy.
   - Repository owner: `huzder`
   - Repository: `ef.postgress.extensions`
   - Workflow file: `build.yml`
   - Environment: leave empty (this workflow does not use one).
   - Package pattern: `EF.PostgresExtensions`
   - Scopes: allow creating the package and publishing new versions.
2. Add a GitHub Actions repository secret named `NUGET_USER` containing your
   NuGet.org profile username (not your email address).
3. Make sure the NuGet account owns the package ID, or that it is available
   for initial publication.

No persistent NuGet API key is required. The job uses `NuGet/login@v1` to
exchange its GitHub OIDC token for a short-lived API key.

To retry an existing release, use **Actions → build → Run workflow** on
`main` and enter the release tag, e.g. `v0.0.0-preview.3`. The manual run
skips compilation and release creation; duplicates are skipped, and missing
symbol uploads are retried separately. If a package version already belongs
to another publisher or contains different bytes, investigate the conflict
before retrying. Do not reuse a published version for changed content.

## Executable CTE examples

The [CTE documentation tests](ef.postgress.extensions.Tests/EndToEnd/CteDocumentationTests.cs)
contain the actual C# snippets. Every scenario asserts its results on PostgreSQL.
During CI only, a disposable PostgreSQL container enables JSON logging. Each
documentation test has a unique application name, enables duration logging,
and reads the server's own log via `pg_read_file(pg_current_logfile('jsonlog'))`.
Only completed WITH executions for that test are exported, including the
server's bind parameter detail. Missing or extra executions fail the test.
The SQL displayed uses PostgreSQL's positional parameters, not EF's names.

After all EF 9/10/11 jobs pass, CI generates a self-contained
`cte-examples.html` from these captures and the marked source snippets.
Find it in the successful workflow's `cte-examples` artifact or in the
[GitHub release assets](https://github.com/huzder/ef.postgress.extensions/releases).
Published NuGet packages also contain `docs/cte-examples.html` and a
version-specific README link to the same release asset. GitHub may download
the HTML rather than render it; open it locally in a browser.
Documentation-only test changes regenerate CI artifacts but do not by themselves
trigger a new library release unless package configuration changes.

Inspired by [Microsoft Learn — CTE examples](https://learn.microsoft.com/sql/t-sql/queries/with-common-table-expression-transact-sql).
Recursive CTEs and DML are intentionally omitted until LINQ translation supports them.
