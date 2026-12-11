# v2: custom PostgreSQL query roots

Experimental branch. No releases from this branch.

## Pipeline

- Public LINQ API constructs non-reducible generic QueryRootExpression nodes
  (`Syntax/QuerySyntax.cs`). The source and operands are visited explicitly.
  Provider detachment, structural equality, hash codes and mutation identity
  are part of the root contract.
- EF extracts parameters normally; the preprocessor recursively prepares each
  root's source in dependency order. DML builds an ordinary Select projection
  with the existing closed generic builder, then composes EF preprocessing.
- Prepared roots are opaque to the outer navigation expansion. They are opened
  by the relational visitor via Accept, not MethodInfo dispatch.
- The relational visitor composes existing EF SELECT boundaries and shapers.
  The final SQL AST retains distinct INSERT, UPDATE and DELETE returning nodes.

There is no Reduce -> MethodCallExpression -> normalization bridge for query
operators. CteMarker and DML query-level markers are removed. The remaining
scalar DmlMarkers.Value marker carries RETURNING values through EF projection
binding and optimizers. The projection still uses an ordinary Queryable.Select
so navigation expansion and projection binding are reused together.

Limitations to investigate: isolated preprocessing of custom roots changes
navigation expansion boundaries; only the existing supported query shapes
are intended. Navigation access across roots, correlated custom roots,
Include, split queries, query-wide tracking/filter options and EF's native
query precompilation need dedicated validation. QueryRootExpression itself
uses MakeGenericType in EF, outside our code.
