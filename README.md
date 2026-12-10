# ef.postgress.extensions

PostgreSQL query composition over ordinary EF Core IQueryable expressions.

## CTE API

```csharp
using ef.postgress.extensions;
using Microsoft.EntityFrameworkCore;

var initial = db.Messages.Where(m => m.Id > min).AsCte();
var pending = initial.Where(m => m.State == 0).AsCte();

var query = from message in pending
            join original in initial on message.Id equals original.Id
            select new { message.Id, original.Text };

var rows = await query.ToListAsync();
var sql = query.ToQueryString();
```

`AsCte()` marks an ordinary IQueryable; no root, consumer, or execution facade
is needed. EF owns query compilation, parameter extraction, caching and
materialization. The translating visitor pushes marked queries down to
ordinary SelectExpressions, the postprocessor preserves their projections,
and the SQL generator hoists them in post-order into a single WITH scope.
The preprocessor assigns deterministic names before navigation expansion;
repeated structurally identical marker expressions reuse a definition. Only markers reachable from the executed expression participate.
Independent but structurally identical definitions are also shared; volatile
expressions requiring independent evaluation are not a supported contract.

Nonrecursive uncorrelated SELECT and data-modifying CTEs are supported. Row locking,
recursive CTEs, split queries with shared scope, and automatic NativeAOT query
precompilation are not part of the CTE contract. Prepared commands are supported
through the separate build-host preparation API. The preview API replaces
ToCte/Consume/ToCteCommand with AsCte and standard EF operators.

## INSERT / UPDATE / DELETE RETURNING

```csharp
var updated = db.Messages.Where(m => m.State == 0)
    .AsReturningUpdate(set => set.Set(m => m.State, m => m.State + 1));

var changes = await updated.Select(x => new { x.Prev.State, Updated = x.Updated.State }).ToListAsync();

var deleted = await db.Messages.Where(m => m.State == 2)
    .AsReturningDelete().ToListAsync();

var inserted = await db.Messages.Where(m => m.Id < 10).AsCte()
    .AsReturningInsert(db.Messages, m => new Message { Id = m.Id + 100, Text = m.Text })
    .ToListAsync();
```

Each operation is an IQueryable and automatically becomes a data-modifying
CTE when executed. Subsequent LINQ operators compose over the actual RETURNING
rows. No separate command executor. Update setters are expressions, and SQL
uses the target row's current values rather than a client-side calculation.
INSERT emits INSERT SELECT and leaves omitted columns to database defaults.
The returned objects are detached row images, not tracked entities.
PostgreSQL 18+ with `UseNpgsql(cs, pg => pg.SetPostgresVersion(18, 0))` is required
for both UPDATE row images; use `AsReturningUpdateNew` for only the new image
on earlier PostgreSQL versions. DELETE returns the deleted row.

Current limits: single-table scalar entities with public parameterless
constructors and writable mapped properties, no value converters or
navigations. UPDATE/DELETE require a single target table and WHERE; joins,
ordering, pagination and key changes are rejected. INSERT requires a DbSet
target and explicit member initializer. No upsert or DEFAULT VALUES-only
insert. A RETURNING query is a mutation on enumeration, not a repeatable read.
Reusing one operation instance in the same statement shares its CTE; separate
operation instances are distinct (their identities also distinguish EF cache
keys). Do not modify the same physical row in multiple CTEs in a statement.
PostgreSQL data-modifying CTEs execute with a shared snapshot; use their
RETURNING rows, not a fresh target-table read, to communicate changes.
No split-query or nested collection materialization contract.

`AsForUpdate` remains an independent draft.

## Build

```sh
dotnet test ef.postgress.extensions.slnx
```

.NET 11 SDK with .NET 8/10 runtimes for the other targets.

## PostgreSQL end-to-end tests

GitHub Actions starts a real PostgreSQL 18 service before running the test suite.
The E2E tests execute ordinary EF LINQ queries through an open Npgsql connection and assert the materialized results.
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
Tests cover repeated CTE references, projected CTEs, tracked entities, terminal operators, captured parameter changes and empty results.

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
`OnConfiguring`. The extension registers the SQL generator and scoped preprocessor/translation/postprocessing factories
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
CTE grammar. The build-host preparation API exposes RequiresDynamicCode / RequiresUnreferencedCode annotations. The NuGet is
not marked globally IsAotCompatible or IsTrimmable.

For an AOT or fully trimmed application, prepare a fixed SQL shape on an
untrimmed JIT build host using the same EF model and provider configuration:

```csharp
var snapshot = query.Prepare();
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
Automatic CTE precompilation is not implemented. The JIT query path uses standard EF materialization; prepared native commands return a reader.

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
   - Environment: `production`.
   - Package pattern: `EF.PostgresExtensions`
   - Scopes: allow creating the package and publishing new versions.
2. Configure a GitHub Actions secret named `NUGET_USER` with the NuGet.org username of the trusted publisher. The publishing job uses the `production` environment. No account identifiers or API keys should be committed.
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
Recursive CTEs and locking are intentionally omitted until LINQ translation supports them.
