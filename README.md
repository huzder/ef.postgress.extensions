# EF.PostgresExtensions

**PostgreSQL power. LINQ ergonomics.**

[![NuGet](https://img.shields.io/nuget/vpre/EF.PostgresExtensions?label=NuGet&color=0f766e)](https://www.nuget.org/packages/EF.PostgresExtensions)
[![NuGet downloads](https://img.shields.io/nuget/dt/EF.PostgresExtensions)](https://www.nuget.org/packages/EF.PostgresExtensions)
[![CI](https://github.com/huzder/ef.postgress.extensions/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/huzder/ef.postgress.extensions/actions/workflows/build.yml)
[![GitHub stars](https://img.shields.io/github/stars/huzder/ef.postgress.extensions)](https://github.com/huzder/ef.postgress.extensions/stargazers)

[**Project website**](https://huzder.github.io/ef.postgress.extensions/) · [**Executable SQL examples**](https://huzder.github.io/ef.postgress.extensions/examples.html) · [NuGet](https://www.nuget.org/packages/EF.PostgresExtensions) · [Releases](https://github.com/huzder/ef.postgress.extensions/releases)

Compose PostgreSQL CTEs, row locks, INSERT / UPDATE / DELETE RETURNING and native PostgreSQL 18 OLD / NEW over ordinary EF Core IQueryable expressions. One composable query pipeline, without hand-written SQL strings. Tested against a real PostgreSQL 18 server on EF Core 9, 10 and 11.

```csharp
var batch = db.Messages.Where(m => m.State == 0)
    .OrderBy(m => m.Id).Take(10)
    .AsForUpdate(RowLockWait.SkipLocked).AsCte();

var changes = await batch.AsReturningUpdate(set =>
    set.Set(m => m.State, m => m.State + 1)).ToListAsync();
```

**Preview:** see the supported query shapes and limitations below. If the library helps with a real PostgreSQL use case, star the repository or share your scenario in [Issues](https://github.com/huzder/ef.postgress.extensions/issues).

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
Each `AsCte()` definition gets a query-local SQL name. Reuse the returned
`IQueryable` to reference that definition several times. Calling `AsCte`
separately on the original source creates independent definitions, including
when it reads a sequence or calls a volatile SQL function.

```csharp
var pending = db.Messages.Where(m => m.State == 0)
    .AsCte(CteMaterialization.Materialized);
```

`Materialized` asks PostgreSQL to evaluate the CTE separately.
`NotMaterialized` allows it to fold eligible reads into their consumers.
`Default` leaves the choice to PostgreSQL. PostgreSQL still evaluates a
multiply referenced volatile CTE once, even with `NOT MATERIALIZED`.

To factor repeated embedded queries automatically, call `WithCteReuse()` on
the consuming query. For example:

```csharp
var ids = db.Messages.Where(m => m.State == 0).Select(m => m.Id);
var adjacent = db.Messages.Where(m => ids.Contains(m.Id) && ids.Contains(m.Id + 1))
    .WithCteReuse();
```

Reuse recognizes identical uncorrelated filters and scalar projections over a
mapped table with ordinary side-effect-free reads. Predicates can compare mapped
properties, constants and parameters. Correlated predicates, raw SQL, function
calls, paging, locks, mutations and entities with global filters keep their
evaluation boundaries. Use explicit CTEs for more complex shapes.

Nonrecursive uncorrelated SELECT and data-modifying CTEs and source-local row locking
are supported. Recursive CTEs, split queries with shared scope, and automatic NativeAOT query
precompilation are not part of the CTE contract. Prepared commands are supported
through the separate build-host preparation API. The preview API replaces
ToCte/Consume/ToCteCommand with AsCte and standard EF operators.

## First row per key

Use LINQ `DistinctBy` to keep the first row for each key in the source ordering.
For example, this returns the newest message in each state, newest first:

```csharp
var latest = await db.Messages.OrderByDescending(m => m.CreatedAt)
    .ThenByDescending(m => m.Id)
    .DistinctBy(m => m.State)
    .Select(m => new { m.Id, m.Text }).ToListAsync();
```

The provider translates this to PostgreSQL `DISTINCT ON`. The inner ordering
selects each winner, and the outer ordering preserves LINQ ordering for paging.
Use a unique tie-breaker for repeatable results. Without ordering, PostgreSQL
can choose any row in a group. Custom .NET equality comparers require client evaluation.

Use `DistinctOn` to express PostgreSQL ordering directly. Put all key expressions
at the start of `OrderBy` / `ThenBy`, in either direction, before any tie-breakers.
Both operators support compound keys and subsequent projections:

```csharp
var latest = db.Messages.OrderBy(m => m.TenantId).ThenBy(m => m.State)
    .ThenByDescending(m => m.Id).DistinctOn(m => new { m.TenantId, m.State });
```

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
for this package's UPDATE OLD/NEW contract. No legacy emulation. DELETE returns the deleted row.

Current limits: single-table scalar entities with public parameterless
constructors and writable mapped properties, no value converters or
navigations. UPDATE/DELETE support joined sources; ordering, pagination, grouping, DISTINCT and key changes are rejected. INSERT requires a DbSet
target and explicit member initializer. No upsert or DEFAULT VALUES-only
insert. A RETURNING query is a mutation on enumeration, not a repeatable read.
Reusing one operation instance in the same statement shares its CTE; separate
operation instances are distinct (their identities also distinguish EF cache
keys). Do not modify the same physical row in multiple CTEs in a statement.
PostgreSQL data-modifying CTEs execute with a shared snapshot; use their
RETURNING rows, not a fresh target-table read, to communicate changes.
No split-query or nested collection materialization contract.

### Mutations with JOIN

```csharp
var joined = from m in db.Messages
             join p in db.Messages.Where(p => p.Id <= 2)
                 on m.Id equals p.Id + 2
             select new { Target = m, Source = p };

var updated = joined.AsReturningUpdate(x => x.Target,
    set => set.Set(m => m.State, x => x.Target.State + x.Source.Id)
              .Set(m => m.Text, x => x.Source.Text));

var rows = await updated.ToListAsync();
foreach (var (current, previous) in rows)
{
    // Native PostgreSQL 18 NEW and OLD row images.
}
```

Alternatively, select the entity from a join first and use the original
one-argument overload. For DELETE use `joined.AsReturningDelete(x => x.Target)`.
Inner/cross joins with a directly mapped target are emitted as UPDATE FROM or
DELETE USING. Outer joins and derived targets use a derived SELECT matched
against the physical target primary key (including composite keys).
The latter evaluates SET values in the joined statement snapshot rather than
recalculating them against a concurrently updated target row; use appropriate
transaction isolation if that distinction matters. As in PostgreSQL UPDATE
FROM, each target key must match at most one source row for deterministic SET
values; a target row is updated only once, and duplicate matches do not have
a defined winner. OLD/NEW are always the native actual modified row images.

## Row locking

```csharp
await using var tx = await db.Database.BeginTransactionAsync();

var batch = db.Messages.Where(m => m.State == 0)
    .OrderBy(m => m.Id).Take(10)
    .AsForUpdate(RowLockWait.SkipLocked).AsCte();

var changes = await batch.AsReturningUpdate(set =>
    set.Set(m => m.State, m => m.State + 1)).ToListAsync();

await tx.CommitAsync();
```

| API | PostgreSQL clause |
| --- | --- |
| AsForUpdate() | FOR UPDATE |
| AsForNoKeyUpdate() | FOR NO KEY UPDATE |
| AsForShare() | FOR SHARE |
| AsForKeyShare() | FOR KEY SHARE |

All four accept RowLockWait.Wait (default), NoWait or SkipLocked. They return
ordinary IQueryable instances, without implicitly introducing a CTE. The
modifier stays inside the SELECT it modifies; apply it before AsCte to lock
physical rows rather than the CTE reference. Identity projection syntax
`query.Select(row => row.ForUpdate())` and the corresponding three row markers
are also supported. Other row-marker projections are rejected.

Place predicates, ordering and batch limits before the modifier. Row locks
last until transaction end; without an explicit transaction they are released
at statement completion. PostgreSQL may push outer predicates into a derived
SELECT, so use AsCte for a reusable named batch. Plain inner joins lock every
participating table. To lock particular inputs of a join, select their entities:

```csharp
var jobs = from job in db.Jobs
           join queue in db.Queues on job.QueueId equals queue.Id
           select new { job, queue };
var batch = await jobs.OrderBy(x => x.job.Id).Take(10)
    .AsForUpdateOf(x => x.job, RowLockWait.SkipLocked).ToListAsync();
```

All four strengths have an `Of` variant. Use `x => new { x.job, x.queue }` to
lock multiple inputs. Selectors distinguish aliases in self-joins. PostgreSQL
allows locking the preserved side of an outer join. Targets must be physical
tables in the current SELECT. For grouping, DISTINCT, set operations and CTEs,
apply the lock to the base query before composing.

## Build

```sh
dotnet test ef.postgress.extensions.slnx
```

.NET 11 SDK with .NET 8/10 runtimes for the other targets.

## PostgreSQL end-to-end tests

GitHub Actions starts a real PostgreSQL 18 service before running the test suite.
The E2E tests execute ordinary EF LINQ queries through an open Npgsql connection and assert the materialized results.
Most tests use connection-local temporary tables; the contention test creates and drops a shared test table.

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

| EfCoreMajor | TFM | Npgsql EF dependency range | Package major |
| --- | --- | --- | --- |
| 9 | net8.0 | [9.0.4,10.0.0) | 9 |
| 10 (default) | net10.0 | [10.0.4,11.0.0) | 10 |
| 11 | net11.0 | [11.0.0,12.0.0) | 11 |

```sh
dotnet test ef.postgress.extensions.slnx -p:EfCoreMajor=9
dotnet pack ef.postgress.extensions/ef.postgress.extensions.csproj -p:EfCoreMajor=9 -c Release -o artifacts
```

CI builds, runs the real PostgreSQL E2E suite, and packs each adapter separately.
The NuGet ID is `EF.PostgresExtensions`; choose the matching package major
explicitly and treat restore warnings about incompatible dependencies as errors.
CI publishes release packages to NuGet.org only after creating a new GitHub Release.
Unchanged builds skip both release creation and automatic NuGet publication.
To retry an existing release, use Actions → build → Run workflow on `main`
with its `release_tag`. The `production` environment requires the `NUGET_USER`
secret and a matching NuGet.org Trusted Publishing policy. Internal EF/Npgsql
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
Recursive CTEs are not yet supported. The published website displays executable examples from the latest release with a successful NuGet upload marker.

## Pull request and release pipeline

PRs targeting main run the EF 9/10/11 test matrix only when package, generator,
tests or other build inputs change. Site/README-only changes pass the
`merge-ready` gate without starting PostgreSQL or .NET builds. Require the
`merge-ready` status check (GitHub Actions, strict/up-to-date) in a main
ruleset to enforce this before merge.

Successful tests upload the compiled runtime/generator binaries, intermediate
build state, packages and captured PostgreSQL logs. The candidate job repacks
the same binaries at the next preview version with generated documentation
and creates a manifest of the merge tree, version and SHA-256 asset hashes.
A push to main promotes a matching successful same-repository PR candidate;
direct pushes, fork PRs and missing/expired/stale candidates fall back to
testing changed inputs on main. Publication never recompiles a promoted
candidate. The version-neutral fingerprint is compared with the latest release;
test-only changes do not create a new version. A stale version is rejected.
Manual NuGet retries still use the build workflow's release_tag input.

### Release issue planning

Creating a new empty GitHub Release draft runs `release-initiative.yml`. It
creates one parent issue per draft and links every currently open, root issue
labeled `next-release` as a native GitHub sub-issue. Drafts with release notes,
published releases, and edited releases do not trigger issue creation. The
parent title is a deterministic list of the selected issue titles (truncated
only when GitHub's title limit requires it), and its body records the selected
issue numbers so rerunning a failed workflow resumes the same snapshot instead
of creating duplicates.

This workflow only organizes issues; it does not generate code, create child
pull requests, stack or squash commits, or merge anything. Those actions need
an authorized coding-agent/PR integration and protected-branch configuration
that are not present in this repository. Copilot Automations are currently
disabled for this repository and cannot be managed by this workflow token.
In particular, the current `main`
ruleset allows rebase merges only and has no required status checks configured;
the existing build workflow runs PR checks only for PRs targeting `main`.
Therefore the requested one-test-only child PR gate, one-commit stacking, and
protected final merge are not enabled by this repository change. Configure the
appropriate GitHub ruleset and an explicitly authorized PR-producing
integration before automating those steps; do not bypass the ruleset.
