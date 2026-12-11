# v2: PostgreSQL expression grammar spike

Experimental branch; public LINQ API is unchanged. No releases from this branch.

## Boundaries

1. `Syntax/QuerySyntax.cs`: closed generic Expression.Extension nodes created by the public operators. The operation, source, operands and identity are represented by nodes. EF's parameter extraction visits their reduction to compatibility MethodCallExpressions.
2. `Generation/DmlLowering.cs`: existing closed generic builder constructs the returned row projection before EF navigation expansion. The transport keeps all operands visible to EF.
3. `Generation/NormalizedQuerySyntax.cs`: after EF's complete preprocessor, convert transport markers once to immutable, visitable PostgreSQL relational syntax. The already-known CLR Type is carried forward; no dynamic generic type construction here.
4. `CteTranslatingVisitor.VisitExtension`: double dispatch through Accept. TranslateCte, TranslateRowLock, TranslateDeleteReturning, TranslateInsertReturning and TranslateUpdateReturning reuse the existing EF SELECT boundary and shaper.
5. `DmlSqlPlan.cs`: final SQL AST has distinct DeleteReturningSqlExpression, InsertReturningSqlExpression and UpdateReturningSqlExpression. An enum annotation preserves operation identity through EF's optimizers, rather than a string name.
6. SQL generation still delegates standard relational operations to Npgsql.

The marker bridge is deliberate: EF navigation expansion assumes its own LINQ grammar and expects navigation expansion nodes. Custom query nodes are not passed directly into that stage. This spike does not replace EF query compilation, parameter extraction, caching, navigation expansion or materialization. Removing the bridge would require integrating with those stages. The remaining reflection in the bridge and metadata-based entity construction is not eliminated by this spike.

Existing public API, E2E cases and SQL documentation remain the compatibility contract.
