# Real Layout CPS Scan

Historical: `--scan` was deleted with the untyped front-end (2026-11-02).

Command:

```bash
dotnet run --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- \
  --scan \
  engine/MutableDom.fs \
  engine/Style.fs \
  engine/CssParser.fs \
  engine/Cascade.fs \
  engine/IncrementalLayout.fs
```

Result summary from this branch:

| File | Main unsupported expression cases |
| --- | --- |
| `MutableDom.fs` | `Cons`, `Some`, `Empty`, record fields, mutable field sets, `Match`, tuples, lambdas, list/array literals, `ForEach`, records |
| `Style.fs` | `Some`, lists, record fields, records, `Match` |
| `CssParser.fs` | lists, tuples, options, `Match`, mutable field sets, indexed gets, `While`, records/lambdas |
| `Cascade.fs` | lists, options, tuples, record fields, `Match`, mutable field sets, indexed gets, records, lambdas, loops |
| `IncrementalLayout.fs` | options, lists, record fields, `Match`, tuples, lambdas, mutable field sets, records, indexed gets/sets, loops |

Implication: compiling the real browser document/layout path requires real F# representation lowering, not a special renderer subset. The first representation targets are records, DUs/pattern matching, options/lists, mutable fields, and collection helpers.
