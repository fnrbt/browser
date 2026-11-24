# CPS Optimization Tracker

Date: 2026-06-16

**JS baseline compiler cost (`a14566b575`):** [paired source-to-native measurements and remaining gap](../../docs/COMPILER-STACK-SAFETY-PLAN.md#js-baseline-cost-after-removing-the-enlarged-compiler-stack). These timings exclude page execution and are not CPS or FCS speedups.

This is the live optimization dashboard. Landed, default-on passes with tests are
baseline; keep their details in code, tests, and git history. Stage placement,
representation invariants, and pinned ABI rules live in
`CPS-OPTIMIZATION-STAGES.md`. Functional CPS/join-point research and
representation findings live in `FUNCTIONAL-CPS-OPTIMIZATION-TRACKER.md`.

## Current Yardstick

Refresh note, 2026-06-26: the current tree fixes the CSS declaration-loss
regression recorded in `92fb3757`. The bug was in lambda-lifted direct-call
padding: missing non-`this` F# unit-pattern arguments were padded with JS
`undefined` (`3`) instead of raw F# unit (`0`), so an extracted local selector
helper returned `None` before consuming `[attr="value"]`. The fix is in
`CoreToCFG` call padding, not in the CSS parser hot path. Current one-iteration
F#-compiled probes match managed checksums: `css-small` shape `7`, full CSS shape
`1868`, and full CSS normal declaration count `1042`.

Correctness follow-up, 2026-06-29: radial/conic component-value CSS coverage
exposed several general F# lowering bugs rather than parser-specific issues.
The fixes deliberately avoid source-name or benchmark special cases: collection
conversion detection no longer lets bare `ofList` mean `Array.ofList`;
`Map.map`/`Map.fold` recognition no longer treats any bare `map`/`fold` as map
semantics unless the source is map-shaped; function application treats
`TypeApp` wrappers as transparent; and `Array.toList` now produces a real F#
cons list instead of an incomplete `ArrayBackedListValue` view whose consumers
did not all implement list semantics. A generic top-level
`Map<string, byte*byte*byte*byte>` probe and a generic `array |> Array.toList`
pipe probe were added to lock this down. The old RGBA-specific literal string
map backend hook was removed; literal string map lookup now stays on the
generic generated comparison path. Focused F# checks now match .NET:
`stringByteTupleMapTryFindBench 12` = `69851211`,
`arrayToListPipeBench 10` = `10240`,
`htmlLayoutCssDirectParsedComponentValueRadialGradientBench 10000` =
`522332825290000`, and radial+conic combined =
`5441348615120000`. Compile cost is still visible: the generated
`namedColors` literal-map helper alone often costs about 0.5s in CPS and should
be replaced by a principled constant-data representation, not a color-shaped
special case.

Semantic-boundary follow-up, 2026-06-30: typed F# scalar integer comparisons now
enter HighLang as explicit `FSharpOp(FSharpIntCompare(width, unsigned, cmp))`
nodes instead of immediately becoming generic `ICmp`/`ICmpU` machine ops at the
frontend boundary. This is a first step, not the final architecture: `HLToCore`
still expands the node to Core today, and the frontend still has some legacy
name-based mapping that should be replaced with typed operation identity from
the F# source/type layer. The invariant is now clear: no compiler pass should
make a node mean one thing when it came from JavaScript and another when it came
from F#; source-language semantics need explicit IR nodes or metadata. Focused
check: `--check-fsharp-signedness` passes, and
`localQualifiedMaxFoldBench 10` matches managed .NET checksum `102633`
(`lowerMs=1278`, `compileMs=43.661`, run `0.449ms` after a stale-snapshot
runtime rebuild).

HighLang builtin-semantics follow-up, 2026-07-04: the legacy
`HighLang.Builtin` node has been removed. HighLang builtin-like operations now
enter through `SemanticBuiltin(domain, operation, args, resultShape)`, so a raw
name can no longer mean different things for F#, JavaScript, runtime, or
machine semantics inside shared HighLang cleanup. The test-only legacy builtin
normalizer/classifier was removed with the node; lower IR legacy builtin nodes
remain only as staged cleanup/boundary-rejection coverage. Verification:
`dotnet build test-cps/Test.fsproj --no-restore -v:minimal`,
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -v:minimal`,
`dotnet run --no-build --project test-cps/Test.fsproj`, and F# boundary checks
`--check-fsharp-frontend-boundary`, `--check-fsharp-condition-semantics`,
`--check-fsharp-member-calls`, and `--check-fsharp-collection-dispatch`.

Scalar-operator identity follow-up, 2026-06-30: the comparison path now uses
the same FSharp.Core operator gate as `min`/`max`/`compare`, including canonical
local/value shadow checks, before producing `FSharpIntCompare`. This closes the
specific cheat where a same-named local `op_LessThan` could mean scalar compare
solely because its final identifier matched the compiler-generated operator
name. New focused check: `--check-fsharp-scalar-operators` verifies real `<`
lowers to `FSharpIntCompare` while a local `op_LessThan` stays an ordinary F#
call. Existing `--check-fsharp-signedness` still passes, and
`localQualifiedMaxFoldBench 10` still matches managed checksum `102633`
(`lowerMs=1089`, `compileMs=282.041`, `18,853.70/s`) with a restored runtime
snapshot.

Integer arithmetic semantic-node follow-up, 2026-06-30: F# integer binary
arithmetic now enters HighLang as
`FSharpOp(FSharpIntBinary(width, unsigned, op))`, using a closed F# integer
binary-op enum instead of embedding raw machine `Op` variants. `HLToCore` still
expands this to `IAdd`/`IDiv`/`IDivU` and so on, but the semantic boundary is no
longer lost at HighLang. Arithmetic operator dispatch now also uses the
resolved FSharp.Core operator gate; a local `op_Addition` is no longer enough to
trigger numeric lowering. `--check-fsharp-scalar-operators` now covers real and
shadowed `<` and `+`; `--check-fsharp-signedness` asserts unsigned
division/remainder and large-address addition through `FSharpIntBinary`. The
`localQualifiedMaxFoldBench 10` parity smoke still matches managed checksum
`102633` (`lowerMs=1085`, `compileMs=37.265`, `20,995.17/s`) after a
stale-snapshot runtime rebuild.

Bitwise/shift semantic-node follow-up, 2026-06-30: F# bitwise operators and
integer shifts now use the same `FSharpIntBinary` node family and the same
resolved FSharp.Core operator gate. `op_BitwiseAnd`, `op_BitwiseOr`,
`op_ExclusiveOr`, `op_LeftShift`, and `op_RightShift` final names are no longer
enough proof by themselves; shadowing by a local value keeps the expression as
an ordinary F# call. `--check-fsharp-scalar-operators` now covers real and
shadowed `&&&` and `<<<` in addition to `<` and `+`.

Pipe-operator identity follow-up, 2026-06-30: pipe lowering, pipe return-shape
inference, and piped collection function observation now use the same
shadow-aware FSharp.Core operator identity gate as scalar operators. Bare or
local-shadowed `op_PipeRight`, `op_PipeLeft`, `op_PipeRight2`, and
`op_PipeLeft2` no longer get treated as pipe syntax solely because the final
identifier matches. `--check-fsharp-scalar-operators` now covers real `|>`,
`<|`, `||>`, and `<||` forms plus local shadowed `op_Pipe*` calls. Verification:
build, `--check-fsharp-scalar-operators`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-char-predicates`, `--check-fsharp-member-calls`,
`--check-fsharp-native-abi`, `--check-fsharp-lanes`, and
`arrayToListPipeBench 10` checksum `10240`.

Default-of identity follow-up, 2026-06-30: TypeApp and application lowering for
`defaultof` now require resolved FSharp.Core/Unchecked identity instead of
accepting arbitrary `.Unchecked.defaultof` suffixes or the raw bare name after it
has resolved to a local binding. A top-level local `defaultof<'T>` and nested
`Local.Unchecked.defaultof<'T>` now remain ordinary F# references/calls, while
real `defaultof<int>` and `Unchecked.defaultof<int>` still lower to typed default
values. Verification: build, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-char-predicates`, `--check-fsharp-native-abi`,
`--check-fsharp-lanes`, `.Unchecked.defaultof` suffix scan, and
`defaultOfBench 10` checksum `469`.

Core helper identity follow-up, 2026-06-30: direct and piped lowering for
`box`, `seq`, and `Seq.cast` no longer dispatches from the final identifier
alone. `box` and `seq` now require resolved FSharp.Core operator identity, while
`cast` requires exact `Seq.cast` / canonical `SeqModule.Cast`. Local functions
named `box`, `seq`, or `cast` remain ordinary F# calls/references, including
when they appear under a shadowed pipe operator. Verification: build,
`--check-fsharp-scalar-operators`, `--check-fsharp-member-calls`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-char-predicates`,
`--check-fsharp-native-abi`, `--check-fsharp-lanes`, core-helper final-name
scan, and `boxOptionCastBench 10` checksum `310`.

Lock helper identity follow-up, 2026-06-30: `lock` argument lowering and direct
application lowering now use the same resolved FSharp.Core operator identity
gate as other core helpers instead of dispatching from the final name alone. The
member-call regression defines a local `lock` and verifies that it remains an
ordinary F# call, including its lambda argument; the positive path is still the
resolved FSharp.Core helper identity. Verification: build,
`--check-fsharp-member-calls`, `--check-fsharp-scalar-operators`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-char-predicates`,
`--check-fsharp-union-constructors`, and the text engine mini smoke checksum
`0`.

Enum helper identity follow-up, 2026-06-30: direct lowering for the FSharp.Core
`enum` conversion now requires resolved FSharp.Core operator identity instead of
accepting any final-name `enum` call. The member-call regression defines a local
`enum` and verifies it remains an ordinary F# call; the positive path is still
the resolved FSharp.Core helper identity. Verification: build,
`--check-fsharp-member-calls`, `--check-fsharp-scalar-operators`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-char-predicates`,
`--check-fsharp-union-constructors`, and the text engine mini smoke checksum
`0`.

Print/failure helper identity follow-up, 2026-06-30: the direct no-op lowering
for `printfn`, `eprintfn`, `failwith`, and `failwithf` now requires resolved
FSharp.Core helper identity instead of accepting those final names for arbitrary
source functions. The member-call regression defines local shadows for all four
names and verifies they remain ordinary F# calls. Verification: build,
`--check-fsharp-member-calls`, `--check-fsharp-scalar-operators`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-char-predicates`,
`--check-fsharp-union-constructors`, and the text engine mini smoke checksum
`0`.

Sprintf helper identity follow-up, 2026-06-30: the direct simple-literal
`sprintf` lowering now requires resolved FSharp.Core helper identity instead of
accepting any final-name `sprintf` call. The member-call regression defines a
local `sprintf` and verifies it remains an ordinary F# call; the positive path
continues to use the existing literal-format lowering for real FSharp.Core
`sprintf`. Verification: build, `--check-fsharp-member-calls`,
`--check-fsharp-scalar-operators`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-char-predicates`, `--check-fsharp-union-constructors`, and the
text engine mini smoke checksum `0`.

Parser helper `check` identity follow-up, 2026-06-30: `check` now uses the same
exact `ParserCombinators.*` / `Browser.ParserCombinators.*` gate as `atEnd`,
`peek`, and `advance` instead of dispatching from the final name alone. The
char/parser-helper regression covers `Local.ParserCombinators.check` as an
ordinary F# call alongside the existing local parser helper shadows.
Verification: build, `--check-fsharp-char-predicates`,
`--check-fsharp-member-calls`, `--check-fsharp-scalar-operators`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-union-constructors`, and
the text engine mini smoke checksum `0`.

List operator identity follow-up, 2026-06-30: direct lowering for
compiler-named `op_ColonColon` and `op_Append` now requires resolved
FSharp.Core operator identity instead of accepting those final names for
arbitrary source functions. The scalar-operator regression defines local
shadows for both names and verifies they remain ordinary F# calls.
Verification: build, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-char-predicates`, `--check-fsharp-union-constructors`, and the
text engine mini smoke checksum `0`.

Float-math identity follow-up, 2026-06-30: bare `sin`, `cos`, `tan`, `asin`,
`acos`, `atan`, `atan2`, `log`, `log10`, and `exp` now lower only through the
resolved FSharp.Core helper gate, while `System.Math` forms such as `Log2` and
`Cbrt` lower only through the exact static-library gate. This removes the old
"known final name and not locally bound" fallback; in particular, bare `log2`
and `cbrt` are not FSharp.Core functions and no longer inherit math semantics
by name. The scalar-operator regression covers real FSharp.Core `sin`/`atan2`,
real qualified `System.Math.Log2`/`Cbrt`, and local shadows for `sin`,
`atan2`, `log2`, and `cbrt`. Verification: build,
`--check-fsharp-scalar-operators`, `--check-fsharp-float-ops`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-char-predicates`, `--check-fsharp-union-constructors`, and the
text engine mini smoke checksum `0`.

List/Seq module identity follow-up, 2026-06-30: direct `List.*`/`Seq.*`
lowering paths no longer call raw qualified-name predicates. Return-shape
inference, extra-argument lowering, direct application lowering, and partial
application now use a shared shadow-aware `List`/`Seq` module gate. The old dead
bare-final-name helper was removed at the same time. The collection-dispatch
regression now defines exact local modules named `List` and `Seq` and verifies
their `append`, `concat`, `truncate`, `collect`, `indexed`, `partition`, and
`tryItem` calls remain ordinary F# calls instead of private collection
semantics. Verification: build, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-member-calls`,
`--check-fsharp-char-predicates`, `--check-fsharp-union-constructors`, and the
text engine mini smoke checksum `0`.

Bare collection-name follow-up, 2026-06-30: the generic collection-operation
gate no longer accepts a bare final name such as `map`, `collect`, `concat`,
`min`, `max`, or `sum` as FSharp.Core collection identity. Collection lowering
now requires `List`/`Array`/`Seq` module identity or another explicit operator
gate; opened local modules named `List` or `Seq` therefore remain ordinary F#
calls even when the syntax is bare after `open`. The collection-dispatch
regression covers opened local `List.concat`, `List.truncate`, `List.collect`,
`Seq.concat`, and `Seq.truncate` and verifies they do not acquire private
collection shapes. Verification: build, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-member-calls`,
`--check-fsharp-char-predicates`, `--check-fsharp-union-constructors`, and the
text engine mini smoke checksum `0`.

F#/JS sequential-shape follow-up, 2026-06-30: FSharp.Core collection lowering no
longer reuses the broad JS/runtime `isArrayLikeShape` predicate. A separate
`isFSharpSequentialShape` predicate now covers typed F# arrays and current
F# dynamic-vector collection debt, while explicitly excluding `JsArrayValue`.
This prevents `sum`, `sumBy`, `averageBy`, and collection `filter` from using a
JS array shape as proof of FSharp.Core collection semantics. The
collection-dispatch regression directly asserts that `ArrayValue` and
`ResizeArrayValue` count as F# sequential shapes but `JsArrayValue` does not.
Verification: build, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-member-calls`,
`--check-fsharp-char-predicates`, `--check-fsharp-union-constructors`, and the
text engine mini smoke checksum `0`.

Numeric parse identity follow-up, 2026-06-30: `TryParse` and `Parse` lowering no
longer classifies numeric semantics from final member name plus `Double`/`Single`
substring tests. Return-shape inference, direct application lowering, and the
TryParse match fast path now require exact supported BCL identities such as
`System.Int32.TryParse`, `System.Double.TryParse`, `System.Int32.Parse`, and
`System.Double.Parse`, carrying an explicit integer/float parse kind. The same
regression exposed a broader alias bug: top-level alias construction and
qualified shadow detection no longer treat arbitrary suffixes of local bindings
as visible names. `System.Int32.TryParse` no longer resolves to
`Local.System.Int32.TryParse`, while `Local.System.Int32.TryParse` remains
addressable by its real local path. Verification: build,
`--check-fsharp-member-calls`, `--check-fsharp-scalar-operators`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-char-predicates`,
`--check-fsharp-native-abi`, `--check-fsharp-lanes`, alias/shadow/parse scan,
and `htmlLayoutDoubleTryParse360Bench 10` checksum `46000`.

Naming follow-up, 2026-06-30: current semantic self-checks now use F# names
instead of parser-service/tool names: `--check-fsharp-signedness`,
`--check-fsharp-equality`, `--check-fsharp-map-ops`,
`--check-fsharp-float-ops`, `--check-fsharp-lanes`,
`--check-fsharp-member-calls`, `--check-fsharp-union-constructors`,
`--check-fsharp-collection-dispatch`, and
`--check-fsharp-scalar-operators`. Follow-up renamed internal compiler
helper/profiler names, benchmark source modules/files, generated Unicode
builtins, DOM bridge symbols, and frontend environment variables to
`FSharp`/`fsharp_*`/`JS_FSHARP_*`. The harness is now
`FSharpLayoutCompiler`, and the old `--*-fcs-*` CLI spellings were removed
rather than kept as compatibility aliases. `textEngineUnicodePublicApiProbeBench
3` through `--benchmark-fsharp-layout-entry-many` still matches the managed
checksum `-1976603854685247008`. The remaining old-acronym text in active paths
is the experiment directory name, not the semantic IR contract.

Char-predicate boundary follow-up, 2026-06-30: parser-local lowercase helpers
such as `isDigit`, `isHexDigit`, `isIdentStart`, `isIdentChar`, and
`isAttrNameChar` no longer lower by final name or parser source-shape evidence
by default. The old benchmark experiment path has since been removed rather
than retained as an env-gated alternate semantics. Qualified static
`System.Char` predicates still lower through the existing typed member gate. New
focused check:
`--check-fsharp-char-predicates` verifies a local parser-shaped `isDigit` and
`isIdentStart` remain ordinary F# calls while `System.Char.IsDigit` still uses
the F# char builtin path. Small tokenizer smokes still match managed checksums:
HTML small tokenize `31`, CSS small tokenize `88`.

Alias/invalidArg boundary follow-up, 2026-06-30: function alias resolution no
longer lets a local final-name binding capture explicitly qualified calls. The
old resolver returned the local `lastName` before considering whether the
source path was qualified, so a local `invalidArg` could steal
`Microsoft.FSharp.Core.Operators.invalidArg`. Qualified paths now resolve only
through qualified suffixes, while bare calls still use the local shadowing rule.
`invalidArg` lowering also uses the FSharp.Core function gate instead of a
direct `not Locals.Contains` test. `--check-fsharp-member-calls` now covers a
local `invalidArg` ordinary call and a qualified FSharp.Core `invalidArg` throw;
`--check-fsharp-scalar-operators`, `--check-fsharp-collection-dispatch`, and a
CSS tokenizer smoke checksum `22705` still pass.

Naming cleanup addendum, 2026-06-30: active F# compiler source no longer embeds
the old compiler-service-style name in artifact magic bytes or default
document-world SVG output paths. The writer and `LayoutRunner` reader now share
the `FSHRND3` artifact tag. Focused grep over `FSharpLayoutCompiler`,
`LayoutRunner`, runtime, and benchmark source is clean for old source-level
`Fcs`/`FCS`/`fcs` spellings, aside from the existing directory name outside the
semantic source contract.

Array-create identity follow-up, 2026-06-30: `Array.create` and
`Array2D.create` lowering no longer accepts syntactic `funcIdentTexts =
["Array"; "create"]` / `["Array2D"; "create"]` evidence. The lowering and
Array2D return-shape inference now use a qualified/canonical F# array-module
gate, and local modules named `Array` or `Array2D` with a `create` function stay
ordinary F# calls. `--check-fsharp-collection-dispatch` now covers those local
module shadows plus real `Array.create` and `Array2D.create`; member, scalar,
and char-predicate checks still pass, and the CSS tokenizer smoke still matches
checksum `22705`.

KeyValue pattern boundary follow-up, 2026-06-30: pattern parsing now preserves
`KeyValue` as a source union pattern instead of rewriting it to a tuple during
parse. Pattern-env inference and pattern lowering only use the standard
`KeyValue` tuple behavior when no known source union case matches the pattern,
so a user-defined union case named `KeyValue` keeps source union tag semantics.
`--check-fsharp-union-constructors` now covers both construction and matching
for a shadow `KeyValue` union case; collection dispatch still passes, so the
standard active-pattern path remains available.

String-module identity follow-up, 2026-06-30: `String.concat` and
`String.filter` no longer lower through direct name predicates. They now use an
explicit FSharp.Core string-module gate, and the shared F# library-function gate
rejects qualified local shadows as well as bare local shadows. The collection
dispatch regression now includes a local module literally named `String` whose
`concat`/`filter` functions stay ordinary F# calls, while real FSharp.Core
`String.concat`/`String.filter` still lower to string operations. Verification:
`--check-fsharp-collection-dispatch`, `--check-fsharp-member-calls`,
`--check-fsharp-scalar-operators`, `--check-fsharp-union-constructors`, and
`--check-fsharp-char-predicates`.

Collection-empty identity follow-up, 2026-06-30: `Array.empty`, `List.empty`,
`Seq.empty`, and `Map.empty` TypeApp lowering now goes through a shadow-aware
FSharp.Core collection-empty gate instead of direct name recognition. TypeApp
also rejects current-module value shadows before considering the library gate.
The fallback path-value lowerer now tries source aliases before built-in path
constants, so a local `Map.empty` value is not reclassified as the private map
empty value after TypeApp declines the library path. Focused regressions cover
both `Local.Array/List/Seq/Map.empty` and exact local modules named
`Array`/`List`/`Seq`/`Map`; source constant folding is accepted only when the
result remains outside the private collection shapes. Verification:
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-union-constructors`,
`--check-fsharp-char-predicates`, and the text engine mini smoke checksum `0`.

Static helper identity follow-up, 2026-06-30: `HashCode.Combine` no longer
lowers through direct qualified-name predicates in either application lowerer.
It now uses a shared static-library gate that rejects source shadows before
accepting the BCL helper path. The member-call regression now includes a local
module literally named `HashCode` whose `Combine` function remains an ordinary
F# call, while `System.HashCode.Combine` still lowers to the hash-combine
helper. Verification: `--check-fsharp-member-calls`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-union-constructors`, `--check-fsharp-char-predicates`, and the
text engine mini smoke checksum `0`.

BCL static helper identity follow-up, 2026-06-30:
`Environment.GetEnvironmentVariable`, `Stopwatch.GetTimestamp`,
`Stopwatch.StartNew`, `Encoding.ASCII.GetString`, and `WebUtility.HtmlDecode`
now use the same shadow-aware static-library gate instead of direct predicate
matches. `HtmlDecode` return-shape inference also uses that gate, so a local
HTML decode helper does not inherit BCL string semantics by name alone. The
member-call regression now covers exact local modules named `Environment`,
`Diagnostics.Stopwatch`, `System.Text.Encoding.ASCII`, and `Net.WebUtility`;
those calls remain ordinary F# calls while the real BCL helpers still lower
through their typed paths. Verification: `--check-fsharp-member-calls`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-union-constructors`, `--check-fsharp-char-predicates`, and the
text engine mini smoke checksum `0`.

String instance-member identity follow-up, 2026-06-30: return-shape inference
and instance method lowering no longer assign string semantics from final member
names alone for `StartsWith`, `EndsWith`, `Contains`, `Substring`, `IndexOf`,
`Trim`, case conversion, `Replace`, `Split`, `Equals`, or `Append`. These paths
now require a `StringValue` receiver, except collection/indexable receiver
shapes keep their existing collection `Contains`/`IndexOf` behavior and
`StringBuilder.Append` remains tied to `StringBuilderValue`. The member-call
regression now includes a local `LocalStringish` type with same-named members;
those calls remain ordinary F# member calls and do not emit string or array
builtins, while real `text.StartsWith` still lowers through the string member
path. Verification: build, `--check-fsharp-member-calls`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-union-constructors`, `--check-fsharp-char-predicates`, and the
text engine mini smoke checksum `0`.

String static helper identity follow-up, 2026-06-30: `System.String.Join` and
`System.String.Equals` lowering now goes through the shared shadow-aware
static-library gate instead of direct predicate checks at the lowering site. The
member-call regression now covers both `Local.String.Join/Equals` and
`Local.System.String.Join/Equals` shadows, which remain ordinary F# calls, while
qualified `System.String.Join` still lowers through string concatenation and
qualified `System.String.Equals` still lowers to raw boolean equality.
Verification: build, `--check-fsharp-member-calls`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-union-constructors`, `--check-fsharp-char-predicates`, and the
text engine mini smoke checksum `0`.

Char static helper identity follow-up, 2026-06-30: `System.Char` predicates,
case conversion helpers, and `ConvertFromUtf32` now lower through the shared
shadow-aware static-library gate instead of bespoke qualified-name checks.
Return-shape inference for char case conversion and `ConvertFromUtf32` uses the
same gate. Existing regressions cover local `Local.System.Char.ToUpper`,
`ToUpperInvariant`, `ToLower`, `ToLowerInvariant`, `ConvertFromUtf32`, and
`IsDigit` shadows as ordinary F# calls, while qualified `System.Char` helpers
still lower through typed char semantics. Verification: build,
`--check-fsharp-char-predicates`, `--check-fsharp-member-calls`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-union-constructors`, and the text engine mini smoke checksum
`0`.

Object/Math static helper identity follow-up, 2026-06-30:
`System.Object.ReferenceEquals` and `System.Math.Round` now lower through the
shared shadow-aware static-library gate instead of bespoke qualified-name
checks. Existing member-call regressions cover local `Local.System.Object` and
`Local.System.Math` shadows as ordinary F# calls, while the qualified BCL calls
still lower through pointer equality and round semantics. Verification: build,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-char-predicates`,
`--check-fsharp-union-constructors`, and the text engine mini smoke checksum
`0`. Note: this deliberately leaves bare/FSharp.Core unary float functions such
as `sin`/`cos` for a separate source-identity pass.

String null-check identity follow-up, 2026-06-30:
`System.String.IsNullOrEmpty` and `System.String.IsNullOrWhiteSpace` now use the
shared shadow-aware static-library gate in return-shape inference, direct
application lowering, and known-function-value closure creation. Existing
member-call regressions cover `Local.System.String.IsNullOrEmpty` and
`Local.System.String.IsNullOrWhiteSpace` shadows as ordinary F# calls, while the
qualified BCL calls still lower through typed string null/whitespace semantics.
Verification: build, `--check-fsharp-member-calls`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-char-predicates`, `--check-fsharp-union-constructors`, and the
text engine mini smoke checksum `0`.

Scalar function identity follow-up, 2026-06-30: FSharp.Core scalar conversion
and math helpers no longer lower from final-name matches alone. Return-shape
inference and both application lowerers now gate `int`/`int32`, `int64`,
unsigned integer conversions, `byte`, `char`, `float`/`double`/`single`,
`string`, `abs`, `sqrt`, `round`, `floor`, and `ceil` through the same
shadow-aware FSharp.Core function identity check used by `id`/`ignore`/`fst`/
`snd`. The scalar regression now defines local functions with those names and
verifies they remain ordinary F# calls, while real FSharp.Core calls still lower
to typed scalar shapes. Verification: `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-char-predicates`, and CSS tokenizer checksum `22705`.

Map.map identity follow-up, 2026-06-30: `Map.map` was the remaining Map
operation with direct `isMapOp "map"` checks in return-shape inference,
function-argument observation, and both application lowerers. Those sites now
use the same shadow-aware `shouldLowerFSharpMapOp`/`shouldInferMapOp` gate as
`Map.tryFind`, `Map.find`, `Map.add`, and friends. The collection-dispatch
regression now defines a local `map` over `Map<string,int>` and verifies it
stays an ordinary F# call, while real `Map.map` still lowers to the private map
representation. Verification: `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-member-calls`,
`--check-fsharp-char-predicates`, and CSS tokenizer checksum `22705`.

Map.isEmpty identity follow-up, 2026-06-30: `Map.isEmpty` no longer uses direct
`isMapOp "isEmpty"` checks in the application lowerers. The map path now goes
through `shouldLowerMapOp "isEmpty"` everywhere, so a local `isEmpty` function
over `Map<string,int>` remains ordinary F# code while qualified `Map.isEmpty`
still lowers to the private map/list emptiness test. Verification:
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Map.fold identity follow-up, 2026-06-30: the remaining direct
`isMapOp "fold"` checks in the application lowerers now go through
`shouldLowerMapOp "fold"`, matching the shadow-aware map gate used by the other
Map operations. The collection-dispatch regression now defines a local `fold`
over `Map<string,int>` and verifies it stays an ordinary F# call, while
qualified `Map.fold` still lowers to an integer accumulator result. Verification:
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Collection min/max/sum identity follow-up, 2026-06-30: collection `min`,
`max`, `sum`, `sumBy`, and related return-shape inference no longer use
list/array-shaped operands as enough proof that a bare final identifier is a
collection operation. Return-shape inference, fallback application lowering, and
the second application lowerer now require resolved collection identity before
using list/array min/max/sum semantics; scalar FSharp.Core `min`/`max` remains
on the scalar operator path. The collection-dispatch regression now covers local
`min`, `max`, `sum`, and `sumBy` functions over list-shaped arguments plus
qualified `List.*` and `Array.*` positives. Verification:
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Static helper identity follow-up, 2026-06-30: static .NET/helper lowering no
longer accepts bare final identifiers as proof of library semantics.
`System.Char.*`, `Regex.Match`, `Regex.IsMatch`, `Regex.Escape`,
`System.Math.Round`, `Double.IsNaN`, `Double.IsInfinity`,
`System.Object.ReferenceEquals`, `Array.blit`, and `System.Array.Copy` require
qualified or canonical static-member identity. Local functions named `Match`,
`IsMatch`, `Escape`, `blit`, `Copy`, `Round`, `IsNaN`, `IsInfinity`, or
`ReferenceEquals` now remain ordinary F# calls. `--check-fsharp-member-calls`
covers those local shadows and still verifies qualified regex, math/object,
float, and array-copy calls take the semantic lowering paths.

Static member identity addendum, 2026-06-30: `System.Char.*`,
`System.Math.*`, and `System.Object.ReferenceEquals` dispatch no longer accepts
arbitrary suffix paths such as `Local.System.Char.IsDigit`,
`Local.System.Math.Round`, or `Local.System.Object.ReferenceEquals`. The gate is
now exact public BCL identity only (`System.*`, plus the short aliases already
produced by the F# frontend). `Char.IsHighSurrogate` and `Char.IsLowSurrogate`
also moved off final-name-only dispatch and now use the same static-char gate.
`--check-fsharp-member-calls` covers nested `Local.System.Math/Object` shadows;
`--check-fsharp-char-predicates` covers nested `Local.System.Char` shadows and
qualified `System.Char` positives. Verification: build,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`,
`--check-fsharp-native-abi`, `--check-fsharp-lanes`,
`--check-fsharp-scalar-operators`, and `--check-fsharp-collection-dispatch`.

FSharp.Core module identity addendum, 2026-06-30: collection/string/option
module gates no longer accept arbitrary suffix paths such as
`Local.ListModule.Map`, `Local.ArrayModule.OfList`, `Local.MapModule.Find`,
`Local.SetModule.Contains`, `Local.OptionModule.DefaultValue`, or
`Local.StringModule.Concat`. Public aliases such as `List.map` / `Map.find`
remain valid, and canonical FSharp.Core identities are exact
`Microsoft.FSharp.Collections.*Module.<Member>` or
`Microsoft.FSharp.Core.*Module.<Member>` names. The same cleanup removed the
arbitrary `.Operators.<op>` suffix fallback for scalar FSharp.Core functions and
operators. `--check-fsharp-collection-dispatch` now includes fake
`Local.*Module.*` shadows with uppercase member names to exercise the old suffix
shape directly. Verification: build, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-member-calls`,
`--check-fsharp-char-predicates`, `--check-fsharp-native-abi`,
`--check-fsharp-lanes`, and a one-iteration `tokenizeCssBench` F# CPS smoke
over `engine/Engine.fsproj` plus `FSharpCssRealParserBench.fs`.

Float predicate identity addendum, 2026-06-30: `Double.IsNaN`,
`Single.IsNaN`, `Double.IsInfinity`, and `Single.IsInfinity` no longer accept
arbitrary suffix paths such as `Local.System.Double.IsNaN` or
`Local.System.Single.IsInfinity`. The predicate gate now uses the shared
shadow-aware static-library check and accepts exact public BCL identities only
(`System.Double.*`, `System.Single.*`, and the short `Double.*` / `Single.*`
aliases produced by the F# frontend). The member-call regression covers nested
`Local.System.Double` / `Local.System.Single` shadows plus real `System.Double`
positives. Verification: build, `--check-fsharp-member-calls`,
`--check-fsharp-scalar-operators`, `--check-fsharp-char-predicates`,
`--check-fsharp-union-constructors`, `--check-fsharp-collection-dispatch`, and
the text engine mini smoke checksum `0`.

Parser helper identity addendum, 2026-06-30: the implementation now matches the
previously documented invariant for parser helper lowering. `atEnd`, `peek`,
and `advance` lower through parser-combinator helper semantics only for exact
`ParserCombinators.<member>` or `Browser.ParserCombinators.<member>` identities;
arbitrary suffix paths such as `Local.ParserCombinators.atEnd` no longer match.
`--check-fsharp-char-predicates` now covers local `Local.ParserCombinators`
shadows for all three helpers, and a real `tokenizeCssBench` F# CPS smoke over
`engine/Engine.fsproj` plus `FSharpCssRealParserBench.fs` still compiles and
runs. Verification: build, `--check-fsharp-char-predicates`,
`--check-fsharp-member-calls`, `--check-fsharp-scalar-operators`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-native-abi`, and
`--check-fsharp-lanes`.

Unicode UCD identity addendum, 2026-06-30: Unicode database helper lowering now
requires exact `Unicode.Ucd.<member>` identity. Local shadows such as
`Local.Unicode.Ucd.canonicalCombiningClass` and
`Local.Unicode.Ucd.canonicalCompose` stay ordinary F# calls instead of becoming
runtime UCD builtins. `--check-fsharp-unicode-ucd` covers both scalar and
`ValueOption` returns through `canonicalCombiningClass` and `canonicalCompose`;
`textEngineUnicodePublicApiProbeBench` still matches managed .NET checksum
`-1976603854685247008`. Verification: build,
`--check-fsharp-unicode-ucd`, `--check-fsharp-member-calls`,
`--check-fsharp-char-predicates`, `--check-fsharp-scalar-operators`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-native-abi`,
`--check-fsharp-lanes`, Unicode suffix scan, and old compiler-name source scan.

Set operator identity follow-up, 2026-06-30: `Set.union` dispatch no longer
uses a bare final-name `union` fallback. It lowers through the private set/list
representation only when the raw or canonical callable name is qualified as F#
Set union (`Set.union` or `SetModule.Union`). `--check-fsharp-collection-dispatch`
now covers both sides: a local function named `union` over list-shaped
arguments must not become list append, while qualified `Set.union` still lowers
through the set/list union path. The central generated-local prefix used by the
F# lowering harness was also changed from `__fcs_*` to `__fsharp_*`; current
source identifiers use F# naming rather than parser-service/tool naming.

Set module identity addendum, 2026-06-30: Set operation dispatch now uses a
shared `isSetOp`/`shouldLowerFSharpSetOp` gate for `Set.add`, `Set.union`, and
`Set.contains`. The gate no longer treats arbitrary source paths ending in
`.Set.<op>` as F# Set semantics; exact source `Set.<op>` and canonical
`SetModule.<Op>` remain accepted. This prevents user modules such as
`Local.Set.contains` from being lowered as private list-backed Set operations.
The collection-dispatch regression now covers `Local.Set.contains`,
`Local.Set.add`, and `Local.Set.union` local shadows plus real `Set.contains`,
`Set.add`, and `Set.union`. Verification: `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-member-calls`,
`--check-fsharp-char-predicates`, and CSS tokenizer checksum `22705`.

Map module identity addendum, 2026-06-30: Map operation dispatch now mirrors the
Set rule. `isMapOp` no longer treats arbitrary source paths ending in
`.Map.<op>` as F# Map semantics; exact source `Map.<op>` and canonical
`MapModule.<Op>` remain accepted. The collection-dispatch regression now covers
`Local.Map.tryFind`, `Local.Map.find`, `Local.Map.containsKey`,
`Local.Map.remove`, `Local.Map.add`, `Local.Map.change`, `Local.Map.map`,
`Local.Map.isEmpty`, and `Local.Map.fold` local shadows, while the existing real
`Map.*` positives still lower through private map semantics. Verification:
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Map/Set conversion identity addendum, 2026-06-30: `Map.ofList`,
`Set.ofList`, and typed `Map.empty` no longer accept arbitrary source paths
ending in `.Map.ofList`, `.Set.ofList`, or `.Map.empty` as proof of F# library
semantics. Exact public aliases (`Map.ofList`, `Set.ofList`, `Map.empty`) and
canonical module names such as `MapModule.OfList`/`SetModule.OfList` remain the
accepted boundary. The collection-dispatch regression now covers
`Local.Map.ofList`, `Local.Map.empty<string,int>`, and `Local.Set.ofList` local
shadow modules in addition to the previous operation shadows. Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Empty collection identity addendum, 2026-06-30: typed `Array.empty`,
`List.empty`, and `Seq.empty` no longer accept arbitrary source paths ending in
`.Array.empty`, `.List.empty`, or `.Seq.empty` as F# collection semantics.
`TypeApp` lowering and the zero-argument `Array.empty` application path now use
one exact FSharp.Core empty-value predicate: public aliases, exact
`Microsoft.FSharp.Collections.*.empty`, and exact `*Module.Empty` names are
accepted; local module paths such as `Local.Array.empty`, `Local.List.empty`,
and `Local.Seq.empty` stay ordinary references. The collection-dispatch
regression covers those three local shadows plus real `Array.empty<int>`,
`List.empty<int>`, and `Seq.empty<int>`. Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Array.zeroCreate identity addendum, 2026-06-30: `Array.zeroCreate` no longer
uses a direct `.Array.zeroCreate` suffix check in application lowering. It now
goes through the same F# array-module identity gate as `Array.create`, accepting
the exact public alias and canonical `ArrayModule.ZeroCreate` spelling while
leaving local module paths such as `Array.zeroCreate` in a user-defined module
as ordinary F# calls. The collection-dispatch regression covers local
`Array.zeroCreate<int>` shadowing and real `Array.zeroCreate<int> 3`.
Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Array.init identity addendum, 2026-06-30: `Array.init` no longer uses direct
`.Array.init` suffix checks in either return-shape inference or application
lowering. Both sites now go through the F# array-module identity gate, so local
modules named `Array` with an `init` function stay ordinary F# calls while exact
`Array.init` and canonical `ArrayModule.Init` keep array initialization
semantics. The collection-dispatch regression covers local `Array.init<int>` and
real `Array.init 3 (fun value -> value + 1)`. Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Array.copy identity addendum, 2026-06-30: `Array.copy` no longer uses a direct
`.Array.copy` suffix check in application lowering. It now goes through the F#
array-module identity gate, so a local module named `Array` with a `copy`
function stays an ordinary F# call while exact `Array.copy` and canonical
`ArrayModule.Copy` keep array-copy semantics. The collection-dispatch regression
covers local `Array.copy` shadowing and real `Array.copy` over an `int array`.
Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Array.append identity addendum, 2026-06-30: `Array.append` no longer uses a
direct `.Array.append` suffix check in application lowering. It now goes
through the F# array-module identity gate, so a local module named `Array` with
an `append` function stays an ordinary F# call while exact `Array.append` and
canonical `ArrayModule.Append` keep array append semantics. The
collection-dispatch regression covers local `Array.append` shadowing and real
`Array.append` over two `int array` inputs. Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Array.sub identity addendum, 2026-06-30: `Array.sub` no longer uses a direct
`.Array.sub` suffix check in application lowering. It now goes through the F#
array-module identity gate, so a local module named `Array` with a `sub`
function stays an ordinary F# call while exact `Array.sub` and canonical
`ArrayModule.Sub` keep array slicing semantics. The collection-dispatch
regression covers local `Array.sub` shadowing and real `Array.sub` over an
`int array`. Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

List.singleton identity addendum, 2026-06-30: `List.singleton` no longer uses
direct `.List.singleton` suffix checks in the fallback or normal application
lowerers. Both sites now use a narrow F# list-module identity gate accepting
exact `List.singleton` and canonical `ListModule.Singleton`, while local module
paths such as `Local.List.singleton` remain ordinary F# calls. The
collection-dispatch regression covers direct and piped local shadows plus direct
and piped real `List.singleton` calls. Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Collection module identity addendum, 2026-06-30: the shared `List`/`Array`/`Seq`
collection-operation predicates no longer accept arbitrary source paths ending
in `.List.<op>`, `.Array.<op>`, or `.Seq.<op>` as F# library proof. Collection
lowering now accepts exact public aliases such as `List.map`/`Array.map`/`Seq.map`
and canonical module names such as `ListModule.Map`, `ArrayModule.Map`, and
`SeqModule.Map`; user modules such as `Local.List.concat` and `Local.Seq.truncate`
stay ordinary F# calls. The direct `Array.concat` lowering sites now use the
same shadow-aware array-module identity gate, `Seq.toArray` conversion no
longer accepts arbitrary `.Seq.toArray` suffixes, and collection `contains`
selects list lowering from list shape or exact/canonical `List.contains`
identity rather than `.List.contains` suffixes. The collection-dispatch
regression now covers `Array.concat`, `Local.List.concat`,
`Local.List.truncate`, `Local.List.collect`, `Local.Seq.concat`,
`Local.Seq.truncate`, and `Local.Seq.toArray` local module shadows.
Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Option module identity addendum, 2026-06-30: `Option.*` dispatch no longer
accepts arbitrary source paths ending in `.Option.<op>` as F# library semantics.
`Option.map`, `Option.bind`, `Option.defaultValue`, and the other currently
lowered option helpers now require exact public `Option.<op>` aliases or
canonical `OptionModule.<Op>` identities. The collection-dispatch regression
keeps the existing bare local option-function shadows and adds nested
`Local.Option.map`, `Local.Option.defaultValue`, `Local.Option.isSome`, and
`Local.Option.toList` shadows, all of which must remain ordinary F# calls while
qualified real `Option.*` calls still lower to typed option/list/scalar shapes.
Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

String.concat identity addendum, 2026-06-30: `String.concat` no longer accepts
arbitrary source paths ending in `.String.concat` as F# string-concat semantics.
The gate now accepts exact public `String.concat` or canonical
`StringModule.Concat` identity. The collection-dispatch regression keeps the
bare local `concat` shadow and adds a nested `Local.String.concat` shadow, both
of which must remain ordinary F# calls while real `String.concat` still lowers
to a string result. Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Static helper identity addendum, 2026-06-30: environment, stopwatch, and
hash-combine helper lowering no longer accepts arbitrary source paths ending in
`.Environment.GetEnvironmentVariable`, `.Stopwatch.GetTimestamp`,
`.Stopwatch.StartNew`, or `.HashCode.Combine`. The accepted identities are exact
public/BCL forms such as `Environment.GetEnvironmentVariable`,
`System.Diagnostics.Stopwatch.GetTimestamp`, and `System.HashCode.Combine`.
`--check-fsharp-member-calls` now covers nested local module shadows
`Local.Environment.GetEnvironmentVariable`, `Local.Diagnostics.Stopwatch.*`, and
`Local.HashCode.Combine`, while qualified real calls still take the static helper
lowering paths. Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

Array static identity addendum, 2026-06-30: `Array.blit` and `System.Array.Copy`
lowering no longer accepts arbitrary source paths ending in `.Array.blit`,
`.Array.Copy`, or `.System.Array.Copy`. `Array.blit` accepts exact public
`Array.blit` or canonical `ArrayModule.Blit`; `Array.Copy` accepts exact
`Array.Copy`/`System.Array.Copy`, and both now go through the shadow-aware
library gate before emitting the blit lowering. `--check-fsharp-member-calls`
now covers nested `Local.Array.blit` and `Local.Array.Copy` shadows in addition
to bare local shadows and qualified real calls. Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

String static identity addendum, 2026-06-30: `String.Join` and `String.Equals`
lowering no longer accepts arbitrary source paths ending in `.String.Join`,
`.System.String.Join`, `.String.Equals`, or `.System.String.Equals`. These
static helper paths now require exact `String.*` or `System.String.*` identities.
`--check-fsharp-member-calls` now covers nested `Local.String.Join` and
`Local.String.Equals` shadows plus real `System.String.Join` and
`System.String.Equals` positives. The fixture's dummy attribute-operator union
case was renamed away from `Equals` so this check tests string identity rather
than the unrelated same-final-name union ambiguity. Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-char-predicates`, and CSS
tokenizer checksum `22705`.

String constructor identity addendum, 2026-06-30: `System.String(...)` lowering
no longer accepts arbitrary source paths ending in `.System.String`, and bare
`String(...)` no longer lowers through BCL string semantics when the F# source
defines a local type named `String`. The member-call regression now covers both
a top-level local `String` record constructor and nested
`Local.System.String(...)`, while real `System.String(char[])` still produces an
F# string value. Verification: build, `--check-fsharp-member-calls`,
`--check-fsharp-scalar-operators`, `--check-fsharp-char-predicates`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-native-abi`,
`--check-fsharp-lanes`, and `.System.String` suffix scan.

Static helper and parser-library addendum, 2026-06-30: regex, ASCII decode, and
HTML decode lowering no longer accepts arbitrary suffix paths such as
`.Regex.IsMatch`, `.WebUtility.HtmlDecode`, or `.Encoding.ASCII.GetString`.
Regex lowering now uses the shared shadow-aware static-library gate and accepts
exact `System.Text.RegularExpressions.Regex.*` identities only; ASCII decode is
gated to exact `System.Text.Encoding.ASCII.GetString`, and HTML decode to exact
`System.Net.WebUtility.HtmlDecode`. The member-call check now covers nested
local shadows for `Local.Text.RegularExpressions.Regex.*`, same-path local
`System.Text.RegularExpressions.Regex.*` shadows,
`Local.Text.Encoding.ASCII.GetString`, and `Local.Net.WebUtility.HtmlDecode`,
plus fully qualified real positives. The parser smoke then exposed two missing
typed library lowerings and one scalar precedence bug: bare FSharp.Core
`min`/`max` now wins over collection `min`/`max`; `Set.exists`/`Set.forall`
lower through the set/list traversal representation; and `String.filter`
lowers as a typed string traversal instead of leaking `String.filter` as a
closure capture. Verification:
`dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore --no-dependencies`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-char-predicates`, CSS
tokenizer checksum `22705`, and HTML `parseHtmlShapeBench` checksum `10419`.

Native ABI addendum, 2026-06-30: the document-world/native helper lowering no
longer accepts arbitrary paths ending in `Native.*` or bare helper names such as
`store64` / `dwIndexOf`. The ABI gate now requires exact `Native.<helper>`
identity for memory lanes, display-buffer stores, and document-world string/node
helpers. `--check-fsharp-native-abi` covers real `Native.store64` and
`Native.dwIndexOf` positives plus bare and `Local.Native.*` shadows. The
document-world display reader is now bounded by the allocated display-buffer
byte count, so a bad layout result reports a normal smoke failure rather than
crashing the host with an out-of-range `Marshal.ReadInt64`. Current executable
trace status after the guard: `--run-document-world-trace
experiments/fcs-renderer/src/DocumentWorldLayout.fs` reaches JS/F# execution but
fails semantically with `layoutResult=7001`, `cleanTickResult=7001`, and
`jsVerify=0x1`; lower-level dumps still show `writeSlot` lowering to `storeW64`,
`findBetween` lowering through `method_str_indexOf` / substring, and
`parseDocument` lowering document-world node creation and `str_eq` directly.
Verification for this addendum: build, `--check-fsharp-native-abi`,
`--check-fsharp-lanes`, `--check-fsharp-member-calls`, and the bounded
document-world trace failure described above.

Collection conversion identity follow-up, 2026-06-30: `Map.ofList` and
`Set.ofList` no longer accept a bare final identifier `ofList` as enough proof
for map/set semantics. Qualified/canonical library names still lower through
the private representation, including `MapModule.OfList` and `SetModule.OfList`;
local functions named `ofList` stay ordinary F# calls. The
`--check-fsharp-collection-dispatch` regression now covers local `ofList`
shadowing and qualified `Map.ofList`, and `stringByteTupleMapTryFindBench 12`
still matches checksum `69851211`.

Array/list/seq conversion identity follow-up, 2026-06-30: `toArray`, `toList`,
`ofArray`, `ofSeq`, and `toSeq` no longer lower by bare final identifier. The
conversion gates now require qualified or canonical F# library identity for
`List.toArray`/`Array.ofList`, `Seq.toArray`, `Array.toList`/`List.ofArray`/
`List.ofSeq`/`Seq.toList`, and sequence identity conversions. The applied
function path had a separate bug for piped forms: in `array |> Array.toList`,
the guard was checking the tuple-bound final name (`toList`) instead of the full
callable (`Array.toList`), leaving `fsharp_call(Array.toList)` to reach LowIR as
a free variable. That path now uses the resolved full/canonical callable name
and the fallback applied-argument branch has the same conversion cases.
`--check-fsharp-collection-dispatch` now shadows all five local names and checks
qualified `List.toArray`, `Array.toList`, and `Array.toSeq`. Verification:
managed `array-to-list-pipe 10` checksum `10240`; compiled
`arrayToListPipeBench 10` checksum `10240`.

Option operator identity follow-up, 2026-06-30: option module operations no
longer use option-shaped operands as proof that a bare final identifier is an
`Option.*` function. Shape inference, local function-call observation, partial
application lowering, and direct application lowering now use a shared
qualified/canonical option identity gate for `Option.get`, `Option.map`,
`Option.bind`, `Option.defaultValue`, `Option.defaultWith`, `Option.orElse`,
`Option.orElseWith`, `Option.isSome`, `Option.isNone`, `Option.flatten`, and
`Option.toList`. Local functions with those names over `option` values remain
ordinary F# calls. `--check-fsharp-collection-dispatch` covers local shadows and
qualified real `Option.*` calls.

Map/set operator identity follow-up, 2026-06-30: map/set module operations no
longer use private representation shape as proof that a bare final identifier is
`Map.*` or `Set.add`. The old `isMapOpForShape` helper was removed; map
dispatch now checks qualified/canonical `Map.*` identity directly, and `Set.add`
uses an explicit `Set.add` / `SetModule.Add` predicate. This affects return
shape inference, local function-call observation, partial application lowering,
and direct application lowering. `--check-fsharp-collection-dispatch` now covers
local `tryFind`/`find`/`containsKey`/`remove`/`add`/`change` calls over map-shaped
arguments, a local `add` over the list-backed set representation, and qualified
real `Map.*` / `Set.add` calls.

List indexed identity follow-up, 2026-06-30: `List.indexed` no longer lowers
from a bare final identifier plus list-shaped source. Return-shape inference and
both lowering tables now require qualified or canonical `List.indexed` identity.
`--check-fsharp-collection-dispatch` covers a local `indexed` function over a
list-shaped argument and a qualified `List.indexed` call that still produces a
list of index/value pairs.

Truncate identity follow-up, 2026-06-30: two-argument collection `truncate`
lowering no longer uses list/array-shaped operands as proof that a bare final
identifier is `List.truncate`, `Seq.truncate`, or `Array.truncate`. List/seq
and array truncation now require qualified or canonical collection identity,
while one-argument bare `truncate` remains the numeric conversion form. The
direct numeric `truncate` dispatch was narrowed to arity one so local
two-argument functions named `truncate` fall through as ordinary F# calls.
`--check-fsharp-collection-dispatch` covers local list and array `truncate`
functions plus qualified `List.truncate` and `Array.truncate`.

List partition/tryItem identity follow-up, 2026-06-30: list-specific lowering
for `partition` and `tryItem` no longer accepts bare final identifiers. Both the
direct and partial application tables now require qualified or canonical
`List.partition` / `List.tryItem` identity before using the private list
lowerings. `--check-fsharp-collection-dispatch` covers local list-shaped
`partition` and `tryItem` functions plus qualified `List.partition` and
`List.tryItem`.

Concat identity follow-up, 2026-06-30: `concat` no longer chooses between
`Array.concat`, list/seq concat, and `String.concat` from bare final identifier
plus argument shape. Array concat now requires qualified/canonical
`Array.concat`, list/seq concat requires qualified/canonical `List.concat` or
`Seq.concat`, and string concat requires qualified/canonical `String.concat`.
`--check-fsharp-collection-dispatch` covers local `concat` functions over
list-shaped, array-shaped, and string/list arguments, plus qualified
`List.concat`, `Array.concat`, and `String.concat`.

Parser rows use real parser entries, stable checksums, and default optimizer
gates. Rows use 500 sequential iterations when stable; the CSS parse row is
currently the latest stable 220-iteration CPS sample because the 500-iteration
CPS run exits `139` after compilation. Target: CPS at least 70% of .NET
throughput.

| Entry | CPS code | labels | CPS speed | .NET speed | CPS/.NET | 70% target | checksum |
|---|---:|---:|---:|---:|---:|---:|---:|
| CSS `parseCssShapeBench` | 424,076 | 1,807 | 129.37/s | 86.20/s | 150.1% | 60.34/s | 410,960 (220x) |
| CSS `tokenizeCssBench` | 41,821 | 231 | 215.69/s | 180.52/s | 119.5% | 126.36/s | 11,352,500 |
| HTML `parseHtmlShapeBench` | 53,542 | 288 | 576.23/s | 611.15/s | 94.3% | 427.81/s | 5,209,500 |
| HTML `tokenizeHtmlBench` | 30,862 | 183 | 941.25/s | 1,139.29/s | 82.6% | 797.50/s | 1,806,000 |

Early layout-slice rows compare managed .NET checksums against F# entry
compilation. These are component coverage probes, not the full layout/render
pipeline yet. The first two rows use 1,000,000 iterations; the wider
`Cascade.valueToStyle` row uses 10 iterations because native compile/lower time
dominates while the slice still carries cold `Cascade.fs` code.

| Component | compiled speed | .NET speed | compiled/.NET | checksum |
|---|---:|---:|---:|---:|
| `BoxModel` helpers | 2,352,468.47/s | 4,583,846.34/s | 51.3% | 6,323,221,539 |
| `Units` conversion/calc helpers | 720,020.73/s | 358,538.34/s | 200.8% | 56,045,665,350 |
| `Cascade.valueToStyle` style conversion | 2,824.30/s | 14,947.68/s | 18.9% | 794,263 |
| `TextLayout` measured-run layout | 11,674.06/s | 81,766.15/s | 14.3% | 882,432 |
| HTML parse -> text layout | 20,105.27/s | 31,320.77/s | 64.2% | 420,833,172 |
| `Text.Engine` range/advance | 11,808,355.12/s | 29,977,636.68/s | 39.4% | 8,501,212,249,955 |
| `Text.Engine` metrics | 3,884,323.30/s | 14,970,328.81/s | 25.9% | 9,510,002,589,514 |

Units recheck, 2026-06-27: CPS and managed .NET now match the
1,000,000-iteration checksum `56,045,665,350` after fixing CPS shape inference
for `List.choose` with partially-applied or value-bound callbacks. The bug was
not callback execution: direct calls, closure calls in manual loops, and
explicit-lambda `List.choose` already worked. The inferred result shape for
`source |> List.choose f` collapsed to `UnknownValue`, so `values.Length` fell
through to generic `runtime_length`, which only understands JS arrays/strings
and returned the wrong length for F# cons lists. `choose` inference now returns
`ListValue` even when the callback payload shape is incomplete, and the
function-observation pass records the collection element shape for `choose`
callbacks. Current measured row: CPS `720,020.73/s`, .NET `358,538.34/s`;
F# compile `21.228s`, code `206,059` bytes, `1,483` labels.

Compile-speed follow-up, 2026-06-27: the pathological Units compile case was
not LowIR/codegen. Phase tracing showed
`Browser.Units.evalCalcTypedWithPercentageBase` spending `12.473s` of
`13.812s` in SSA construction for a `26,434`-block function. SSA phi placement
now has an opt-in-by-size liveness-pruned path: very large CFGs answer
"is this variable live into this frontier block?" on demand and skip dead
dominance-frontier phis before rename, while smaller CFGs keep the older cheap
placement plus post-rename dead-phi pruning. The size gate matters: applying
liveness pruning to mid-sized match-heavy functions made `Cascade.valueToStyle`
and `layoutIncrementalWithBidi` much slower. With the gate, focused
`unitsBench 1000` still matches .NET checksum `56,013,428`; F# compile is
`9.601s`, run is `239,320.33/s`, and managed .NET is `241,615.93/s`.
Focused `cascadeValueStyleBench 10` also matches checksum `794,263`; CPS
compile is `54.586s`, run is `1,792.24/s`, and managed .NET is `11,554.02/s`.

Codegen compile-speed follow-up, 2026-06-27: focused phase tracing showed the
next iteration bottleneck was repeated label live-in analysis, not machine-code
emission. Before the fix, `Browser.Cascade.valueToStyle` spent `31.365s` of
`32.213s` in `computeLabelLiveIns`; the function body emission itself was only
`737ms`. `computeLabelLiveIns` now reuses one reference-keyed free-variable
cache per fixed-point iteration and precomputes label parameter sets, preserving
the same label equations while avoiding repeated full subtree walks for every
label definition. The focused `cascadeValueStyleBench 10` row still matches
checksum `794,263`; compile time drops from `60.089s` to `30.278s`, codegen
drops from `33.666s` to `3.600s`, and the hot `valueToStyle` live-in phase
drops to `1.221s` (`2.220s` total including `888ms` body emission). Runtime for
this focused run was `1,616.21/s`. The broad `htmlLayoutShallowPartsBench` row
below confirms the same compile-time direction at layout-bundle scale.

HighLang entry compile-speed follow-up, 2026-06-27: broad layout phase timing
showed that `lowerMs` was not F# parsing. For
`htmlLayoutShallowPartsBench 1`, parse was about `2.028s` while HighLang entry
construction was `277.230s`; the largest measured phases were source-DCE
`43.776s`, top-level shape inference `124.976s`, binding lowering `44.555s`,
and module optimization `49.985s`. Top-level alias maps were being rebuilt by
scanning the whole binding set in repeated per-binding/per-iteration loops.
Caching aliases for a fixed binding set keeps the same alias contract but cuts
top-level shape inference to `63.321s` and binding lowering to `38.498s` on the
same broad source list. The timing-only entry command now reports parse/build
time directly; after the cache, parse is `2.265s`, HighLang build is
`213.712s`, total lower timing is `215.978s`, and `mainFreeVars=0`. This is a
lowering/build timing row only, not a new runtime throughput row. Remaining
large compile costs are source-DCE (`43.311s`) and HighLang module optimization
(`54.692s`).

HighLang optimizer timing follow-up, 2026-06-27: `JS_HL_OPT_TIMING=1` now
reports fixed-point pass timing, and large `LetRec` nodes report gated subphase
timing. On the broad layout bundle, equality comparison is not the cost:
`compareMs` is `0-8ms`. The four default passes all still change the tree, and
the pass rewrite times were `9.969s`, `13.412s`, `13.400s`, and `16.823s`.
Within the large top-level `LetRec`, almost all of that is recursive child
optimization of function bodies (`7.752s`, `10.394s`, `10.587s`, `13.660s`);
inline candidate collection, call inlining, list-wrapper rewrites, and pruning
are small by comparison. `JS_HL_OPT_MAX_PASSES` is now an explicit experiment
knob. With `JS_HL_OPT_MAX_PASSES=2`, the broad checksum still matches
`154,099,800,001,092`, source lower time drops from `275.312s` to `183.042s`,
and HighLang module optimization drops from about `53.6s` to `23.6s`. It is not
a default keeper yet: native compile moved to `280.794s` (`cps=200.022s`,
`linearity=10.517s`, `lower=29.064s`, `codegen=41.178s`), code remains about
`11.053MB` / `131,822` labels, and the one-iteration runtime sample was
`24.95/s`. Treat the two-pass mode as an iteration-speed knob pending repeated
runtime/code-shape comparison.

Source-DCE timing follow-up, 2026-06-27: `JS_FSHARP_ENTRY_SOURCE_DCE_TIMING_MS`
now reports slow source-DCE binding scans without dumping full dependency
sets. The broad layout source-DCE total is still about `43-45s`. The cost is
concentrated in a few very large source bodies: `layoutIncrementalWithBidi`
about `7.1s`, `valueToStyle` about `5.1s`, `expandShorthand` about `2.1s`,
`matches` about `1.0s`, plus smaller parser/text/math scans. Two attempted
generic fixes were not keepers and were removed: caching `sourceExprChildren` /
`sourceDottedPathParts` did not move total DCE time, and replacing recursive
immutable-set unions with a single mutable accumulator was only noise-level
better (`43.691s` to `43.161s` in adjacent samples). The next DCE work should
target the large-body traversal itself, not generic result-set allocation.

Compile-speed iteration follow-up, 2026-06-27: broad lower-only timing still
has several independent costs. A default-safe row with full top-level shape
inference measured parse `1.845s`, source-DCE `43.430s`, top-level shape
inference `62.867s`, binding lowering `38.874s`, module optimization
`53.883s`, and total HighLang build `212.762s`. Disabling top-level function
shape inference matched the broad checksum (`154,099,800,001,092`) but is not a
default keeper: the lower-only build dropped to `151.846s`, while the full
one-iteration benchmark moved to `lowerMs=155.233s`, `compileMs=296.450s`,
`28.94/s`, with the same checksum. `JS_FSHARP_FAST_ITERATION=1` now names that
mode explicitly for compiler-iteration runs; it skips top-level function shape
inference but keeps the safe AST source-DCE path. A same-shape noisy rerun with
that mode measured `source-dce=48.088s`, top-level shape inference `0ms`,
lowering `62.149s`, module optimization `55.998s`, total build `182.087s`, and
`mainFreeVars=0`.

Compile-speed iteration follow-up, 2026-06-28: `JS_FSHARP_FAST_ITERATION=1` now
also caps HighLang module optimization at two passes unless
`JS_HL_OPT_MAX_PASSES` is set explicitly. This is an iteration-speed behavior,
not a claim that two passes are the optimized-code default. On the current
layout bundle, fast lower-only timing measured parse `1.989s`, source-DCE
`43.170s`, binding lowering `42.213s`, module optimization `52.936s`, total
`153.693s`, and `mainFreeVars=0`. With the fast-mode two-pass cap active by
default, the same row measured parse `1.993s`, source-DCE `43.646s`, binding
lowering `42.751s`, module optimization `23.312s`, total `125.477s`, and
`mainFreeVars=0`. The remaining compile-speed costs are now source-DCE and
binding lowering, both roughly forty-plus seconds on this bundle.

The matching full one-iteration benchmark, after rebuilding a stale runtime
snapshot, produced checksum `154,099,800,001,092`: `lowerMs=123.023s`,
`compileMs=281.066s`, `elapsedMs=34.493`, and `28.99/s`. The runtime checksum
matches the current broad layout yardstick; runtime speed is still intentionally
not optimized by this fast-iteration mode.

Compile-speed iteration follow-up, 2026-06-28: source-DCE was profiled on the
current broad layout bundle before changing the next fast-mode knob. The slowest
scan, `Browser.IncrementalLayout.layoutIncrementalWithBidi`, spent about
`7.18s` and was dominated by ordinary `Ident`/`LongIdent`/`App` traversal; its
generic child-discovery fallbacks were mostly `IfThenElse`, record fields,
`Sequential`, tuples, and indexed expressions. An explicit-child rewrite removed
those generic fallbacks but did not improve timing (`layoutIncrementalWithBidi`
about `7.28s`, source-DCE total about `43.75s`) and changed non-live reference
counts, so it was removed. Disabling source-DCE entirely is not a valid
fast-iteration shortcut for this source universe: it tries to lower all `1,252`
bindings and fails quickly on cold unsupported code (`abs expected one argument,
got 2`).

The next useful knob was local function shape inference during binding lowering.
Binding-level timing showed the remaining lower cost is concentrated in a few
large functions: `layoutIncrementalWithBidi` about `10.51s`,
`valueToStyle` about `5.77s`, and `expandShorthand` about `2.18s`, with
substantial `paramMs`/local-shape work in those bodies. Setting
`JS_FSHARP_LOCAL_FUNCTION_SHAPES=0` under fast iteration kept `mainFreeVars=0` and
cut the lower-only row to parse `1.986s`, source-DCE `44.313s`, binding lowering
`37.969s`, module optimization `22.449s`, total `120.228s`. The full
one-iteration benchmark with that knob produced the same checksum
`154,099,800,001,092`: `lowerMs=118.146s`, `compileMs=279.642s`,
`elapsedMs=25.371`, and `39.41/s`. `JS_FSHARP_FAST_ITERATION=1` now disables local
function shape inference as well as top-level shape inference and caps HighLang
module optimization at two passes.

The post-change fast-mode lower-only verification, with no explicit
`JS_FSHARP_LOCAL_FUNCTION_SHAPES` override, measured parse `2.024s`, source-DCE
`44.361s`, binding lowering `38.402s`, module optimization `23.305s`, total
`121.800s`, and `mainFreeVars=0`.

Follow-up, same day: fast iteration now also skips the per-binding
`HighLangOptimize.optimizeExpr` cleanup during CPS binding lowering. Module
optimization still runs afterward, capped at two passes by fast mode. This moves
the lower-only row to parse `1.964s`, source-DCE `43.765s`, binding lowering
`25.937s`, module optimization `18.259s`, total `103.356s`, with
`mainFreeVars=0`. The full one-iteration benchmark kept the checksum
`154,099,800,001,092`: `lowerMs=100.968s`, `compileMs=265.291s`,
`elapsedMs=31.301`, and `31.95/s`.

Correction, 2026-06-28: disabling top-level/local function shape inference was
not a correctness-preserving fast-iteration shortcut. The full
`htmlLayoutBench` path regressed to checksum `293,697` instead of the .NET
yardstick `306,658`; a packed depth diagnostic returned
`196190250273293697` instead of `200178257252306658`. A tiny
`FSharpSetConstructorBench` repro showed the same bug: recursive helper parameters
lost F# integer shape, so `int64 index` and `int64 value` lowered through the
JS-tagged-number untag path (`IShr 3`) even though the F# list stored raw ints.
Fast iteration now keeps both top-level and local function shape inference
enabled; the safe speed knob added here is explicit stale runtime snapshot
loading via `JS_SNAPSHOT_ALLOW_STALE=1`. That flag is intentionally noisy and
only for controlled compiler/CPS iteration. With it, stale-snapshot startup on a
layout compile dropped from about `245s` to about `0.7-0.8s`. After restoring
function shapes, the small repros match (`mutualRecIndex=3127`,
`triParamRecIndex=3127`, `recursiveDepthScorePack=300000423002059`) and the
full layout depth pack matches .NET at `200178257252306658`. Current packed
layout timing with semantic shapes restored and stale snapshot loading was
`lowerMs=164.150s`, `compileMs=271.278s`, `elapsedMs=31.682`, and `31.56/s`.
The actual full `htmlLayoutBench` entry now matches the current managed
yardstick too: .NET `306658` at `254.89/s`; F# CPS fast iteration with explicit
stale snapshot loading `306658`, `lowerMs=163.426s`, `compileMs=275.216s`,
`elapsedMs=25.079`, and `39.87/s`.

Shape-inference speed follow-up, same day: top-level shape inference was
profiled rather than bypassed. On `htmlLayoutBench`, source-DCE was about
`44s`, top-level shape inference `64.8s`, binding lowering `26.7s`, and module
optimization `19.2s`. The fixed-point loop was doing a redundant
`numeric-before-returns` pass at the start of iterations 2-4 immediately after
the previous iteration's `numeric-after-observations` had already closed the
same parameter map against the same return-shape map. Removing that repeat kept
the small raw-F# integer regressions correct (`mutualRecIndex=3127`,
`triParamRecIndex=3127`, `recursiveDepthScorePack=300000423002059`) and cut
top-level shape inference to `57.2s`, with lower-only
`htmlLayoutBench totalMs=161856`. Full `htmlLayoutBench` still matched checksum
`306658`; the full compile sample was noisy (`lowerMs=161.950s`,
`compileMs=297.476s`, `elapsedMs=30.361`, `32.94/s`).

Member-call correctness follow-up, 2026-06-29: a regression in the
`matchRulesIndexed`-reachable HTML/CSS slice made `parseValue "360px"` return
`Keyword "360px"` instead of `Length(360,"px")`. The root cause was not the CSS
parser: F# source was represented in the initial syntax tree with `sLower.StartsWith("calc(")` as a
`LongIdent`, and the application dispatcher only classified syntactic `DotGet`
as an instance method. Once `Browser.Query.AttrOperator.StartsWith` became
reachable, bare union-case fallback captured the final identifier
`StartsWith`, lowering every string-prefix test in `isMathFunctionValue` to the
union literal `25`. The fix classifies callable paths whose base is a local
value as instance/member access before local-function, union-case, or static
value fallback. `--check-fsharp-member-calls` now guards the minimal shape: a local
string receiver calling `.StartsWith` must lower to a string predicate even when
a same-named union case is in scope. Focused verification after the fix:
`htmlLayoutCssParseValue360PxBench 1` checksum `19829` (`1537.52/s` in the
sample; .NET `html-layout-css-parse-value-360px 100000` checksum
`1,982,900,000`, `755,406.82/s`) and the original
`htmlLayoutMainSecondDeclAfterMatchClosureAlloc1Bench 1` checksum `19829`
(`lowerMs=28.126s`, `compileMs=15.086s`, `855.58/s`).

Collection-dispatch correctness follow-up, 2026-06-29: the broad
`htmlLayoutWithUaBench` lower with `../text/bidi/Bidi.Core.fsproj` included
still leaked `List.collect` as the only free var. The escaping source was an
ordinary local-recursive callback passed to qualified `List.collect` in
`Browser.IncrementalLayout.layoutIncrementalWithBidi`; this was another dispatch
ordering/name-normalization bug, not a layout special case. In the
`lowerApplyFunctionExpr` path, callable `LongIdent` forms could arrive with an
unknown expression name, and calls whose callback/source were already in
`extraArgs` skipped the existing `List.collect fn` + piped-source intrinsic
case. The fix makes qualified `List`/`Array`/`Seq`/`Map`/`Option` operators win
over generic function-value fallback, derives the callable path from syntax
identifiers when needed, and adds a collection loop variant for already-lowered
function values. `--check-fsharp-collection-dispatch` guards the local-recursive
callback case and asserts `List.collect` does not survive as a free call. Broad
lower timing after the fix:
`parseMs=3.017s`, `buildMs=88.702s`, `totalMs=91.719s`, `mainFreeVars=0`.
This is a correctness/reachability row only; compile speed remains dominated by
entry build/lowering.

Union-constructor correctness follow-up, 2026-06-29: widening CSS number tokens
to carry both numeric value and raw source text exposed a general F# lowering
hole. Source of the form `Case (returnsTuple())`, where `Case` has multiple DU
fields and `returnsTuple()` returns the matching tuple, was treated as an
ordinary call to a captured value named after the union case. The fix keeps
application dispatch order intact (member calls and record-like constructors
still win), then lowers non-nullary DU cases before fallback calls. Constructor
argument resolution now treats a single tuple-valued argument as matching a
multi-field case, binds the tuple once, and projects fields using the tuple's
typed element shapes before storing them in the F# union layout. Focused
verification: `htmlLayoutCssDirectRawNumberPreservationBench 10000` matched .NET
checksum `24910000` under F# CPS, while existing component-value benches stayed
stable (`198290000` for `360px`, `710000` for simple `calc()`), and
`--check-fsharp-union-constructors`, `--check-fsharp-member-calls`, and
`--check-fsharp-collection-dispatch` pass.

Component-value gradient follow-up, 2026-06-29: simple
`linear-gradient()` / `repeating-linear-gradient()` values now have a direct
Syntax-3 component-tree route for named/hex color stops plus percentage and
px/em/rem stop positions. Richer colors and radial/conic gradients still fall
back to the existing string parsers. The first wide lower caught an F# source
shape issue in this new code: `{ stop with Color = color }` lost record-shape
evidence when `stop` came from an option payload. The source now constructs the
`GradientStop` record explicitly instead of depending on record-update inference.
Verification: managed
`html-layout-css-direct-parsed-component-value-linear-gradient 10000` returned
checksum `590000`; F# CPS
`htmlLayoutCssDirectParsedComponentValueLinearGradientBench 10000` matched
`590000` (`lowerMs=10.740s`, `compileMs=3.427s`, `388,521.52/s`). The broad
Bidi-inclusive `htmlLayoutWithUaBench` lower-only row still closes:
`parseMs=3.482s`, `buildMs=76.350s`, `totalMs=79.832s`, `mainFreeVars=0`.

Type-shape collection speed follow-up, 2026-06-29: phase timing then showed
`collect-type-shapes` was the largest remaining entry-build cost
(`43-50s` in adjacent samples). The expensive part was not F# parsing or type
definition parsing; `collectTypeShapesForBindings` still scanned every kept
binding body with `collectIdentTexts` to guess referenced modules. That was
replaced with cheap scope evidence: kept binding modules, opened modules, and
qualified type annotations. The type-shape collector also now has a typed
`ParsedInput` / `SynModuleDecl.Types` traversal and keeps the old reflective
walk only as fallback. On the same Bidi-inclusive `htmlLayoutWithUaBench`
lower-only command, `collect-type-shapes` dropped under a second. Final
current-code sample: `collect-type-shapes=0.657s`, `parseMs=3.043s`,
`buildMs=67.769s`, `totalMs=70.813s`, with `mainFreeVars=0`. Remaining large
phases are top-level shape inference (`23.544s`, mostly first-pass observation
collection), lower-bindings (`15.487s`), source-DCE (`8.447s`), and module
optimization (`7.508s`). `JS_FSHARP_TOP_SHAPE_OBS_TIMING_MS` now reports slow
per-binding top-level observation scans; the current broad profile points at
`layoutIncrementalWithBidi` as the largest single observation walk, with
`Cascade.expandShorthand` and `Cascade.matches` also visible. A scoped
`inferExprShape` cache for observation scans was tried and removed because it
did not materially reduce the phase.
Executable spot check after the change: `htmlLayoutQueryFirstBench 1` still
returned checksum `776` (`lowerMs=10.819s`, `compileMs=10.983s`); managed
`html-layout-query-first 100000` returned checksum `77,600,000` at `33,881.74/s`.

Compile-speed investigation follow-up, same day: after the type-shape fix,
several top-level observation collection rewrites were tried and removed because
they were neutral or slower on the Bidi-inclusive `htmlLayoutWithUaBench`
lower-only command. The removed experiments were an accumulator-based
observation walker, a typed `SynExpr` traversal fast path for the observation
walker, and annotation/name prefilters for observable targets. The cleaned broad
sample returned to `parseMs=2.905s`, `buildMs=68.250s`, `totalMs=71.155s`,
`mainFreeVars=0`; the remaining large phases were top-level shape inference
`23.632s`, lower-bindings `15.718s`, source-DCE `8.636s`, and optimize-module
`7.381s`. A lower-profile sample still showed app dispatch as the largest
lowering self-cost (`App.dispatch` about `4.7s` under profiling). The only kept
change from this pass is a general callable-member classifier tightening:
non-`DotGet` instance-call recovery now inspects qualified `LongIdent` callable
paths only, instead of recursively collecting identifier text for every
application. This preserves the `--check-fsharp-member-calls` regression while
avoiding a broad scan on ordinary bare calls; it is not benchmark-specific and
does not alter JS/F# semantics.

Lexical source-DCE experiment, 2026-06-27: a source-range lexical dependency
scanner was tried and removed. It scanned source text for identifier/dotted-name
references and fell back to the AST scan when a binding produced no lexical
dependency edges. It cut the broad source-DCE phase to about `3.1s`, but it was
not safe: the broad lower row ended with free variables `decodeEntities`,
`lexAtEnd`, `nextToken`, `rawTextElements`, `rcdataElements`, and
`readRawUntilClose`. The failure mode is partial CPS range/dependency coverage,
so do not restore this as a correctness or benchmark path without a stronger
range contract and `mainFreeVars=0` validation.

Latest HTML layout coverage adds parser/CSS/mutable-DOM component probes over
the wider layout source set. CPS now matches managed .NET checksums for
HTML parse discard (`1`), root-case (`307`), full immutable DOM score
(`31,230`), CSS parse (`909`), and mutable DOM conversion (`33,474`). The
mutable DOM mismatch was a compiler lowering bug: `Map.tryFind` over
`Map.ofList` worked, but `Map.Count` fell through to generic runtime length and
returned zero for the private list-backed map representation. `Map.Count` now
lowers through F# list length, with `--check-fsharp-map-ops` guarding the contract.
Focused probes split root-only, recursive shape, attrs, and styles; the original
full mutable DOM row now matches .NET.

The wider HTML layout/text bundle now compiles and runs through F# CPS when
fed the current source list (`../text/bidi/Bidi.Core.fsproj`, `DrawOp.fs`,
`SvgPath.fs`, `Svg.fs`, DOM/mutable-DOM, `ParserCombinators.fs`, HTML/CSS
parsers, `BoxModel.fs`, `Style.fs`, `Units.fs`, the font-cache stub,
`MathLayout.fs`, `TextLayout.fs`, cascade, incremental layout, and
`FSharpHtmlLayoutBench.fs`). Under the default tagged-float path, the full
`htmlLayoutShallowPartsBench 1` row now matches the managed
`--benchmark-dotnet-layout html-layout-shallow-parts 1` checksum on the current
fixture. The source boundary matters: the F# source list uses
`FSharpFontCacheStub.fs`, not `engine/FontCache.fs`. The real font cache currently
pulls `Renderer.Text` and the renderer/text loading stack into the source
universe; the shallow layout benchmark intentionally keeps font measurement as a
deterministic document-world boundary.

Latest broad CPS sample:

| Entry | HighLang lower | compile | run | speed | checksum |
|---|---:|---:|---:|---:|---:|
| `htmlLayoutShallowPartsBench`, 1 iter, after cascade-origin split | 240.666s | 329.363s | 31.282ms | 31.97/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after row-group ordinary-child fix | 241.852s | 357.361s | 32.733ms | 30.55/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after direct-table ordinary-child fix | 242.781s | 337.684s | 31.174ms | 32.08/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after table-row anonymous-cell fix | 239.043s | 324.936s | 32.687ms | 30.59/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after row-group direct-cell fix | 241.360s | 331.145s | 22.816ms | 43.83/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after quirks/table sync | 236.001s | 335.159s | 26.948ms | 37.11/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, current source/snapshot-refresh check | 250.308s | 337.677s | 31.226ms | 32.02/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, private CPS aggregate projection variants | 239.497s | 329.355s | 23.090ms | 43.31/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter | 239.304s | 334.077s | 22.934ms | 43.60/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after gradient border-image sources | 242.859s | 365.855s | 21.717ms | 46.05/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after border-image source completion | 246.170s | 359.336s | 31.978ms | 31.27/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after wrapped-table-row fixup | 270.849s | 390.903s | 19.883ms | 50.29/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after manual soft-hyphen breaks | 248.257s | 358.786s | 28.445ms | 35.15/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after display-contents flattening | 247.528s | 362.204s | 30.200ms | 33.11/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after empty-block margin collapse | 248.764s | 369.729s | 26.844ms | 37.25/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after nested empty-block margin collapse | 246.128s | 359.979s | 23.188ms | 43.13/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after gradient interpolation hints | 249.711s | 355.192s | 24.818ms | 40.29/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after image @supports validation | 249.001s | 358.940s | 24.075ms | 41.54/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after background @supports validation | 253.546s | 370.348s | 33.021ms | 30.28/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after background-position parser reuse | 253.632s | 367.872s | 24.179ms | 41.36/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after import-layer metadata | 253.489s | 366.734s | 19.610ms | 50.99/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after sticky paint clamp/spec checkpoint | 253.596s | 368.793s | 27.388ms | 36.51/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after adjacent table wrapper fixup | 254.483s | 360.764s | 33.413ms | 29.93/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after angle-kind CSS math | 260.326s | 420.688s | 17.791ms | 56.21/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after angle-pair `atan2()` | 260.314s | 426.902s | 29.242ms | 34.20/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, current stub-boundary recheck | 263.155s | 420.195s | 21.466ms | 46.59/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after anonymous table column hints | 264.671s | 438.341s | 24.832ms | 40.27/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after keep-all CJK break suppression | 263.489s | 424.003s | 18.678ms | 53.54/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after scalar CJK segmentation | 265.513s | 425.811s | 7.967ms | 125.52/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after wrapped table-column hints | 266.783s | 436.579s | 32.143ms | 31.11/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after wrapped table-caption fixup | 269.046s | 452.804s | 31.028ms | 32.23/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after mixed table-caption wrapper fixup | 267.966s | 436.240s | 32.456ms | 30.81/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after mixed table-column wrapper fixup | 274.913s | 423.492s | 32.180ms | 31.08/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after SSA liveness-gated phi placement | 276.221s | 425.167s | 17.506ms | 57.12/s | 154,099,800,001,092 |
| `htmlLayoutShallowPartsBench`, 1 iter, after codegen live-in cache | 275.312s | 269.374s | 28.418ms | 35.19/s | 154,099,800,001,092 |

Historical raw-float/stub diagnostic reruns before the tagged default:

| Entry | HighLang lower | compile | run | speed | checksum |
|---|---:|---:|---:|---:|---:|
| `htmlLayoutShallowPartsBench`, stub font cache, 1 iter | 175.062s | 711.359s | 23.935ms | 41.78/s | 154,000,000,001,092 |
| `htmlLayoutShallowPartsBench`, stub font cache, 1 iter | 154.542s | 732.052s | 29.763ms | 33.60/s | 154,000,000,001,092 |

Matching managed row:

| Entry | run | speed | checksum |
|---|---:|---:|---:|
| `html-layout-shallow-parts`, 1 iter, after cascade-origin split | 3.752ms | 266.49/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after row-group ordinary-child fix | 3.988ms | 250.76/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after direct-table ordinary-child fix | 3.951ms | 253.12/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after table-row anonymous-cell fix | 3.764ms | 265.70/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after row-group direct-cell fix | 3.788ms | 264.03/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after quirks/table sync | 3.755ms | 266.31/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, current source | 4.176ms | 239.43/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter | 3.758ms | 266.11/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after gradient border-image sources | 3.766ms | 265.52/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after border-image source completion | 3.767ms | 265.45/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after wrapped-table-row fixup | 3.919ms | 255.14/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after manual soft-hyphen breaks | 3.810ms | 262.45/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after display-contents flattening | 3.909ms | 255.85/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after empty-block margin collapse | 3.788ms | 263.96/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after nested empty-block margin collapse | 3.766ms | 265.51/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after gradient interpolation hints | 4.032ms | 248.05/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after image @supports validation | 3.793ms | 263.62/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after background @supports validation | 3.928ms | 254.57/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after background-position parser reuse | 3.757ms | 266.13/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after import-layer metadata | 3.791ms | 263.76/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after sticky paint clamp/spec checkpoint | 3.772ms | 265.12/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after adjacent table wrapper fixup | 3.852ms | 259.59/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after angle-kind CSS math | 3.777ms | 264.77/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after angle-pair `atan2()` | 3.984ms | 251.02/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, current stub-boundary recheck | 3.955ms | 252.83/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after anonymous table column hints | 4.409ms | 226.80/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after keep-all CJK break suppression | 3.971ms | 251.81/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after scalar CJK segmentation | 3.815ms | 262.13/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after wrapped table-column hints | 3.840ms | 260.42/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after wrapped table-caption fixup | 3.829ms | 261.16/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after mixed table-caption wrapper fixup | 4.111ms | 243.27/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after mixed table-column wrapper fixup | 3.826ms | 261.35/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after SSA liveness-gated phi placement | 3.843ms | 260.23/s | 154,099,800,001,092 |
| `html-layout-shallow-parts`, 1 iter, after codegen live-in cache | 3.865ms | 258.73/s | 154,099,800,001,092 |

Interpretation: the updated layout/text source bundle is now compilable and
executable under F# CPS with checksum parity for this broad shallow fixture.
Runtime is still far behind managed .NET on this row. The latest anonymous
table column-hint, table-caption, and text-break checkpoints confirm parity
still holds after the current spec-compliance batch. The latest mixed-caption
wrapper checkpoint measured `30.81/s` versus managed `243.27/s`, and the latest
mixed-column wrapper checkpoint measured `31.08/s` versus managed `261.35/s`
(about `11.9%` of managed). The latest codegen live-in cache checkpoint measured
`35.19/s` versus managed `258.73/s` (about `13.6%` of managed). The one-iteration
runtime sample is noisy and slower than the previous SSA checkpoint, but compile
time is materially better: timing is `cps=194.705s`, `linearity=10.599s`,
`lower=26.504s`, `codegen=37.550s`, total `269.358s`, code `11,055,618` bytes
and `131,911` labels. The previous SSA checkpoint had `codegen=182.836s` and
total `425.148s`, so label live-in caching removed most of the broad codegen
compile bottleneck. F# source lower time (`lowerMs=275.312s`) and CPS
construction for the layout-sized source bundle are now the dominant iteration
costs. The subsequent alias-cache timing-only run cuts HighLang build time to
`213.712s`; run a full `--benchmark-fsharp-layout-entry-many` sample before adding
a new throughput row. The earlier scalar-CJK checkpoint measured `125.52/s`
versus managed `262.13/s`;
this fixture's single-run runtime is noisy, but compile time/code size remain
the real pain points: `11,035,335` bytes, `131,833` labels, and 813 functions
in the broad entry.
The CSS math change
also exposed a real F# lowering gap: unqualified `asin`/`acos`/`atan` and
`atan2` were captured into `<main>` as free variables instead of lowering to
the existing float math intrinsic/builtin path. `--check-fsharp-float-ops` now
covers raw and tagged inverse trig plus `atan2`. The table anonymous-fixup
updates also show how small source-level spec work can still move the large
layout function: `Browser.IncrementalLayout.layoutIncrementalWithBidi` now emits a
114,656-byte frame, 103,781 codegen blocks, and 1,136,055 `flattenS` calls on
this row. The updated
`Browser.Units.evalCalcTypedWithPercentageBase` source shape is now a concrete
compile-health problem of its own: it compiled as a 26,434-block function,
taking about 36.0s in CPS function lowering and 633ms in linearity on this
row. The previous
background `@supports` slice made the cost of
source-closed helper validation visible: the duplicate
`Browser.Cascade.supportsBackgroundPositionLayer` compiled as its own 826-block
F# function. Reusing the renderer's `parseBackgroundPositionValues` removes
that duplicate hot function and recovered that checkpoint's one-iteration
runtime sample.
Current codegen
inspection still points at the same broad shapes:
`Browser.IncrementalLayout.layoutIncrementalWithBidi` now emits a
114,656-byte frame, 103,781 blocks, and 1,136,055 `flattenS` calls,
while `Browser.Cascade.valueToStyle` emits a 37,696-byte frame, 16,137 blocks,
237,804 `flattenS` calls, and 265 indirect JS calls. The old root-geometry gap
was reduced to a generic F# value-boundary bug: raw float bits were passed into
an `UnknownValue`/generic
helper parameter and then stored in aggregate slots that expect boxed F# values.
`adaptCallArgumentForParamShape` now boxes `RawFloat64Value` arguments when the
callee parameter shape is unknown. Focused probes for `Sides.zero`,
`BoxModel.defaults.Margin`, `Style.defaults.Margin`, and block auto width now
match managed checksums (`0`, `0`, `0`, and `4,200`).

A narrow codegen experiment changed `jitFlattenS` from recursive `Seq`
traversal to an explicit stack. It passed the full CPS/codegen test suite, but
was not kept: on the same broad layout row it did not reduce code size, labels,
or hot-function `flattenS` counts, and measured codegen moved from 160.125s to
165.955s (`layoutIncrementalWithBidi` 5.350s to 5.559s,
`valueToStyle` 1.376s to 1.477s). The useful conclusion is that the million-plus
`flattenS` calls are a symptom of oversized LowIR/codegen shape; changing only
the traversal mechanism is not the next keeper.

A layout-entry diagnostic command now gives pre-codegen broad source counts
without relying on the full machine-code benchmark path:
`--diagnose-fsharp-layout-entry-many <entry> <iterations> <input1.fs> ...`.
The diagnostic deliberately reports `lowirOptimized=false`; recursive LowIR CSE
can overflow the normal stack on layout-sized code during inspection, while the
production benchmark path above remains the authoritative optimized/runtime
check. The latest broad `htmlLayoutShallowPartsBench 1` diagnostic over the same
source list completed with 744 functions, 167,324 CPS nodes, 17,447 CPS
continuations, 241,739 linear nodes, and 182,155 LowIR nodes after recognizing
CPS-emitted private unchecked/raw field gets and private union tags in linear
fresh-aggregate scalar replacement. CPS construction took 30.565s in that run;
`layoutIncrementalWithBidi` was the largest single CPS function at 9.068s and
12,539 blocks. Broad builtin traffic is still dominated by private F# aggregate
reads and union tests: `fsharp_private_immutable_field_get` and `_unchecked`
together account for 19,445 linear builtin uses, `fsharp_private_union_tag` for
4,321, and `fsharp_float_arith` for 3,007.
Direct-call counts put HTML parser stack helpers, CSS token advancement, and
inline/layout measurement helpers at the top of the remaining traffic list.
The function-level diagnostic extension makes the next compiler target more
concrete. Top LowIR node owners in the same broad run were
`layoutIncrementalWithBidi` (30,753), `valueToStyle` (12,954), `<main>`
(11,733), `mInBody` (7,824), `expandShorthand` (3,502),
`layoutInlineFormattingContextWithFloatsAndLast` (3,450), and `nextToken`
(3,042). Top private aggregate/tag traffic owners were
`layoutIncrementalWithBidi` (6,914 aggregate builtin uses), `valueToStyle`
(2,300), `layoutInlineFormattingContextWithFloatsAndLast` (1,424), `mInBody`
(1,203), `flattenInlineContent` (883), and `expandShorthand` (670). That points
the next principled optimization at repeated private F# aggregate projection/tag
traffic in layout/cascade functions, not at source-specific parser shortcuts.
The diagnostic now prints per-function builtin/call breakdowns for the hot
traffic owners. In the same broad shallow layout run,
`layoutIncrementalWithBidi` accounts for 9,634 LowIR builtin uses and 358 direct
calls; its largest builtins are `fsharp_private_immutable_field_get` (3,642),
`fsharp_private_immutable_field_get_unchecked` (2,121), `fsharp_float_arith`
(1,174), `fsharp_private_union_tag` (880), and
`fsharp_private_immutable_field_get_smi` (260). `valueToStyle` accounts for
2,964 LowIR builtin uses and 77 direct calls, led by unchecked private field
gets (1,426), private union tags (843), `str_eq` (244), and
`fsharp_string_eq_lit` (118). `layoutInlineFormattingContextWithFloatsAndLast`
is mostly private field gets (965 combined), float arithmetic (622), and union
tags (457). This makes the next optimization question more specific: it is not
just "aggregate traffic"; the largest layout owner mixes repeated immutable
record/DU projection with float-heavy geometry, while cascade style conversion
is union/tag dispatch plus string matching.
Rechecking the existing broad linear field-forwarding gate on this layout owner
diagnostic did not make it a keeper: with `JS_LINEAR_FIELD_FORWARD=1`, LowIR
nodes moved only from 182,355 to 181,959, linear nodes grew from 241,929 to
242,721, low builtin uses moved from 41,120 to 40,724, and `layoutIncrementalWithBidi`
aggregate traffic only moved from 7,016 to 6,996. This confirms the old parser
conclusion for the layout bundle too: keep the broad pass gated and target a
more specific representation/ownership problem rather than enabling generic
field forwarding.

The full small layout-tree depth-4 score now matches managed .NET. The latest
run still shows the remaining health problem clearly: correctness is much
broader, but full layout compile/codegen and runtime are still far behind
managed .NET.

| Entry | HighLang lower | compile | run | speed | compiled checksum | managed speed | managed checksum |
|---|---:|---:|---:|---:|---:|---:|---:|
| `htmlLayoutDepth4Bench`, 1 iter | 238.637s | 332.181s | 19.927ms | 50.18/s | 306,658 | 264.70/s | 306,658 |

The previous depth-2 `997` gap is fixed. The root/direct-child level still
matches, `htmlLayoutDepth2Bench` now matches managed (`200,178`), and
`htmlLayoutDepth3Bench` also matches managed (`257,252`). The former depth-4
delta is now fixed:

| Entry | compiled checksum | managed checksum | status |
|---|---:|---:|---|
| `recursiveDepthScorePackBench`, 10 iters | 3,615,003,615,011,880 | 3,615,003,615,011,880 | reduced scorer regression fixed |
| `htmlLayoutOptimizedChildDepthDeltaPackBench`, 1 iter | 47,653 | 47,653 | match after numeric/call-shape fix |
| `htmlLayoutOptimizedSecondChildGrandchildScorePackBench`, 1 iter | 1,046,697,000,000 | 1,046,697,000,000 | match |
| `htmlLayoutOptimizedChildShallowDepthScorePackBench`, 1 iter | 171,048,399,096,052 | 171,048,399,096,052 | match |
| `htmlLayoutDepth2Bench`, 1 iter | 200,178 | 200,178 | match |
| `htmlLayoutDepth3Bench`, 1 iter | 257,252 | 257,252 | match |
| `htmlLayoutDepth4Bench`, 1 iter | 306,658 | 306,658 | match |
| `htmlLayoutFlowSecondRootFirstChildFirstGrandchildDirectChildIdPackBench`, 1 iter | 4,005,006,007,000,002 | 4,005,006,007,000,002 | match |
| `mLayoutBoxPositionedChildrenRecordUpdateProbeBench`, 1000 iters | 5,006,007,020,080,000 | 5,006,007,020,080,000 | reduced record-copy regression fixed |

The fixed compiler bug was generic, not layout-specific: top-level/local
function call-shape inference did not explicitly traverse `IfThenElse` branches,
so `scoreDepthChildren` kept `remainingDepth`/`index` as `UnknownValue` when its
non-recursive caller was hidden in an `if` branch. The caller passed raw F# ints,
but the callee lowered `int64 index` through the generic tagged-value untag path,
dropping `index = 1` to zero. `IfThenElse` traversal is now explicit in
call-shape and numeric-shape inference, and numeric parameter inference sees
through integer conversions such as `int64 index`.

The later depth-4 `4 * 17` gap was another generic compiler bug. The failing
layout path copied `MLayoutBox` records with `{ child with x = ...; y = ... }`
inside block positioning. `MLayoutBox.nodeId` is declared as `NodeId`, where
`NodeId = int`; compact private record storage helpers classified the field by
the surface type name instead of the resolved alias shape. Unchanged fields in a
record copy therefore used the generic/root immutable field getter, so the raw
`7` slot was interpreted as the runtime undefined sentinel and became `3` in
the copied child. Compact record field storage, raw-copy, set, and load paths
now resolve declared field shapes before deciding signed/unsigned integer,
float, and GC-root treatment. The reduced
`mLayoutBoxPositionedChildrenRecordUpdateProbeBench` guards the exact
`6,7 -> 6,3` failure, and `--check-fsharp-signedness` still covers signed/unsigned
compact scalar storage.

Geometry diagnostic after the generic raw-float boundary fix under the old
default-raw path:

| Entry | HighLang lower | compile | run | speed | checksum | managed checksum |
|---|---:|---:|---:|---:|---:|---:|
| `htmlLayoutRootGeometryComponentsBench`, 1 iter | 160.517s | 928.813s | 19.368ms | 51.63/s | 4,200,006,400 | 4,200,006,400 |
| `htmlLayoutFlowGeometryComponentsBench`, 1 iter | 151.404s | 779.275s | 21.081ms | 47.44/s | 4,200,000,000 | 4,200,001,830 |

After making tagged-float lowering the default, the broader flow geometry row
also matches managed .NET:

| Entry | HighLang lower | compile | run | speed | compiled checksum | managed speed | managed checksum |
|---|---:|---:|---:|---:|---:|---:|---:|
| `htmlLayoutFlowGeometryComponentsBench`, 1 iter | 221.749s | 330.747s | 20.338ms | 49.17/s | 4,200,001,830 | 280.11/s | 4,200,001,830 |

Under the old default-raw float path, the remaining focused layout mismatch was
flow height: width was correct, but the flow-only geometry row reported height
`0` where managed .NET reported `183.0` before the final root viewport-height
clamp. A separate content-child probe narrowed this further. With the
source-closed layout bundle, `htmlLayoutFlowSecondChildGeometryBench` compiled
and ran through F# CPS but still showed the raw-mode height symptom:

| Entry | HighLang lower | compile | run | speed | compiled checksum | managed checksum |
|---|---:|---:|---:|---:|---:|---:|
| `htmlLayoutFlowSecondChildGeometryBench`, 1 iter | 245.773s | 720.194s | 23.832ms | 41.96/s | 80,080,004,040,000 | 80,080,004,041,750 |

Decoded at one decimal place, child `x` and `y` matched (`8.0`, `8.0`), width
was within one scaled unit (`404.0` vs managed `404.1`), and height was still
`0.0` vs managed `75.0`. Before closing the source set, the same probe exposed
two real compiler/source-list problems: `ParserCombinators.fs` was missing, so
`ParserState<'T>.Tokens.Length` lowered through a bare `Length`, and unresolved
qualified non-local members collapsed to their final segment, so
`Browser.MathLayout.measure` became a bare `measure`. The qualified-name
fallback now preserves the full path for non-local unresolved members; the
layout source list also includes `SvgPath.fs`, `Svg.fs`, and `MathLayout.fs` so
those calls are defined instead of hidden externals.

After making tagged-float lowering the default, the narrower grandchild summary
probe matches managed .NET through the current HTML parser -> mutable DOM ->
CSS/cascade -> layout bundle:

| Entry | HighLang lower | compile | run | speed | compiled checksum | managed speed | managed checksum |
|---|---:|---:|---:|---:|---:|---:|---:|
| `htmlLayoutFlowSecondChildGrandchildSummaryBench`, 1 iter | 219.752s | 356.813s | 23.120ms | 43.25/s | 1,000,003,881,750 | 239.01/s | 1,000,003,881,750 |

This is a real source-closed compiler parity row for the benchmarked fixture,
modulo the deterministic `FSharpFontCacheStub.fs` boundary in the F# source list.
The old raw-mode result is retained as evidence that raw floats still need
local helper and branch-shape work before becoming a default representation.

Latest CSS/cascade parity checkpoint:

- `sprintf` lowering no longer returns the format literal for simple one-value
  literal formats. `%d`/`%i`/`%u` lower through the existing integer-to-string
  path, `%s`/object/float-like single conversions lower through F# string
  conversion, and literal prefixes/suffixes are concatenated. This fixed CSS
  component serialization: `CvDimension(360.0,"px")` and tokenized `360px`
  now serialize to the managed checksum `450` instead of `"%dpx"` (`421`).
- CSS parser numeric calls now use the explicit invariant-culture
  `Double.TryParse(string, NumberStyles.Float, CultureInfo.InvariantCulture)`
  overload in the CPS-exercised paths.
- Shorthand reset expansion now treats nested shorthand outputs as producing
  their leaf longhands, so `border` no longer adds bogus per-side `initial`
  resets after producing `border-width`/`border-style`/`border-color`.

Focused rerun results:

| Entry | compiled checksum | managed checksum | status |
|---|---:|---:|---|
| `htmlLayoutCssDetailsBench`, 1 iter | 7,337,075,037 | 7,337,075,037 | match |
| `htmlLayoutMainCascadedLengthPresenceBench`, 1 iter | 22,008,223 | 22,008,223 | match |
| `htmlLayoutMainStylePartsBench`, 1 iter | 1,105,600,000,004,560 | 1,105,600,000,004,560 | match |
| `htmlLayoutFlowSecondChildGrandchildSummaryBench`, 1 iter | 1,000,003,881,750 | 1,000,003,881,750 | match under default tagged floats |

The CSS/cascade value-classification bug is fixed. The old second-root-child
grandchild height mismatch no longer reproduces under default tagged floats;
retest broader HTML layout rows before declaring full layout parity because the
compiled path still uses the deterministic font-cache stub.

Latest direct-layout diagnostics narrowed the height bug without the HTML parser
or stylesheet parser in the entry. The reduced source list still includes
`ParserCombinators.fs`; omitting it leaves parser helper captures unresolved in
the closed source bundle. `Array2D.create` and two-dimensional indexing now
lower as F# data (`cols`, flat F# array), which removes the previous
`Array2D.create` capture blocker from `CssParser`/SVG-table source. A separate
compiler bug was also fixed: a local/top-level helper named `append` was being
treated as unqualified `List.append`, so direct mutable-DOM construction lost
children. Bare `append` now lowers as list append only when the argument shapes
prove list semantics; qualified `List.append` remains supported.

Focused direct-DOM/style checks:

| Entry | compiled checksum | managed checksum | status |
|---|---:|---:|---|
| `directMutableDomTreeSummaryBench`, 1 iter | 2,002,000,020,222 | 2,002,000,020,222 | match |
| `directInlineStyleSizeBench`, 1 iter | 100,740,400,000,000,301 | 100,740,400,000,000,301 | match |
| `directInlineStyleHeightClampBench`, 1 iter | 400,000,400 | 400,000,400 | match |

The remaining direct-layout mismatch turned out to be tied to the raw-float
intrinsics experiment, not direct DOM construction, inline-style cascade,
`MaxHeight=None`, or the height clamp expression in isolation. The old
default-raw direct layout tree summary moved from an empty-child symptom to a
real vertical layout mismatch:

| Entry | compiled checksum | managed checksum | status |
|---|---:|---:|---|
| `directBlockTreeSummaryBench`, 1 iter | 4,463,450,074,972,126 | 4,467,000,074,979,006 | child boxes present, heights still wrong |
| `directBlockVerticalMetricsBench`, 1 iter | 260,000 | 1,750,710,970,600 | root/child heights zero; second child y is `26.0` vs `97.0` |

Decoded vertical metrics are packed as root height, first child height, second
child y, and second child height at one decimal place. Managed is
`175.0 / 71.0 / 97.0 / 60.0`; CPS is `0.0 / 0.0 / 26.0 / 0.0`. This confirms
that style and children reach layout, but the full `layoutIncrementalWithBidi`
path loses child box heights before block-flow accumulation.

The current default is therefore tagged-float lowering, with raw-float
intrinsics opt-in via `JS_FSHARP_RAW_FLOAT_INTRINSICS=1`. Under the default tagged
path, the reduced direct layout bundle now matches managed .NET for the detailed
direct-block parity probe:

| Entry | HighLang lower | compile | run | speed | compiled checksum | managed checksum |
|---|---:|---:|---:|---:|---:|---:|
| `directBlockDetailedParityFlagsBench`, 1 iter | 158.093s | 273.239s | 10.446ms | 95.73/s | 524,287 | 524,287 |

The default tagged run compiled `layoutIncrementalWithBidi` with a
113,200-byte frame, 101,691 codegen blocks, and 1.11M structured-flatten calls.
Total compile time was about 273s for one iteration, with
`Cascade.valueToStyle` still large at a 36,848-byte frame, 16,026 codegen
blocks, and 236k flatten calls in this source bundle. The opt-in raw-float path
still exposes shape inference holes in local helpers and branch results; one
diagnostic detailed-parity run produced checksum `98,695` instead of `524,287`
and compiled larger/slower at about 10.03MB/124k labels/702s. Keep raw floats
as a representation experiment until the remaining local numeric inference and
branch adaptation bugs are fixed.

Latest full-layout compile-speed checkpoint:

| Entry | HighLang lower | compile | run | speed | checksum |
|---|---:|---:|---:|---:|---:|
| `htmlLayoutCaseAPackBench`, 1 iter | 158.956s | 246.548s | 39.977ms | 25.01/s | 298,258,306,658 |

This entry packs case A at 360px and 420px; managed packs to the same
`298,258,306,658`, so the closure-conversion change did not move semantics.
The compile-speed baseline for the same source slice was roughly
`lowerMs=162.407s`, `compileMs=274.087s`, `cps=199.160s`, with
`closureConvert=100.369s`. Caching the pure `definedVarsTerm` and
`freeVarsTerm` closure-conversion analyses by Core term identity cut the latest
run to `compileMs=246.548s`, `cps=170.764s`, and `closureConvert=73.911s`.
A broader attempt to cache mutation/escaping/function-address scans regressed
closure conversion to `112.727s`, so it was removed; those scans likely need a
different representation or combined walk instead of independent memo tables.
The remaining iteration bottlenecks are still F#-to-HighLang lowering at about
159s, the 814-function CPS readoff at about 41.5s, and native codegen at about
38.2s.

Compile time is still dominated by HighLang construction, closure conversion,
CPS/LowIR lowering, and native codegen. The codegen-scale fix in this checkpoint
removed repeated label-live-in computation from per-function safepoint analysis
and made the 749-function layout bundle finish codegen; `layoutIncrementalWithBidi`
still generated a 167,328-byte frame, 144,844 codegen blocks, and 1.58M
structured-flatten calls, so it remains the next code-shape hotspot.

Status: the current completed parser rows clear the 70% .NET yardstick with
stable checksums, and CSS parse is semantically correct on the completed
1/20/100/220 iteration probes (`1,868` per parse). The older CSS parse
checksum-0 row was invalid: typed F# lexer chars were lost, so
`StringBuilder.Append(char)` fell through the wrong stringification path and
`@media` tokenized as `"medi"`. That is fixed by preserving lexer helper char
shapes and lowering scalar `string`/`.ToString()` through F# string builtins
instead of JS array join.
The remaining CSS parse blocker is runtime pressure: `parseCssShapeBench css
500` compiles and then exits `139`. Code shape is still not "done": CSS is
large enough to justify continued F#/JS semantic separation, linear CPS, LowIR,
label, stack-map, and disassembly inspection before chasing small runtime
deltas. The latest default row includes
conservative direct-call return-root inference, live caller-save pruning,
literal-shift and literal-ALU immediate instruction selection, LowIR private SMI
field-update folding, LowIR compare-result branch substitution, scalar raw-bool
branch lowering, per-function exception-chain slot pruning, LowIR literal atom
forwarding, raw private union-tag codegen, direct-call register arguments,
compact GC stack-map/root-frame metadata materialization, exact call root frames,
F# aggregate allocation as a non-JS LowIR node, JS Array ABI `len/get/push`
fast paths, F# `StringBuilder` shape with tagged-char buffer join, unchecked
private list projections only after source/loop cons proof, fresh heap-ref
`HeapStore` guard elision, a shared allocation GC trampoline helper,
literal call-value loads that avoid address-slot patches,
direct signed-immediate GC root-frame stack stores,
HighLang/CPS/LowIR truthiness boundary guards,
direct F# string-literal predicate branches,
raw string-predicate RAX branch lowering, compact string-predicate `setcc`
materialization, fresh F# packed-aggregate field forwarding, compact F# packed
aggregate header/root-mask stores, compact push-built exact GC bitmap frames,
direct root-frame previous-pointer loads, push-based stack alignment padding,
allocation slow-path live caller-save pruning, shared GC helper RBX
preservation, local RA stack-slot/register reuse, explicit CPS `int`/`int32`
W32 shapes with W64 sign-extension at tagged/64-bit boundaries, signed W32
`idiv`/`irem` codegen, typed generic `option`/`list`/array element-shape
propagation, and top-level declared return-shape seeding for recursive typed
helpers. The tested linear
loop-invariant string-length hoist stays opt-in because parser A/B did not show
code-size or throughput value. The latest checkpoint also includes typed F#
`CharValue` lowering, tupled `Convert.ToByte(string, radix)` method-argument
expansion, F# scalar string builtins, lexer `peek`/`advance` char preservation,
F# record update lowering, named-closure lowering instead of raw `HL.Lambda`,
and targeted `Option`/`Array`/`List`/`ResizeArray`/ordinal `IndexOf` coverage.
That is correctness/coverage for F# source semantics, not permission to treat
arbitrary ints or JS values as chars, booleans, arrays, or strings.

### Typed Raw Float Checkpoint

The current CPS float experiment adds an explicit `RawFloat64Value` shape for
typed F# float64 bits while keeping `FloatValue` as the tagged JS/F# number
value. Tagged lowering is the default; raw float lowering is opt-in with
`JS_FSHARP_RAW_FLOAT_INTRINSICS=1`. The important invariant is that raw floats are
local typed F# values: they must be boxed when stored in F# aggregate slots or
JS arrays, unboxed on shaped reads, and adapted at direct F# call boundaries
when the caller and callee disagree on `RawFloat64Value` versus `FloatValue`.

The bug found during the experiment was exactly a boundary bug, not a source
benchmark shortcut: `scaledGuarded` inferred a raw parameter but called `scaled`
with a tagged value, and `float[]` assignment stored raw bits directly into a
root F# array slot. The fix carries inferred top-level function parameter
shapes in `LowerEnv`, adapts known direct-call arguments, and makes F# array
stores value-shape-aware.

Focused checks now pass:
`--check-fsharp-float-ops`, `--check-fsharp-equality`, `--check-fsharp-signedness`, and
`--check-fsharp-lanes`. `--check-fsharp-float-ops` explicitly exercises both the
default tagged path and opt-in raw path. Text-stack float microprobes have
stable checksums with `JS_FSHARP_RAW_FLOAT_INTRINSICS=1` and with the default
tagged path; examples from 100,000-run microprobe commands:

| Probe | Raw opt-in elapsed | Tagged default elapsed | checksum |
|---|---:|---:|---:|
| `textEngineFloatArrayMaxProbeBench` | 0.421ms | 0.436-0.791ms | 56,056,056 |
| `textEngineFloatRecordProbeBench` | 0.417-0.460ms | 0.355ms | 56,000,000,000 |
| `textEnginePositionedGlyphFloatProbeBench` | 0.363ms | 0.256ms | 22,000,056,000 |
| `textEngineFloatAccumLoopProbeBench` | 0.591ms | 0.365ms | 233 |

These are tiny code-shape probes, not representative text-layout throughput.
Use them to guard representation boundaries while moving larger text/layout
components into F# CPS.

### Immutable Field/Length Value Numbering Checkpoint

Status: covered by the existing default-on LowIR pure primitive CSE; no new
source-shaped rewrite was added.

LowIR value-numbering already canonicalizes atom aliases before building pure
primitive keys, so repeated private immutable F# field reads and repeated
F#/JS string length reads in the same effect segment reuse the earlier result.
It clears that table across calls, stores, allocation pointer changes, JS
property/array effects, and control joins unless a separate pass carries an
explicit fact. That is the intended contract: immutable/private reads can be
shared locally, but broad cross-effect CSE still needs ownership/effect proof.

`test-cps/LowIROptimizeTests.fs` now has focused coverage for both sides of the
contract: repeated `fsharp_private_immutable_field_get_unchecked` and
`fsharp_string_length_unchecked_value` are value-numbered through aliases
inside one effect segment, and they are not value-numbered across an effectful
private field store.

Small CPS text-stack measurements with the explicit source list from the text
matrix:

| Probe | Default CSE | `JS_LOWIR_OPT_CSE=0` | checksum |
|---|---:|---:|---:|
| `textEngineFSharpConstructsProbeBench`, 100k | 0.520ms / 192.20M/s | 0.647ms / 154.51M/s | 101,304,331 |
| `textEngineListLengthProbeBench`, 100k | 0.322ms / 310.56M/s | 0.331ms / 301.84M/s | 3 |

The larger project-expanded `textEngineShapeAsciiBench` path is currently
blocked by an unrelated lowering bug where `GetExecutingAssembly` is captured
into `<main>` without a binding. Do not read the microprobe wins as whole-stack
throughput until that path is fixed and remeasured.

The `Cascade.valueToStyle` slice now compiles and executes through F# CPS with
managed checksum parity for the 10-iteration benchmark. The parity work found
two concrete F#/JS semantic-shape bugs: `string.TrimStart('#')` was previously
lowered as JavaScript whitespace `trimStart()`, so hex colors kept their `#`
and failed length dispatch; and a local `let f x = function ...` helper lowered
as a one-argument function returning a match lambda while call sites passed two
arguments, making border side colors fall back to `currentColor`. The current
checkpoint fixes typed char trim overload lowering in CPS and makes
`parseColorWithCurrent` an explicit two-argument helper. A tuple-parameter
source-shape cleanup for `Specificity.add` removed the generated `b1/b2/c1/...`
undefined warnings. Remaining cold warnings in this wide slice are `Groups`,
`Matches`, `Style`, `cast`, `contains`, `empty`, and `tryPick`, from
regex/list/qualified-union paths outside the hot benchmark coverage.

The `TextLayout` slice now compiles and executes through F# CPS with managed
checksum parity for the 10-iteration combined probe and focused transform,
segment, break-word, case, and legacy-line probes. This is a measured-run layout
slice with a deterministic `FontCache` stub, not the real text shaper boundary.
It exposed more F#/JS semantic debt: `for c in text` must enumerate string chars
with a `CharValue` binder, `String.Split(char[], StringSplitOptions)` needs F#
multi-delimiter/remove-empty semantics, F# `String.concat` over arrays/lists
must not call JS `Array.join`, and list `@`/`List.take` need F# list lowering.
The current row is still slow versus .NET, so use it as coverage and future
benchmark surface, not as a performance claim.

The combined `htmlTextLayoutBench` slice now runs hardcoded HTML through
`HtmlParser.parse`, DOM text segment collection, synthetic text measurement,
and `TextLayout.layoutSegmentsWithBreak`. It matches .NET at 1/2/5/10/1000
iterations; the 1,000-iteration checksum is `420,833,172`. The parity bug was
above layout: unordered segment checksums hid delayed block newlines. Ordered
segment/newline probes showed CPS was effectively ignoring matching close tags
around `Some name = stopTag`. The parser now uses an explicit option match at
that site, option construction preserves `OptionValue` shape, and option
equality compares `Some` payloads.

The first `../text` stack slices now stay in place and enter CPS through source
inputs or `../text/engine/Text.Engine.fsproj`. The project-file path expands
explicit `ProjectReference` and `Compile` items, then source-level entry DCE
keeps the current `Text.Engine` probes down to the requested reachable bindings.
That works for correctness, but full project expansion currently costs about
22s of lower/parse time even when the reachable slice is tiny, so fast
iteration should still use a narrow source list when possible. Coverage so far:
`textEngineRangeBench` exercises public `advanceAt`/`measureRange` over a
synthetic `ShapedText` and matches .NET at 1,000,000 iterations; the metrics
probe exercises `TextFont`, nested `Shaper.ParsedFont` records, negative
metrics, and the public font metric helpers through `Text.Engine.fsproj`. The
metrics probe found a backend bug: compact F# aggregate SMI field loads were
zero-extending 32-bit slots before signed untag/widening, so `Descender = -500`
became a large positive value. SMI field-get codegen now sign-extends the
loaded 32-bit slot, with regression coverage in the F# aggregate tests.
The latest focused rerun keeps checksums stable. `Text.Engine` range/advance is
about 39% of .NET and is dominated by repeated field/string-length/control
traffic in the range helpers. `Text.Engine` metrics is about 26% of .NET; a
paired run with `JS_LOWIR_OPT_SMI_REPACK=0` dropped from `3.88M/s` to
`3.51M/s`, so the generic SMI repack fold is a real code-shape win. The
remaining low dump still spends most of its time crossing tagged SMI fields,
raw ints, tagged F# float helper calls, and `number_to_int_raw`.

## Non-Negotiables

- F# arrays, lists, tuples, records, DUs, options, and maps are normal F# data.
  Do not lower them to JS arrays or DOM hidden-slot objects.
- `ResizeArray<T>`/builder lowering is still representation debt: current CPS
  lowering uses a private JS-array-backed vector path. Do not confuse that with
  F# `T[]` or list representation, and do not expose JS array semantics through
  normal F# data.
- DOM/shared JS-F# objects, shared globals/prototypes, exported callbacks, and
  registered runtime builtins are pinned ABI contracts.
- Parser benchmarks and tiered-up JS CPS are open-world. Whole-program rewrites
  stay off until an explicit `ProgramOptimizationContract` marks private data
  and pinned boundaries.
- Serious local optimization belongs in linear CPS, LowIR, and codegen unless
  CPS has exact typed/source evidence.

## Keep Tracking

| Topic | Stage | Next useful signal |
|---|---|---|
| Hot parser code shape | Linear CPS, LowIR, codegen | Biggest CSS/HTML functions no longer show obvious branch/copy/spill bloat. |
| Branch/control lowering | LowIR, codegen | Compare/branch chains use sane fallthrough and avoid materialized bools where possible. LowIR currently recovers 1,652 CSS and 239 HTML compare branches in default parser rows. |
| Functional CPS/join-point shape | Linear CPS | Predicate branches and one-shot joins are normalized before LowIR instead of recovered from nested expression shape. Current linear predicate-sinking, continuation-parameter-pruning, and loop-invariant-string-length experiments stay opt-in after mixed/no-op A/B results. |
| Private F# aggregate/state scalar replacement | Linear CPS | Parser/layout records and DUs lose redundant alloc/store/load traffic with ownership/effect proof. |
| Private collection producer/consumer fusion | Linear CPS, runtime helpers | Short-lived builders, `ResizeArray`, `Seq.toArray`, and arrays lose unobserved copies without changing F# semantics. |
| Collection element shapes | F# lowering | `OptionValue`, `ArrayValue`, and `ListValue` now carry element shape for typed F# sources. Remove remaining compatibility fallbacks and type `MapValue`/`ResizeArray` paths more precisely. |
| CSS parse heap/GC pressure | Runtime, Linear CPS, LowIR | `parseCssShapeBench css 500` completes compilation instead of semantic failure, then exits `139`; 1/20/100 checksums are correct. |
| Exact GC root publication | LowIR, codegen | May-GC paths use compact stack maps and publish only live GC values. |
| F# coverage blockers | F# lowering | Parser/layout source compiles without benchmark-specific rewrites. |

### Local RA Register Reuse and `MemCopy` Clobber

Status: default-on again after fixing inline `MemCopy` operand staging. Opt out
with `JS_CODEGEN_LOCAL_RA_REG_REUSE=0` for diagnostics.

The CSS checksum regression was not a parser optimization. The first media query
in the managed CSS fixture has length `33`; before the fix, local RA register
reuse made the CPS path see length `6` (`"screen"` only), which dropped CSS
shape from `934,000` to `920,500` over 500 parses. Bisection on
`parseCssFirstMediaQueryLengthBench` found:

| Variant | media query length |
|---|---:|
| previous default with unfixed `MemCopy` | 6 |
| `JS_CODEGEN_LOCAL_RA=0` | 33 |
| `JS_CODEGEN_LOCAL_RA_RELEASE=0` | 33 |
| `JS_CODEGEN_LOCAL_RA_REG_REUSE=0` | 33 |
| `JS_CODEGEN_LOCAL_RA_STACK_REUSE=0` | 6 |
| `JS_CODEGEN_LOCAL_RA_COPY_COALESCE=0` | 6 |
| `JS_LOWIR_OPTIMIZE=0` | 6 |
| `JS_FSHARP_INLINE_PARSER_TOKEN_HELPERS=0` | 6 |

That bisection implicated register reuse because it kept later `MemCopy`
operands in `RDI`/`RSI`. The actual bug was the inline `MemCopy` lowering:
`rep movsb` requires `RDI`, `RSI`, and `RCX`, and codegen loaded the destination
into `RDI` before reading the source and length operands. Those fixed machine
registers are allocatable homes, so the primitive clobbered live operand values.
The fix stages all operands into non-allocatable scratches first, then moves to
`RDI`/`RSI`/`RCX` immediately before `rep movsb`. Full CPS tests pass with
local RA register reuse default-on, and parser checksum rows are correct again:
CSS `934,000`, HTML parse `5,209,500`, HTML tokenize `1,806,000`.

## Recent A/B Notes

### OpenType/Text Source Shortcuts Removed

Status: named OpenType/Unicode/Shaper lowering has been removed from
`FSharpLayoutCompiler`.

The previous reader/writer bridge made `OpenType.Binary.R` and
`OpenType.Binary.W` special compiler values, with bespoke lowering for methods
such as `u16`, `tag`, `bytes`, `reserve16`, and `patch32`. That let benchmarks
run before F# class/member bodies were compiled, but it hid real frontend work
and made OpenType source semantics mean something different from ordinary F#.
The same cleanup removed named `Unicode.Ucd.*`, `Unicode.TrieReader.*`, and
`Shaper.Unicode.Scripts.*` source-body/return-shape substitutions. Runtime
`fsharp_ucd_*` builtins may still be useful behind an explicit ABI boundary, but
F# source names are no longer silently remapped to them.

The remaining valid optimization surface is generic: typed `byte[]` storage,
width-aware integer lowering, source-proven range facts, string construction,
and ordinary F# class/member lowering. OpenType reader benchmarks that still
call `OpenType.Binary.R/W` now require the compiler to understand the source
implementation instead of recognizing those names.
Current UCD/shaper probes that touch embedded data now fail at the real .NET
reflection/resource boundary (`GetExecutingAssembly`) instead of passing
through hidden compiler substitutions.

Focused direct `byte[]` probes after the generic LowIR cleanup:

| Probe | Iterations | CPS | .NET | compiled/.NET | checksum |
|---|---:|---:|---:|---:|---:|
| direct byte array index/sum | 50,000,000 | 645.87M/s | 490.04M/s | 131.8% | 3,750,005,931,250,000 |
| direct byte array u16 assembly | 50,000,000 | 410.71M/s | 343.20M/s | 119.7% | 6,251,576,950,000,000 |

These rows are plain F# `byte[]` indexing and big-endian assembly. They do not
use `OpenType.Binary.R/W` semantics. LowIR now proves the modulo ranges for
power-of-two lengths, rewrites the direct index to
`fsharp_byte_array_get_u8_unchecked`, and turns `% 8`/`% 4` into `and` masks
when non-negative range facts prove that signed remainder has unsigned-mask
semantics. LowIR also records bounded results for typed byte and char reads and
erases `x << 32 >> 32` sign-clean pairs only when range facts prove `x` is a
non-negative signed-32 value, or when the source is an in-range literal. With
`JS_LOWIR_OPT_SIGN_CLEAN=0`, the index row drops to `380.19M/s` and the `u16`
row drops to `287.97M/s`; with `JS_LOWIR_OPT_BYTE_ARRAY_LANES=0`, the `u16` row
drops to `263.57M/s`. These are focused `byte[]` microbenches, so the
above-.NET rows are useful code-shape signals, not evidence that the full text
or layout stack is already above .NET.

Current byte-lane broadening checkpoint: LowIR now folds adjacent unchecked
F# `byte[]` reads into generic big-endian `u16` and `u32` lane reads when the
array is the same, the indices are consecutive, and the byte/shift/or/index
temporaries are dead. This is a typed lane rule over unchecked byte reads, not
an OpenType source-name shortcut. The `u32` recognizer also accepts the
typed-CPS `uint32 data.[i]` clean mask shape (`&&& 0xffffffff`) that appears
between byte widening and the shifts.

Follow-up correctness fix: fresh `byte[]` single-byte forwarding now preserves
the physical constructor's `u8` truncation. Literal fields forward as
`value && 0xff` (`300` becomes `44`, `-1` becomes `255`), while nonliteral
fields forward only when range facts prove the value is already in `0..255`;
otherwise the byte read is left materialized. Focused LowIR coverage now checks
the normalized literal case.

Focused CPS A/B, 20,000,000 iterations, explicit sources
`../text/opentype/Binary.fs` and
`experiments/fcs-renderer/src/FSharpOpenTypeCoreBench.fs`:

| Probe | Default | `JS_LOWIR_OPT_BYTE_ARRAY_LANES=0` | checksum |
|---|---:|---:|---:|
| `openTypeByteArrayU16Bench` | 47.995 ms / 416.71M/s | 67.558 ms / 296.04M/s | 1,000,630,780,000,000 |
| `openTypeByteArrayU32Bench` | 84.178 ms / 237.59M/s | 191.034 ms / 104.69M/s | 4,296,336,960,000,000 |

`--dump-low-layout-entry-many openTypeByteArrayU32Bench ...` confirms the real
CPS-lowered source now contains one `fsharp_byte_array_get_u32_be_unchecked`
instead of four `u8_unchecked` reads and three shifts/ors. Focused LowIR tests
cover `u16`, `u32`, the F# full uint32 clean-mask shape, live-intermediate
rejection, and opt-out behavior. `--check-fsharp-lanes` passes. The higher-level
`OpenType.Binary.R` class reader entry is not a valid current measurement path
because both project-reference and explicit-source runs fail during lowering
with `Variable 'R' used but not defined in func '<main>'`.

### F# Array Facts and W32 Branches

Status: fresh private F# array facts are default-on where the IR already proves
non-escaping aggregate ownership; known-length raw reads are implemented;
W32 direct compare branches are implemented but opt-in.

Linear CPS now treats `fsharp_array_get_index*` and `fsharp_array_len_smi` like
fresh F# aggregate projections/length reads only when the aggregate is locally
fresh and non-escaping. LowIR also knows that F# array element gets can forward
from `LetFSharpPackedAggregate` facts, with root-bearing aggregates kept as GC
lifetime boundaries. When a fresh array length is known but the index range is
not, LowIR rewrites the read to `fsharp_array_get_index_raw_known_length`; when
the index range is proven in-bounds, it rewrites to the existing unchecked raw
read. This does not apply to shared arrays, JS arrays, or pinned ABI data.
Linear fresh-aggregate projection coverage now also includes
`fsharp_array_get_index_raw_known_length` when both the index and length are
literal and the known length matches the fresh constructor slot count. This is a
contract/coverage fix for the internal known-length read form; current CPS
frontend lowering does not emit that builtin directly, so it was verified with
focused linear tests and the CPS layout compiler build rather than treated as a
broad layout speed claim.
Focused linear/LowIR tests cover scalar element forwarding, length forwarding,
known-length checked reads, and range-proven unchecked reads. The direct
OpenType byte-array probes now hit this generic path; the higher-level reader
probes are dominated by scalarization, fixed source data, or tag string
construction.

Codegen can also direct-branch W32 `ICmp`/`ICmpU` raw-bool compares using
32-bit `cmp r32, r32` condition encodings. The gate is intentionally off by
default: set `JS_CODEGEN_DIRECT_COMPARE_BRANCH_W32=1` to test it. Sequential
5,000,000-iteration `openTypeBinaryReaderBench` A/B was stable but not a win:
W32 direct branch on measured `1642.204 ms / 3,044,688.54/s`, while W32 direct
branch off measured `1635.240 ms / 3,057,655.15/s`, with checksum
`137521952500000` in both runs. The correctness path is covered by signed and
unsigned W32 branch tests plus the CPS signedness self-check.

### `MemCopy` Operand Staging

Status: default-on correctness fix and local-RA unlock.

This is not a semantic parser optimization. It fixes the lowering contract for
an inline LowIR primitive that uses fixed x64 registers. The old row with
register reuse disabled was correct but left throughput on the table:

| Entry | Before fix | After fix |
|---|---:|---:|
| CSS `parseCssShapeBench` | 420,707 / 1,521 / 262.70/s | 405,768 / 2,176 / 354.28/s |
| HTML `parseHtmlShapeBench` | 69,954 / 303 / 848.79/s | 68,143 / 358 / 1,384.25/s |
| HTML `tokenizeHtmlBench` | 37,397 / 195 / 1,959.86/s | 37,603 / 223 / 2,301.67/s |

The speedup is mostly from safely re-enabling local RA register reuse. The
important compiler rule is broader: every inline primitive that needs fixed
machine registers is a mini calling convention. It must either stage operands
away from allocatable homes before clobbering those registers, or make clobbers
explicit to RA/codegen.

### Fresh Heap-Ref Store Guard Elision

Status: default-on code-shape keeper.

Manual allocation lowerings for boxes and closures still use
`LetAllocPtr -> heap_ref_from_abs_ptr -> HeapStore` sequences. Generic
`HeapStore` used to guard every destination by testing `ptr & 7` before the
store. That is correct for arbitrary heap-store pointers, but redundant for a
heap ref freshly derived from the current absolute allocation pointer. Codegen
now tracks those fresh heap refs as a local fact and emits direct
`[heapBase + ref + offset]` stores for them. Root classification stays
unchanged: the converted heap ref is still a GC root when live across a
safepoint, and `LetHeapLoad` remains guarded.

Coverage: full CPS tests passed with `JS_SNAPSHOT_AUTO=0`, including the
existing low-limit `heap_ref_from_abs_ptr` rooting case and a new code-shape
assertion that the old destination-tag guard is absent for fresh stores.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 405,768 / 2,176 / 351.48/s | 403,138 / 2,176 / 362.81/s |
| HTML `parseHtmlShapeBench` | 68,143 / 358 / 1,326.53/s | 66,897 / 358 / 1,329.64/s |
| HTML `tokenizeHtmlBench` | 37,603 / 223 / 2,221.00/s | 37,079 / 223 / 2,212.07/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. Interpretation: keep for code shape. It removes obviously dead
checks from fresh object initialization and applies to both F# and JS CPS paths
that lower through the same LowIR allocation/store nodes.

### Shared Allocation GC Trampoline Helper

Status: default-on code-shape keeper, not a measured throughput win.

The fused allocation nodes and explicit `LetAllocPtr` checks still need exact
per-site root-home stores and bitmap-frame metadata. However, every taken
allocation slow path also carried the same invariant sequence for calling the
managed GC trampoline: save the frame stack pointer, load the entry frame, pass
the bitmap-frame stack pointer, align `RSP`, call the trampoline, and restore
`RSP`. The labeled CFG codegen path now emits that invariant call sequence once
as `__cps_gc_trampoline_call`; allocation sites still publish their own exact
stack map and then `call` the helper. Because the helper call itself pushes a
return address above the bitmap frame, it passes `RSP + 8` to the trampoline.

Coverage: `dotnet build test-cps/Test.fsproj --no-restore` passes, full
`JS_SNAPSHOT_AUTO=0 dotnet run --no-build --project test-cps/Test.fsproj`
passes, low-GC-limit live/dead/multiword bitmap cases pass, and a new shape
test compiles three allocation sites and asserts one shared GC trampoline
`CallRaxSlot`.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 403,138 / 2,176 / 362.81/s | 393,592 / 2,177 / 350.27/s |
| HTML `parseHtmlShapeBench` | 66,897 / 358 / 1,329.64/s | 65,262 / 359 / 1,313.01/s |
| HTML `tokenizeHtmlBench` | 37,079 / 223 / 2,212.07/s | 36,389 / 224 / 2,173.47/s |

The CSS after row uses a second locked-snapshot sample; the first sample was
`344.20/s` with identical `393,592` bytes and checksum. Checksums stayed
stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize `1,806,000`.
Interpretation: keep for code shape while continuing to treat speed as flat to
slightly down/noisy. It removes about 9.5 KB from CSS by factoring duplicated
cold slow-path call code and should apply equally to F# and JS CPS allocation
paths.

### Literal Call Values Avoid Address Slots

Status: default-on code-shape keeper.

Generated-code inspection of `parseColorValue` showed small ordinary arguments
to registered builtins such as substring offsets/lengths being loaded through
`MovAddrSlot`. That path is correct for literal indirect call targets because
the loader can patch nearby executable addresses, but it is wrong-shaped for
ordinary values: `9` should be `mov ecx, 9`, not a 10-byte `movabs` patch slot.
Codegen now keeps true indirect call targets on `loadCallTargetTo`, while
registered builtin arguments and JS `this`/argument values use ordinary
`loadAtomTo` through `loadCallValueTo`.

Coverage: `dotnet build test-cps/Test.fsproj --no-restore` passes, full
`JS_SNAPSHOT_AUTO=0 dotnet run --no-build --project test-cps/Test.fsproj`
passes, and parser checksums stay stable.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 393,592 / 2,177 / 350.27/s | 391,797 / 2,177 / 365.85/s |
| HTML `parseHtmlShapeBench` | 65,262 / 359 / 1,313.01/s | 65,147 / 359 / 1,235.12/s |
| HTML `tokenizeHtmlBench` | 36,389 / 224 / 2,173.47/s | 36,299 / 224 / 2,370.13/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. Interpretation: keep for code shape. Throughput is mixed/noisy,
but the generated code is plainly more normal and the distinction applies to
both F# and JS CPS paths without changing any F# data representation.

### Direct GC Root-Frame Immediate Stores

Status: default-on code-shape keeper.

Generated-code inspection after literal call-value cleanup still showed the
bitmap root-frame header materializing constants through `RDX` and then storing
them to the temporary frame. Codegen now emits
`mov qword [rsp+disp], imm32` for frame metadata when x64 sign-extension
preserves the exact 64-bit value. This handles the bitmap-frame sentinel
`-1`, negative stack base offsets, small slot counts, and small bitmap words
without changing the stack-map format. Unsigned bitmap words above
`Int32.MaxValue` still fall back to the old register materialization path
because the x64 memory-immediate form sign-extends.

Coverage: `dotnet build test-cps/Test.fsproj --no-restore` passes, full
`JS_SNAPSHOT_AUTO=0 dotnet run --no-build --project test-cps/Test.fsproj`
passes, and the low-GC-limit bitmap tests still cover empty, live/dead,
multiword, branch, direct-call, and shared-trampoline cases. The focused shared
GC trampoline shape test drops from `780` to `750` bytes.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 391,797 / 2,177 / 365.85/s | 378,439 / 2,177 / 358.98/s |
| HTML `parseHtmlShapeBench` | 65,147 / 359 / 1,235.12/s | 62,865 / 359 / 1,188.63/s |
| HTML `tokenizeHtmlBench` | 36,299 / 224 / 2,370.13/s | 35,018 / 224 / 2,291.39/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. Interpretation: keep for code shape. It removes another
`13,358` bytes from CSS (`3.4%`) and about `3.5%` from the HTML parser entries.
Throughput moved down in this sample but remains above the 70% .NET yardstick,
so treat speed as noisy/neutral until we have a code-shape-normal baseline.

### Raw String Predicate RAX Branches

Status: default-on code-shape keeper.

Generated CSS around `fsharp_string_starts_with_lit` still had the caller
branching on the raw `0/1` result through the JS-bool branch path:
`or rax, 4; cmp rax, 4`. LowCodeGen now routes F# string predicate helpers
through `CaseRawBool` and, for fresh primitive results in `RAX`, selects a
zero-test branch directly. This does not change the helper result convention or
F# string representation; it only avoids the wrong branch shape after the
predicate.

Coverage: full `test-cps` passes. The focused
`string-predicate-rax-bool` shape test compiles a
`fsharp_string_starts_with_lit` branch and shrinks from `278` to `274` bytes
with the direct primitive branch path enabled. Parser disassembly now shows
`test rax, rax; je` after the string predicate materialization instead of a
JS-bool branch.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 378,439 / 2,177 / 358.98/s | 378,079 / 2,177 / 370.50/s |
| HTML `parseHtmlShapeBench` | 62,865 / 359 / 1,188.63/s | 62,850 / 359 / 1,215.07/s |
| HTML `tokenizeHtmlBench` | 35,018 / 224 / 2,291.39/s | 35,013 / 224 / 2,379.13/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. Interpretation: keep, but do not oversell it. Code shrinks only
`360` bytes on CSS and barely moves HTML; throughput moved up in this sample
but is within the parser noise band. The remaining obvious opportunity is a
direct string-predicate branch generator that avoids materializing `RAX` at all.

### Compact String Predicate `setcc` Materialization

Status: default-on code-shape keeper.

The F# literal string predicate helpers already zero `RAX` before testing their
comparison result and writing `AL` with `sete`. The old helper bodies then
emitted `movzx rax, al`, which is redundant because `xor rax, rax; sete al`
already leaves `RAX` as a canonical raw `0/1`. Codegen now omits that
zero-extension in the literal string predicate helpers. This is still only a
helper ABI fact for raw `0/1` predicate results; it does not turn F# values into
JS booleans and does not change generic JS truthiness handling.

Coverage: full `test-cps` passes, including GC bitmap, string builtin, F#
aggregate, array builtin, and local RA suites. The focused
`string-predicate-rax-bool` shape test now shrinks from `274` to `270` bytes.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 378,079 / 2,177 / 370.50/s | 377,815 / 2,177 / 359.82/s |
| HTML `parseHtmlShapeBench` | 62,850 / 359 / 1,215.07/s | 62,838 / 359 / 1,159.58/s |
| HTML `tokenizeHtmlBench` | 35,013 / 224 / 2,379.13/s | 35,009 / 224 / 2,268.56/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. Interpretation: keep for code shape, not as a speed claim. It
removes a plainly redundant instruction from each matching helper body, while
this single parser sample moved down inside the current throughput noise band.

### F# Packed Aggregate Field/Header Cleanup

Status: default-on code-shape keeper.

Generated-code inspection of `parseConicGradient` showed small F# aggregates
being allocated with overly large header/root-mask materialization and, in one
CSS case, an immutable private field read from a known fresh F# packed
aggregate. LowIR now forwards immutable field reads from `LetFSharpPackedAggregate`
only inside the current effect segment, clearing the fact across calls/stores
and control joins. Codegen also stores the F# aggregate header and root mask
with direct 32-bit memory-immediate stores instead of `mov imm64; mov [mem],
eax` pairs.

This is F# aggregate-specific. It uses `LetFSharpPackedAggregate` and
`fsharp_private_immutable_field_get*`; it does not infer anything from JS
arrays, DOM/shared objects, mutable field reads, or JS truthiness. LowIR trace
on the current CSS parser row reports `fsharpAggFields=1` and
`deadFsharpAggs=0`; HTML reports no aggregate field-forwarding hits. The byte
win is therefore mostly the backend header/root-mask instruction selection.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 377,815 / 2,177 / 359.82/s | 372,067 / 2,177 / 360.44/s |
| HTML `parseHtmlShapeBench` | 62,838 / 359 / 1,159.58/s | 61,920 / 359 / 1,182.56/s |
| HTML `tokenizeHtmlBench` | 35,009 / 224 / 2,268.56/s | 34,613 / 224 / 2,277.75/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. Interpretation: definite keep for code shape. It removes `5,748`
CSS bytes, `918` HTML parse bytes, and `396` HTML tokenizer bytes with labels
unchanged. Throughput moved slightly up in this sample, but treat that as noise
until repeated after larger code-shape changes.

### Compact Push-Built GC Bitmap Frames

Status: default-on backend code-shape keeper.

Generated-code inspection kept showing the exact-root bitmap frame header as a
large repeated `sub rsp; mov [rsp+off], ...` sequence around may-GC calls.
Codegen now builds the same 64-bit frame layout with reverse-order `push`
instructions: bitmap words, word count, slot count, base offset, `RBP`, the
bitmap sentinel `-1`, and the previous frame pointer. The collector still sees
the same fields at the same offsets, and existing `popGcBitmapRootFrame`
cleanup/frame-size accounting stays unchanged.

This is safepoint-frame instruction selection only. It does not change root
liveness, root bitmap semantics, value representation, F# boolean semantics, or
JS truthiness.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 372,067 / 2,177 / 360.44/s | 327,600 / 2,177 / 365.47/s |
| HTML `parseHtmlShapeBench` | 61,920 / 359 / 1,182.56/s | 54,388 / 359 / 1,207.49/s |
| HTML `tokenizeHtmlBench` | 34,613 / 224 / 2,277.75/s | 30,363 / 224 / 2,379.24/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. This removed `44,467` CSS bytes, `7,532` HTML parse bytes, and
`4,250` tokenizer bytes, about 12% of each benchmark binary, with labels
unchanged. Treat the speed movement as encouraging but secondary; the main win
is that hot may-GC call sites now have a much more normal shape.

### Root-Frame Pop and Alignment-Pad Instruction Selection

Status: default-on backend code-shape keeper.

Generated-code inspection after push-built bitmap frames still showed cleanup
sequences materializing the current stack pointer in `R15` just to load the
previous GC frame pointer, plus repeated `sub rsp, 8` alignment pads around
calls. Codegen now loads the previous frame directly from `[rsp]` and uses
`push 0` for one-word alignment padding, leaving the existing stack cleanup byte
count and frame layout unchanged.

This is stack-layout preserving instruction selection only. It does not change
which roots are live, where bitmap-frame fields sit, value representation, F#
boolean semantics, or JS truthiness.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 327,600 / 2,177 / 365.47/s | 325,142 / 2,177 / 362.78/s |
| HTML `parseHtmlShapeBench` | 54,388 / 359 / 1,207.49/s | 53,944 / 359 / 1,200.91/s |
| HTML `tokenizeHtmlBench` | 30,363 / 224 / 2,379.24/s | 30,103 / 224 / 2,320.65/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. This removed another `2,458` CSS bytes, `444` HTML parse bytes,
and `260` tokenizer bytes with labels unchanged. Throughput moved down in this
sample, so count this as a definite small code-shape keeper and speed-neutral
until repeated larger wins make runtime movement easier to attribute.

### Allocation Slow-Path Live Caller-Save Pruning

Status: default-on backend code-shape keeper.

Generated-code inspection showed every allocation GC slow path still saving all
allocatable registers before publishing exact root homes and calling the shared
GC trampoline helper. Codegen now reuses the existing linear liveness machinery:
`LetAllocPtr` saves registers live after the binding, and small-array/F# packed
aggregate allocation saves registers live in constructor elements plus the
continuation. It saves only live non-root caller-save registers; live roots in
registers are stored to stack-map homes and reloaded after GC instead of also
being pushed/popped. This pass removed habitual `RAX` saves; the following
helper cleanup moved per-site `RBX` preservation out of JIT allocation slow
paths and into the shared helper itself.

This is not a root-liveness relaxation. Live scalar temps in caller-saved
registers are still saved; live heap roots are still published through exact
bitmap frames; F#/JS truthiness and value representations are unchanged.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 325,142 / 2,177 / 362.78/s | 315,942 / 2,177 / 372.70/s |
| HTML `parseHtmlShapeBench` | 53,944 / 359 / 1,200.91/s | 52,356 / 359 / 1,224.87/s |
| HTML `tokenizeHtmlBench` | 30,103 / 224 / 2,320.65/s | 29,431 / 224 / 2,346.61/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. This removed another `9,200` CSS bytes, `1,588` HTML parse bytes,
and `672` tokenizer bytes with labels unchanged. CSS still has `355` allocation
GC trampoline calls, but allocatable-register push signatures dropped from
`3,777` to `1,324`, and total CSS `RAX` push/pop signatures dropped from `821`
to `111`. Focused low-GC-limit coverage now includes
`alloc-slowpath-live-caller-saves on=603 off=683 saved=80 gc=1`. Treat the
throughput movement as a sample win, but keep the justification code-shape
first.

### Shared GC Helper RBX Preservation

Status: default-on backend code-shape keeper.

After allocation save pruning, every JIT allocation slow path still paid
`push rbx`/`pop rbx` solely because the shared GC trampoline helper used `RBX`
to restore pre-alignment `RSP`. The helper now preserves `RBX` internally once,
and adjusts the exact-root frame pointer it passes to the collector from
`RSP + 8` to `RSP + 16` to account for its own saved `RBX`.

This is ABI-preserving helper instruction selection. It does not change exact
root frame layout, liveness, stack-map bitmaps, F#/JS truthiness, or value
representation.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 315,942 / 2,177 / 372.70/s | 315,234 / 2,177 / 361.76/s |
| HTML `parseHtmlShapeBench` | 52,356 / 359 / 1,224.87/s | 52,234 / 359 / 1,196.90/s |
| HTML `tokenizeHtmlBench` | 29,431 / 224 / 2,346.61/s | 29,379 / 224 / 2,327.77/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. This removed another `708` CSS bytes, `122` HTML parse bytes, and
`52` tokenizer bytes with labels unchanged. CSS `RBX` push/pop signatures
dropped from `710` to `2`, leaving only the helper's own preserve/restore pair.
Throughput moved down in this sample, so count this as code-shape positive and
speed-noisy.

### HighLang/CPS/LowIR Truthiness Boundary Guards

Status: default-on correctness guard; no parser code-size change measured.

Generated-code review prompted a truthiness audit. `HighLangOptimize` used to
constant-fold branch conditions such as `HL.IfJsBool(HL.LInt n, ...)` as
`n <> 0`. That is unsafe in this shared IR if a tagged JS boolean can be
represented as an integer literal: JS `false` is `4`, while raw F#/helper
predicate booleans are `0/1`. HighLang now folds integer literals by branch
kind: `IfJsBool` folds only JS boolean tags, `IfRawBool` folds only raw `0/1`,
and `IfJsTruthy` does not infer truthiness from arbitrary integers without a
source-level proof.

CPS cleanup and LowIR had the same bad assumption in constant branch folding.
Both now fold literals by branch kind: JS-bool branches fold only tagged JS
`false`/`true`, and raw-bool branches fold only raw `0`/`1`. LowIR bool
label-param splitting may still expose a literal call-site branch, but the
literal is interpreted through the branch node that produced it; tagged JS
`false` (`4`) stays on the JS-bool false path, not a `lit <> 0` path.

LowCodeGen keeps scalar-bool zero-test lowering on the explicit raw-bool path.
Regressions now check HighLang integer folding, CPS constant branch folding,
LowIR literal branch folding, LowIR bool label-param splitting, and codegen
JS-bool branching with tagged JS `false`.

Follow-up checkpoint: the branch contract is now explicit in the IR instead of
implicit in comments and fold guards. `HL.IfJsBool` carries values already
normalized to the JS boolean representation, `HL.IfFSharpBool` carries F#
source booleans, `HL.IfRawBool` carries helper/machine scalar booleans, and
`HL.IfJsTruthy` marks JavaScript truthiness. The
split is preserved through Core, CFG, CPS, Linear CPS, LowIR, and codegen as
`*JsBool`/`CaseJsBool` and `*RawBool`/`CaseRawBool` branch nodes, while JS
truthiness lowers through explicit `js_not(js_not value)` normalization.
QuoteLang/CPS raw helper branches emit the raw-bool form; HighLang loop helper
construction now uses only the explicit domain-specific helpers. New
regressions cover HighLang, CPS, LowIR, linear-helper traversals, and the
LowerToLowIR raw branch crash found by the GC/string tests. Full
`dotnet run --no-build --project test-cps/Test.fsproj` passed.

Follow-up checkpoint: HighLang now exposes semantic-domain classification for
source-neutral, F#, JavaScript, shared ABI, runtime, and machine operations.
The same classifier is queryable from CPS, Linear CPS, and LowIR primitive
nodes via builtin names and closed JS/machine primops. This is not a full
pipeline fork and it does not replace direct metadata yet, but it gives CPS
lowering and future optimizers a tested boundary for spotting accidental JS
property/array/truthiness semantics in F#-owned code. New regression coverage
checks HighLang node/builtin classification, F#-owned semantic validation
warnings, and cross-IR primitive classification.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 315,234 / 2,177 / 361.76/s | 315,234 / 2,177 / 365.69/s |
| HTML `parseHtmlShapeBench` | 52,234 / 359 / 1,196.90/s | 52,234 / 359 / 1,215.23/s |
| HTML `tokenizeHtmlBench` | 29,379 / 224 / 2,327.77/s | 29,379 / 224 / 2,333.39/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. Code bytes and labels are unchanged; speed moved inside the
normal sample band. Count this as a semantic guard, not an optimization win.
The later LowIR follow-up stayed size-identical to the current string-literal
predicate branch row: CSS `314,333 / 1,981 / 372.76/s`, HTML parse
`52,234 / 359 / 1,220.64/s`, HTML tokenize `29,379 / 224 / 2,375.66/s`, with
stable checksums. Treat the throughput movement as sample noise; the keep is
semantic correctness.

### F# Char Shape and `Convert.ToByte` Radix Lowering

Status: default-on F# coverage/correctness fix; CSS code-shape keeper.

Generated-code inspection of `parseColorValue` showed that `string hex.[i]`
was being lowered as an int-to-string conversion through a one-element JS array
and `join`. The same path also exposed incomplete F# method-argument lowering:
`Convert.ToByte(str, 16)` kept the tupled `(str, radix)` value instead of
expanding the method arguments and performing a radix conversion. That was an
F# coverage bug, not a parser-source optimization opportunity.

F# lowering now keeps `char` values as `CharValue`, treats string indexing as
`CharValue`, converts only typed chars through `str_fromCharCode`, and expands
tupled method arguments for known `Convert` methods. `Convert.ToByte(value,
radix)` lowers through the radix parse helper. Generic `IntValue` still uses
numeric string conversion, and generic JS truthiness remains separate.

Focused smoke: `parseHexColorValueBench "#abc" 10` now returns checksum `8160`
(`170 + 187 + 204 + 255` per iteration), which caught the previous tuple leak.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 314,333 / 1,981 / 375.53/s | 312,226 / 1,954 / 370.51/s |
| HTML `parseHtmlShapeBench` | 52,234 / 359 / 1,225.19/s | 52,478 / 332 / 1,110.09/s |
| HTML `tokenizeHtmlBench` | 29,379 / 224 / 2,405.28/s | 29,623 / 197 / 2,102.21/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. CSS `parseColorValue` shrank from `7,136` bytes in its largest
label span to `5,668`; total CSS code dropped by `2,107` bytes and `27` labels.
HTML label counts also dropped, but throughput moved down in this sample and
tokenize is now close to the 70% yardstick. Treat this as a working checkpoint:
keep the semantic fix, then remeasure before drawing speed conclusions.

### Direct F# String-Literal Predicate Branches

Status: default-on backend code-shape keeper.

F# string literal predicate helpers such as `fsharp_string_starts_with_lit` and
`fsharp_string_ends_with_lit` already return raw `0/1`. In branch position,
codegen now emits the same null/tag/length/char checks but branches directly
from the accumulated comparison result instead of materializing `RAX` with
`xor/test/sete` and then testing that raw bool. This applies only to the typed
F# literal predicate builtins, including the lower-case variants; generic JS
truthiness and arbitrary F# values still use their own branch paths.

| Entry | Before | After |
|---|---:|---:|
| CSS `parseCssShapeBench` | 315,234 / 2,177 / 365.69/s | 314,333 / 1,981 / 366.56/s |
| HTML `parseHtmlShapeBench` | 52,234 / 359 / 1,215.23/s | 52,234 / 359 / 1,216.56/s |
| HTML `tokenizeHtmlBench` | 29,379 / 224 / 2,333.39/s | 29,379 / 224 / 2,320.81/s |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. CSS removed `901` bytes and `196` labels; HTML rows were
unchanged in code size. The focused branch test shrank from `274` to `245`
bytes with `JS_CODEGEN_DIRECT_PRIM_BRANCH=1`. Treat throughput as neutral/noisy.

### Gate A/B Notes Before Fresh-Store Guard Elision

Status: keep the codegen keepers; leave parser-source helper inlining and broad
linear field forwarding off.

Historical 200-iteration CSS checks after the `MemCopy` fix and before fresh
heap-ref `HeapStore` guard elision:

| Variant | CSS code/labels/speed | Result |
|---|---:|---|
| default | 405,768 / 2,176 / 354-359/s | Correct baseline band. |
| `JS_CODEGEN_INLINE_MULTILABEL_ENTRY=0` | 408,488 / 2,808 / 355.47/s | Keep default-on; it removes 632 labels and 2.7 KB even if speed is flat. |
| `JS_CODEGEN_LOCAL_RA=0` | 409,180 / 2,176 / 337.52/s | Keep local RA on; it saves 3.4 KB and speed. |
| `JS_CODEGEN_LOCAL_RA_RELEASE=0` | 409,180 / 2,176 / 340.61/s | Release/reuse are real keepers after the `MemCopy` fix. |
| `JS_CODEGEN_LIVE_CALLER_SAVES=0` | 413,680 / 2,176 / 339.11/s | Keep live caller-save pruning on; it saves about 8 KB and speed. |
| `JS_CODEGEN_DIRECT_CALL_REG_ARGS=0` | 407,244 / 2,176 / 344.85/s | Keep direct-call register args on; modest byte/speed win. |
| `JS_CODEGEN_CALL_ROOT_FRAMES=0` | 389,408 / 2,176 / 352.08/s | Diagnostic only. Exact call root frames cost about 16 KB but are correctness machinery. |
| `JS_FSHARP_INLINE_PARSER_TOKEN_HELPERS=1` | 438,273 / 2,201 / 355.96/s | Not a keeper; it clones parser helper shape and adds about 32 KB. |
| `JS_LINEAR_FIELD_FORWARD=1` | 405,890 / 2,176 / 339.70/s | Not a keeper as implemented; it forwards too little and slows parser samples. |

Interpretation: the next root-frame win needs to reduce bitmap-frame
materialization without weakening exact roots, likely by changing metadata/frame
encoding. The next parser-loop win should target repeated private field/string
facts in linear CPS or LowIR without parser-specific helper cloning.

### Rejected Code-Layout Experiments

Status: reverted. These were useful for understanding code shape, but neither is
a default keeper.

Structured block placement was tested with `CallLabel`/`LeaLabel` block
references separated from immediate control-flow successors. Simply dropping
those references broke codegen because helper blocks became unreachable
(`Call/LEA to unreachable block`). Visiting those references as out-of-line roots
was correct, but the measured result was too small and noisy to keep:
CSS `405,523 / 2,176 / 345.84/s`, HTML parse `68,082 / 358 / 1133.00/s`, HTML
tokenize `37,556 / 223 / 2129.23/s`.

Allocation GC checks were also tested with the slow GC path as the taken branch
and the fast bump path as fallthrough. Full CPS tests passed under
`JS_SNAPSHOT_AUTO=0`, and parser checksums stayed stable, but generated code
grew and HTML/tokenize throughput moved the wrong way: CSS
`406,892 / 2,176 / 352.90/s`, HTML parse `68,421 / 358 / 1078.43/s`, HTML
tokenize `37,714 / 223 / 2071.11/s`.

### Compare-Result Branch Substitution

Status: default-on code-shape keeper through
`JS_LOWIR_OPT_EXPOSE_COMPARE_BRANCH`; broad opt out with
`JS_LOWIR_OPT_EXPOSE_COMPARE_BRANCH=0`.

Hot parser LowIR still contained shapes like `let c = x = tag in if c then ...
else if c then ...`, usually after primitive CSE reused a compare result through
nested control. Codegen correctly refused to direct-branch the first compare
when `c` was still live in a branch body, so it emitted a materialized raw
boolean (`cmp; sete; movzb`) followed by a raw-bool branch. LowIR now substitutes
dominated compare-result uses inside branch arms (`c = 1` on the true edge,
`c = 0` on the false edge) and folds literal branches locally. This exposes the
existing direct compare branch path without moving compares across effects or
using any F#-specific representation assumptions.

Focused LowIR coverage checks dominated compare-result substitution, literal
branch folding, entry `MultiLabel` compare exposure, referenced-label
preservation, and the opt-out. Full CPS tests passed.

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| previous default before compare-result substitution | 332,877 / 1,312 / 178.56/s | 56,413 / 226 / 874.47/s | Correct; old latest tracker row. |
| default after compare-result substitution | 332,739 / 1,312 / 170.49/s | 56,289 / 226 / 890.79/s | Correct; code shrinks, speed sample mixed/noisy. |
| broad compare-exposure opt-out | 342,407 / 1,312 / 177.57/s | 58,030 / 226 / 900.60/s | Correct but much larger; disables the older compare exposure too. |

Checksums stayed stable: CSS `934,000`, HTML `5,209,500`. Interpretation:
keep default-on for code shape. It removes obvious hot-loop boolean
materialization; throughput still needs larger structural cleanup.

### Scalar Bool Branch Lowering

Status: superseded. The scalar-bool side table and
`JS_CODEGEN_SCALAR_BOOL_BRANCH` gate were removed when branch nodes were split
by value contract.

Parser loops still need raw `0/1` flag branches to compile to zero tests, but
that now comes from the IR node itself: `CaseRawBool` zero-tests raw scalar
booleans, while `CaseJsBool` compares exact normalized JS boolean tags
(`false = 4`, `true = 5`). Direct compare and F# predicate branch selection only
fires under `CaseRawBool`; the backend no longer reinterprets a JS-bool branch by
consulting scalar-bool metadata.

### ASCII Predicate Direct Branches

Status: default-on code-shape keeper; opt out with
`JS_CODEGEN_ASCII_PRED_BRANCH=0`.

Hot parser branches often called a tiny ASCII predicate builtin, materialized
`0/1`, then immediately branched on the boolean. LowCodeGen now recognizes the
F# parser ASCII predicate builtins in branch position and emits direct compare
and range branches. Value-position predicate calls still use the existing
boolean-producing lowering, so this is branch lowering only and does not change
F# data representation.

Focused coverage checks both true/false behavior and code shrink
(`138` bytes with direct predicate branches versus `150` bytes through the
materialized boolean path). Parser A/B:

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| opt-out before duplicate-test cleanup | 333,847 / 1,312 / 172.77/s | 56,652 / 226 / 883.06/s | Correct. |
| default before duplicate-test cleanup | 333,162 / 1,312 / 173.65/s | 56,452 / 226 / 917.69/s | Correct; code shrinks, speed sample mixed/noisy. |
| default rerun before duplicate-test cleanup | 333,162 / 1,312 / 179.87/s | 56,452 / 226 / 905.43/s | Correct. |
| opt-out after duplicate-test cleanup | not rerun | 56,613 / 226 / 878.10/s | Correct; isolates duplicate cleanup plus old predicate path. |
| default after duplicate-test cleanup | 332,877 / 1,312 / 178.56/s | 56,413 / 226 / 874.47/s | Correct; old tracker row before later codegen/root-frame work. |

Checksums stayed stable: CSS `934,000`, HTML `5,209,500`. Interpretation:
keep this as a generated-code shape fix. Throughput movement is within parser
sample noise. This older HTML sample was below the then-current 70% .NET
yardstick; the current parser yardstick is tracked at the top and clears it.

### Duplicate Branch-Test Cleanup

Status: default-on backend cleanup.

Several inline codegen helpers emitted `test reg, reg` immediately before a
LowCodeGen `Br(Cond.CZero/CNotZero reg, ...)`. The backend branch emitter
already emits the required test for those conditions, so the helper-level test
was duplicated. The cleanup removes adjacent helper-emitted tests in F# private
aggregate accessors, string helpers, static string-map/pair-set helpers, list
head/tail helpers, and CLZ/CTZ intrinsics. Tests that feed `sete` remain in
place.

The cleanup is not gated because it removes only adjacent duplicate flag
producers whose branch condition re-materializes the same flags. Full CPS
tests passed, including string builtins, F# aggregate fast paths, array builtin
fast paths, GC bitmap tests, and LowIR local RA. Parser A/B on top of ASCII
predicate direct branches:

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| before duplicate-test cleanup | 333,162 / 1,312 / 179.87/s | 56,452 / 226 / 905.43/s | Correct. |
| after duplicate-test cleanup | 332,877 / 1,312 / 178.56/s | 56,413 / 226 / 874.47/s | Correct; code shrinks, speed sample does not improve. |

Interpretation: keep as a small correctness-preserving code-shape cleanup, but
do not treat it as a speed win. The next HTML work should keep inspecting the
hot disassembly for larger structural bloat.

### GC Root-Frame Immediate Materialization

Status: default-on code-shape keeper.

Precise GC stack maps now publish only live roots, but every nonempty
root-frame prologue still materialized small metadata fields with 10-byte
`movabs` instructions: base offset, slot count, bitmap-word count, bitmap
words, and root-slot count. Codegen now uses shorter zero-extending imm32
loads for nonnegative signed fields and small unsigned bitmap words, while
keeping negative stack offsets and the all-ones previous-frame sentinel as full
64-bit values. Bitmap root-frame push also stopped writing the legacy
`GcRootSpillCount` context field; bitmap frames carry their count in the frame
header sentinel path, and pop still clears the legacy field for mixed
baseline/CPS compatibility. These are backend metadata materialization
cleanups only; they do not change the live root set, bitmap layout, or F#/JS
data representation.

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| before compact root-frame immediates | 347,732 / 1,312 / 177.45/s | 59,780 / 226 / 896.18/s | Correct baseline. |
| compact root-frame immediates | 339,067 / 1,312 / 180.55/s | 57,840 / 226 / 921.30/s | Correct; code shrinks, speed sample improves but should be treated as noisy. |
| plus no bitmap context root-count store | 333,847 / 1,312 / 177.34/s | 56,676 / 226 / 935.22/s | Correct; code shrinks again, CSS speed is noisy/neutral, HTML improves. |

Checksums stayed stable: CSS `934,000`, HTML `5,209,500`. Focused GC bitmap
coverage still passes low-limit, live/dead root, multiword bitmap, branch, and
direct-call root-frame cases.

### Literal ALU Immediate Instruction Selection

Status: default-on code-shape keeper.

Generic LowIR arithmetic/logical lowering loaded literal RHS values into a
temporary register before simple W64 `add`, `sub`, `and`, and `or` operations.
Hot parser code uses these operations for SMI increments, tag-bit setting, and
masking, so this produced repeated `mov imm; add/or/and/sub reg` sequences.
LowCodeGen now selects x64 immediate encodings when the W64 literal fits a
signed 32-bit immediate. The rule is deliberately W64-only until W32
zero-extension/wrap behavior is audited.

Focused codegen coverage checks the emitted machine-code bytes for immediate
`ADD`, `SUB`, `OR`, and `AND`. Full CPS tests passed. Parser A/B:

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| before literal ALU immediates | 351,855 / 1,828 / 176.57/s | 60,553 / 318 / 895.33/s | Correct. |
| literal ALU immediates | 349,882 / 1,828 / 181.40/s | 60,214 / 318 / 907.03/s | Correct. |

### Raw Private Union Tag Codegen

Status: default-on code-shape keeper; opt out with
`JS_CODEGEN_RAW_PRIVATE_UNION_TAG=0`.

The private F# DU tag helper used structured branch blocks for a tiny operation:
immediate/null values return as-is, heap values load field `0` from the compact
aggregate payload. LowCodeGen now emits this as a compact raw branch sequence for
`fsharp_private_union_tag`. This is F# private aggregate codegen only; it does
not change DOM/shared-object layout or imply any JS representation for F# DUs.

Focused coverage checks immediates, heap values across GC, and code shape
(`279` raw bytes / `1` label versus `285` fallback bytes / `5` labels). Parser
A/B shows the expected label reduction but throughput-neutral/noisy behavior:

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| structured private-union-tag fallback | 349,882 / 1,828 / 180.95/s | 60,214 / 318 / 912.28/s | Correct; label-heavy helper shape. |
| raw private-union-tag default | 349,028 / 1,312 / 179.22/s | 60,061 / 226 / 902.81/s | Correct; code/labels shrink, speed roughly flat/noisy. |

### Direct-Call Register Arguments

Status: default-on code-shape keeper; opt out with
`JS_CODEGEN_DIRECT_CALL_REG_ARGS=0`.

LowIR `DirectCallAbi` functions are already same-program private direct-call
candidates: lowering excludes address-taken/closure functions, `this`/env
functions, `arguments` users, and call sites with arity mismatches. Codegen now
passes up to six direct-call arguments in internal registers instead of pushing
them to stack slots, and the callee prologue uses a parallel move resolver so
incoming argument registers cannot clobber each other.

This changes only the private internal transport for functions marked
`DirectCallAbi`; exported callbacks, indirect calls, JS calls, closure calls, and
pinned builtins keep their existing ABI. Focused tests cover one-arg shrink
(`124` register bytes vs `134` stack bytes) and a six-arg register permutation
that would expose caller/callee move-order bugs (`347` vs `366` bytes).

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| stack direct-call args (`JS_CODEGEN_DIRECT_CALL_REG_ARGS=0`) | 349,028 / 1,312 / 179.22/s | 60,061 / 226 / 902.81/s | Correct. |
| register args opt-in sample | 347,752 / 1,312 / 181.16/s | 59,792 / 226 / 910.13/s | Correct; earlier parser crash fixed by callee parallel moves. |
| register args default-on fresh sample | 347,752 / 1,312 / 177.00/s | 59,792 / 226 / 898.59/s | Correct; code-shape win, throughput neutral/noisy. |

### Literal Shift Immediate Instruction Selection

Status: default-on code-shape keeper.

Generic LowIR shift lowering used to route every shift count through `RCX/CL`,
even for literal counts. Hot parser code uses shifts constantly for F# SMI
tagging/untagging, so this emitted repeated `mov ecx, imm; shl/sar/shr %cl`
sequences. LowCodeGen now uses x64 immediate-shift encodings for literal
`IShl`, `IShr`, and `IShrU` counts and keeps the `CL` path for variable
counts. This is backend instruction selection only; it does not change F# or JS
numeric semantics.

Focused codegen coverage checks the emitted machine-code bytes for `SHL`, `SAR`,
and `SHR` immediate encodings. Full CPS tests passed. Parser A/B:

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| before immediate shifts | 353,579 / 1,828 / 172.99/s | 61,032 / 318 / 823.64/s | Correct. |
| immediate shifts, first sample | 351,855 / 1,828 / 178.07/s | 60,553 / 318 / 889.25/s | Correct. |
| immediate shifts, rerun | 351,855 / 1,828 / 176.57/s | 60,553 / 318 / 895.33/s | Correct. |

### Literal Atom Forwarding and Constant Label Params

Status: default-on keeper; opt out with `JS_LOWIR_OPT_LITERAL_ATOMS=0` and
`JS_LOWIR_OPT_LABEL_CONST_PARAMS=0`.

LowIR now forwards non-protected `LetAtom(v, Lit n)` bindings into their uses,
letting existing branch folding and DCE erase small constant scaffolding before
codegen. Protected label/loop parameters are not rewritten by this rule. A
separate local pass specializes `MultiLabel` parameters only when every incoming
`Goto` assignment gives the same literal; this is safe in open-world code
because it uses only explicit local `MultiLabel` edges. In the parser rows,
literal forwarding is the meaningful win; constant label params fired only in
the CSS combined row (`constLabelParams=3`).

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| literal atom opt-out | 370,741 / 1,828 / 168.46/s | 62,830 / 318 / 812.68/s | Correct. |
| default-on | 359,888 / 1,828 / 171.09/s | 61,908 / 318 / 823.26/s | Correct; `litAtom`: CSS 843, HTML 83. |

### Exception-Chain Slot Pruning

Status: default-on code-shape keeper; opt out with
`JS_CODEGEN_PRUNE_EXN_CHAIN_SLOT=0`.

Generated functions used to reserve a stack slot and save/restore
`RuntimeContext.ExceptionHandlerChain` in every prologue/epilogue. LowCodeGen
now reserves that slot only for bodies that actually mutate the exception
chain (`PushCatch`, `PopCatch`, or `PushCatchFrame`). A plain
`ThrowWithUnwind` does not need a local saved chain slot. This is a backend
frame cleanup, not a representation change, and applies to F# and JS CPS.

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| opt-out | 374,575 / 1,828 / 165.22/s | 63,830 / 318 / 824.73/s | Correct. |
| default-on before literal forwarding | 370,741 / 1,828 / 168.62/s | 62,830 / 318 / 816.66/s | Correct; mostly code shape. |

Focused codegen tests also cover both sides under the current default direct-call
ABI: no-catch helpers shrink `176 -> 124` bytes, while catch-owning code stays
unchanged at `401` bytes.

### Private SMI Field Update Fold

Status: default-on code-shape keeper so far; opt out with
`JS_LOWIR_OPT_SMI_FIELD_UPDATE=0`.

LowIR now recognizes exact private F# mutable-SMI field update chains behind the
unchecked private-field builtins:
`get_smi -> untag -> add/sub literal -> retag -> set_smi` on the same object
and slot. Codegen emits an in-place tagged add on the field. This is not a
parser source rewrite, not a representation change, and not applicable to JS
objects, DOM/shared records, checked field accesses, or values whose
intermediate untagged/retagged forms remain live.

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| opt-out | 374,769 / 1,828 / 165.11/s | 64,551 / 318 / 811.10/s | Correct. |
| default-on | 374,575 / 1,828 / 165.08/s | 63,830 / 318 / 816.07/s | Correct; `smiFieldUpdates`: CSS 2, HTML 11. |
| plus live caller-save pruning | 368,183 / 1,828 / 169.03/s | 62,948 / 318 / 818.31/s | Correct; now covered by the default-on caller-save pass. |

### Direct-Call Return Roots and Caller-Save Pruning

Status:

- Direct-call return-root inference: default-on keeper so far.
- Live caller-save pruning: default-on keeper; opt out with
  `JS_CODEGEN_LIVE_CALLER_SAVES=0`.
- Exact bitmap call root frames: default-on correctness machinery; diagnostic
  opt out with `JS_CODEGEN_CALL_ROOT_FRAMES=0`.

Generated direct internal calls used to mark every result as a possible heap
root. LowCodeGen now does a conservative fixed-point pass over direct LowIR
functions and marks direct-call results as scalar when all returns are scalar.
Unknown, indirect, JS, and native calls remain root-conservative. This removes
some false roots without relying on F#-only assumptions, so it also applies to
tiered-up JS that runs through the CPS path.

The caller-save pass stops saving every allocatable caller-save register around
generated calls; it saves only registers live after the call. This is a
code-shape cleanup independent of root publication. Focused codegen coverage
checks default-on behavior against the `JS_CODEGEN_LIVE_CALLER_SAVES=0` opt-out
(`184 -> 204` bytes in the direct-call test), and parser checksums remain
stable.

Call root frames now use a transitive `FunctionMaySafepoints` fixed point.
Generated direct calls that cannot allocate skip root frames. Known generated
callees do not force caller-side argument root publication; callee parameter root
masks cover those values at callee safepoints. Unknown named calls, indirect
calls, and JS-indirect calls remain conservative and publish live-after roots
plus possible argument/target roots around may-GC edges.

| Variant | CSS code/labels/speed | HTML code/labels/speed | checksum status |
|---|---:|---:|---|
| previous default after raw JS array fast paths | 375,844 / 1,828 / 162.19/s | 64,551 / 318 / 800.78/s | Correct. |
| direct-call return roots, default | 374,769 / 1,828 / 165.84/s | 64,551 / 318 / 804.06/s | Correct. |
| plus `JS_CODEGEN_LIVE_CALLER_SAVES=1` | 368,377 / 1,828 / 166.37/s | 63,669 / 318 / 818.80/s | Correct. |
| current default after literal forwarding | 353,579 / 1,828 / 172.99/s | 61,032 / 318 / 823.64/s | Correct. |
| exact call root frames default, before `method_arr_push` | 382,001 / 1,423 / 180.58/s | 62,664 / 247 / 927.79/s | Correct under forced-GC/parser checks. |
| `JS_CODEGEN_CALL_ROOT_FRAMES=0`, HTML diagnostic | not rerun | 57,126 / 247 / 930.54/s | Correct; proves root-frame byte cost is not the current HTML limiter. |

Focused coverage includes default-on direct-call root frames, pure direct calls
skipping root frames, callee parameter root masks, low-GC-limit live/dead value
cases, multiword bitmaps, and branch cases. Raw scalar values that look like
young-space offsets can still poison a precise bitmap collector if root
classification is wrong, so every new scalar builtin must keep explicit result
classification.

### F# Aggregate Allocation LowIR Split

Status: default-on representation cleanup.

`LowerToLowIR` now lowers `fsharp_array_new`, `fsharp_tuple_new`,
`fsharp_list_cons`, `fsharp_record_new:*`, and `fsharp_union_new:*` into
`LetFSharpPackedAggregate` instead of leaving them as generic builtins for
LowCodeGen to rewrite to `LetJsNewArray`. LowCodeGen still shares the current
compact allocation sequence as a physical implementation detail, but JS array
allocation and fixed F# aggregate allocation are no longer the same LowIR node.
`fsharp_resize_array_new` remains separate representation debt: it is currently
a private vector path backed by JS array ABI helpers, not a fixed F# array/list
representation.

This is not the final F# layout work. It removes semantic overloading so future
dedicated F# array/list/record/DU/vector layouts can be implemented behind
F#-named operations without first untangling JS array optimizer assumptions.

Current corrected parser code shape is tracked in the top yardstick table.
The old CSS `920,500` checksum row is invalid because unfixed `MemCopy`
clobbered operands when local RA kept them in `RDI`/`RSI`. Current local RA
register reuse is default-on after the `MemCopy` staging fix.
Focused tests cover `LowerToLowIR` producing the dedicated node, LowCodeGen's
defensive `LetPrim fsharp_*_new` fallback, GC movement of aggregate fields, and
private F# aggregate fast paths.

### JS Array `push` Fast Path in LowCodeGen

Status: default-on speed keeper; opt out with
`JS_CODEGEN_ARR_PUSH_FAST_PATH=0`.

Parser tokenizers append heavily through `method_arr_push`. The generic runtime
call path paid a full registered-builtin call, safepoint/root-frame handling, and
result classification for every append. LowCodeGen now emits a narrow no-grow
small-array fast path: verify heap array value, chase forwarding headers, reject
large/sentinel arrays, require SMI capacity metadata, check `oldLen < capacity`,
write the element, update the packed small-array length, and return the new SMI
length. All other cases fall back to the registered builtin, preserving growth
and forwarding behavior.

This is a JS Array ABI fast path only. It does not justify representing fixed F#
arrays, lists, tuples, records, or DUs as JS arrays. `ResizeArray` currently has
a private JS-array-backed vector path, but that remains explicit representation
debt rather than a rule for normal F# data.

| Variant | CSS parse code/labels/speed | HTML parse code/labels/speed | HTML tokenize code/labels/speed | Result |
|---|---:|---:|---:|---|
| `JS_CODEGEN_ARR_PUSH_FAST_PATH=0` | 382,001 / 1,423 / 180.47/s | 62,664 / 247 / 921.60/s | 33,887 / 159 / 1,942.48/s | Correct; runtime-call append path. |
| structured no-grow guards | 385,443 / 1,654 / 214.75/s | 65,573 / 445 / 1,047.75/s | 35,824 / 291 / 2,327.93/s | Correct; clear speed win, but label-heavy. |
| compact raw guard + structured fallback | 385,795 / 1,486 / 212.43/s | 65,885 / 301 / 1,067.45/s | 36,030 / 195 / 2,375.06/s | Correct; labels shrink, speed held/improved except CSS noise. |

Checksums stayed stable: CSS `934,000`, HTML parse `5,209,500`, HTML tokenize
`1,806,000`. Focused LowCodeGen tests cover no-grow push, fallback growth, and
the `JS_CODEGEN_ARR_PUSH_FAST_PATH=0` fallback path. The compact guard still
increases code versus runtime calls, but it avoids most of the structured label
growth while preserving the speed win.

### JS Array ABI Fast Paths in LowCodeGen

Status: default-on keeper.

CSS/HTML parser diagnostics showed hot `arr_len_smi` and `arr_get_index`
builtins still falling through the generic runtime-call path. The CPS backend
now emits inline LowCodeGen paths for both JS array ABI builtins, including
forwarding-header chasing, small/large array layout discrimination, hole-to-
undefined mapping, and large-array `LargeArrayData` element offsets. This is a
JS array ABI optimization only; it is not a reason to represent F# lists or F#
fixed arrays as JS arrays.

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| Runtime-call array builtins | 401,194 / 1,828 / 116.41/s | 66,706 / 318 / 581.73/s | Correct but too slow. |
| Structured inline `arr_get_index` + `arr_len_smi` | 389,761 / 7,150 / 160.47/s | 65,539 / 673 / 791.11/s | Large speedup, but drastic label bloat. |
| Raw rel8 `arr_get_index`; structured `arr_len_smi` | 377,754 / 2,696 / 160.65/s | 64,666 / 367 / 786.96/s | Removes most label/code bloat; speed roughly held. |
| Raw rel8 `arr_get_index` + `arr_len_smi` | 375,844 / 1,828 / 162.19/s | 64,551 / 318 / 800.78/s | Keeps speedup and restores label counts. |

The `7,150 -> 2,696` label-count drop is this middle-row comparison: replacing
structured LowIR branch blocks inside the already-inlined JS array fast path
with a compact raw codegen branch sequence. The speed win came mostly from
inlining the array builtins versus runtime calls; the raw rel8 rewrite mainly
fixed generated code shape.

Checksums stayed stable: CSS `934,000`, HTML `5,209,500`. One CSS sample after
adding raw `arr_len_smi` measured `143.39/s`, but an immediate rerun with the
same bytes/labels measured `162.19/s`; treat that first number as noisy unless
it reproduces.

### `ToLower() = literal` String Fast Path

Status: not a default keeper. The older CPS equality rewrite is opt-in only via
`JS_FSHARP_STRING_EQ_LOWER_LIT_BUILTIN=1`; the newer HighLang literal-test rewrite
is opt-in only via `JS_HL_LOWERCASE_LITERAL_TESTS=1`.

The source-proven idea was to replace `x.ToLower() = "url"` with a
case-insensitive literal compare so tokenizer branches do not allocate a
lowercase string. A later HighLang peephole extended the same idea to
`StartsWith`/`EndsWith` literal tests. These are useful research hooks, but they
do not currently justify default code growth:

| Variant | Entry | code | labels | speed | checksum | Result |
|---|---|---:|---:|---:|---:|---|
| runtime-call lower-lit | `tokenizeCssMediaHeaderNextTokenWindowBench css 200` | 42,278 | 116 | 318,167/s | 1,551,577,800 | Smaller than opt-out, but full CSS parse later stack-overflowed. |
| opt-out/default | `parseCssStylesheetBench css 500` | 397,453 | 1,810 | 114.06/s | 1,000 | Correct baseline. |
| branchless inline lower-lit opt-in | `parseCssStylesheetBench css 500` | 397,043 | 1,810 | 126.54/s | 922 | Wrong checksum. Disabling direct primitive branch and local RA still produced checksum 922. |
| HighLang lower-lit opt-in | `parseCssShapeBench css 500` | 348,208 | 1,312 | 177.52/s | 934,000 | Correct, but 476 bytes larger than opt-out/default; speed is noise-level. |
| HighLang lower-lit opt-out/default | `parseCssShapeBench css 500` | 347,732 | 1,312 | 177.45/s | 934,000 | Smaller default. |
| HighLang lower-lit opt-in | `parseHtmlShapeBench html 500` | 59,816 | 226 | 907.09/s | 5,209,500 | Correct, but 36 bytes larger than opt-out/default; speed is noise-level. |
| HighLang lower-lit opt-out/default | `parseHtmlShapeBench html 500` | 59,780 | 226 | 896.18/s | 5,209,500 | Smaller default. |

Interpretation: do not enable. The failed runtime-call version suggests a
precompiled no-GC builtin ABI/stack audit is needed before adding hot helper
calls. The failed inline version suggests the parser needs full-entry checksum
coverage for source-shaped string rewrites; isolated primitive tests are not
enough. The newer HighLang rewrite is checksum-correct on the shape benches,
but it grows code while throughput stays within sample noise, so it stays
opt-in until it proves both semantic coverage and code-shape value.

### Linear Loop-Invariant String-Length Hoist

Status: implemented and tested, but opt-in/research only.

A narrow linear-CPS LICM experiment hoists pure string-length builtins out of
self-recursive one-shot continuation loops when the string argument does not
mention the loop parameters and the outer body unconditionally enters the loop.
This is a functional/linear CPS pass, not a parser-source rewrite. It currently
covers `fsharp_string_length_unchecked_value`,
`fsharp_string_length_value`, and `js_string_length_value`.

Parser tracing found real opportunities in HTML `decodeEntities`
(`stringLengthsHoisted=2`), but full parser A/B did not justify default-on:

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| default/off | 333,847 / 1,312 / 176.68/s | 56,652 / 226 / 931.07/s | Current default; checksums stable. |
| `JS_LINEAR_LOOP_INVARIANT_HOIST=1` | 333,875 / 1,312 / 177.47/s | 56,656 / 226 / 915.75/s | Correct checksums, but slightly larger and no throughput win. |

Interpretation: keep the tests and the pass as a scaffold for future block-form
code motion, but keep it off by default. The right next version should run over
an explicit block/join graph and be able to share one hoisted binding across
all loop entries without creating extra movement or register pressure.

Current recheck while working through the optimization batch: the focused
`test-cps` loop-hoist tests still pass. On `parseHtmlShapeBench html 500`,
`JS_LINEAR_LOOP_INVARIANT_HOIST=1` hoisted two string lengths and produced the
same checksum (`5,209,500`), with one sample improving `457.49/s -> 505.13/s`
while growing code `55,087 -> 55,127` bytes. Shorter 200-iteration repeats were
noisy in both directions. `parseCssShapeBench css 100` is not currently a valid
A/B because both default and hoist-on compiled and then exited `139`; code
still grew `464,223 -> 464,249` bytes before the crash. Keep the pass gated.

### Block/Join Normalization Checkpoint

Status: one scoped LowIR cleanup landed; full block/join normalization remains
the next representation project.

LowIR already had late `MultiLabel` shape cleanup: jump-only block removal,
constant label-param specialization, boolean label-param splitting, and compare
branch exposure. The current batch adds a narrow normalization inside the
jump-label cleanup: when the first `MultiLabel` block is an unprotected
zero-param jump to another unprotected zero-param block, the target block is
promoted to entry and the wrapper jump block is removed. Catch handler labels
remain protected, so the pass does not turn a handler into normal entry code.

Focused coverage now checks that jump-only entries are promoted, catch handler
labels are preserved, and boolean label-param splitting still routes tagged JS
false to the false arm after entry promotion. The full `test-cps` suite passes.

HTML parser A/B with `JS_COMPILE_IR_TIMING=1`, 500 iterations:

| Variant | code | labels | speed | checksum |
|---|---:|---:|---:|---:|
| default jump cleanup | 55,087 | 281 | 443.54/s | 5,209,500 |
| `JS_LOWIR_OPT_JUMP_LABELS=0` | 55,087 | 281 | 497.70/s | 5,209,500 |

Interpretation: this cleanup is correct and useful for focused `MultiLabel`
artifacts, but it is not a parser throughput claim. The HTML parser shape did
not hit a code-size/label-count delta in this sample, and speed moved in the
wrong direction from noise. The broader win still requires an explicit
argument-carrying block/join graph before LowIR; continuing to recover join
arguments from `LetAtom ... Goto` chains is already at diminishing returns.

### Linear Field Forwarding Across Unchecked String Reads

Status: keep gated. The metadata fix is correct, but the current field-forward
combination is not a default keeper.

CPS hot loops emit unchecked string length/char helpers. Linear purity metadata
already treated the checked string helpers as pure, but omitted
`fsharp_string_length_unchecked_value` and
`fsharp_string_char_code_at_unchecked`. That was an optimizer metadata bug:
unchecked F# string reads are no-GC/no-effect scalar reads. They are now listed
as pure/fact-preserving, with focused coverage showing mutable private field
facts survive across an unchecked string length read.

The broader `JS_LINEAR_FIELD_FORWARD=1` pass still loses on parser shape after
this fix because it interferes with the later LowIR private SMI field-update
fold:

| Variant | CSS code/labels/speed | HTML code/labels/speed | Result |
|---|---:|---:|---|
| default field-forward off | 339,067 / 1,312 / 180.55/s | 57,840 / 226 / 921.30/s | Current default. |
| `JS_LINEAR_FIELD_FORWARD=1` after unchecked-string purity fix | 339,189 / 1,312 / 178.41/s | 57,895 / 226 / 898.19/s | Correct checksums, but larger/slower. CSS SMI update folds dropped `2 -> 0`; HTML dropped `11 -> 8`. |

Interpretation: keep the purity metadata fix, keep field forwarding gated, and
make future linear aggregate/field forwarding cooperate with LowIR SMI
read-modify-write folding instead of obscuring it.

### HTML Layout Fixture B Cascade Parity

Status: fixed; keep the focused diagnostics while layout is still moving.

Fixture B regressed because CPS matched the `.compact` rule but the cascade
selected the earlier `main` width/padding values. The compact diagnostic showed
.NET and CPS both matching seven declarations, while CPS produced
`width=360.0` and `padding=12.0/12.0` instead of .NET's `width=300.0` and
`padding=8.0/8.0`. `Cascade.cascade` now folds directly to the best declaration
per property using explicit integer precedence comparison instead of sorting the
whole expanded declaration list and keeping the last write. This is both less
work and avoids relying on backend behavior for `List.sortWith` in the cascade
hot path.

Verification:

| Check | .NET | CPS after fix |
|---|---:|---:|
| `html-layout-case-b-main-compact-length-pack` | `7,022,300,000,800,080` | `7,022,300,000,800,080` |
| `html-layout-case-b-depth-pack` | `190,199,248,894,313,263` | `190,199,248,894,313,263` |
| `html-layout-case-b-pack` | `313,263,321,663` | `313,263,321,663` |

The previous CPS B-pack checksum was `320,423,328,823`; the `+7160` per-width
delta came from the compact override being lost. Full-slice compile speed is
unchanged in kind: the final B-pack validation measured `compileMs=249.214s`,
with `closureConvert=74.736s` and total CPS `172.500s`.

Compile-speed note: a broad attempt to memoize the remaining closure-conversion
term analyses was tested and removed. It preserved the bad checksum but
regressed full B-pack compile time from roughly `246s` to `282s`
(`closureConvert=112.827s`), so future compile-speed work should target the
specific residual-probe/rewrite duplication or make closure timing less noisy
before changing more analysis caches.

Follow-up: `TRACE_CC_TIMING=1` now prints thresholded `[cc-timing]` summaries
without enabling the per-phase `[cc-progress]` stream; use
`TRACE_CC_PROGRESS=1` when the noisy phase trace is actually needed. On the
full B-pack layout slice the top-level closure group measured
`total=72.515s`, `funs=447`, `closure=65`, `caps=100`, with
`rwClosure=70.931s`; free-var, escape, nested-reference, and residual-probe
time were all small by comparison. A selective-env-extract experiment was also
tested and removed because it moved `rwClosure` the wrong way
(`72.774s`) and raised aggregate closure conversion to `75.768s`. The next
compile-speed pass should focus on the closure body rewrite algorithm itself,
not more term-analysis caches or env-extract trimming.

Closure rewrite follow-up: the next timing split showed the expensive
`rwClosure` pass was not the emergent-box second rewrite. On the B-pack layout
slice, `rwClosureFirst=75.530s`, `rwClosureScan=0.569s`,
`rwClosureSecond=0ms`, and `rwClosureSecondPasses=0`; per-function rewrite
timing then narrowed almost all of that to
`Browser.IncrementalLayout.layoutIncrementalWithBidi` (`73.950s` for a
34,270-node body). The culprit was the generic `TSeqTerm` boxing recovery path:
when a later sibling introduced a box, it rewrote the entire sequence chain
with the final boxed context. It now rewrites only the prefix before the last
new box introduction; later siblings are already rewritten under the
progressively updated context, and the box-introducing sibling performs its own
boxing.

Validation on `htmlLayoutCaseBPackBench 1` with stale snapshot loading kept the
checksum at `313,263,321,663` and moved the same broad-source compile sample
from `compileMs=276.959s`, `cps=187.220s`, `closureConvert=80.399s` to
`compileMs=206.548s`, `cps=125.072s`, `closureConvert=20.811s`. The hot
`layoutIncrementalWithBidi` closure rewrite dropped to `14.124s`. For compiler
iteration, use the narrow build pair `dotnet build compiler/Compiler.fsproj
--no-restore` followed by `dotnet build
experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj
--no-restore --no-dependencies`; the second command avoids rebuilding project
references while refreshing the benchmark executable output.

Current broad `htmlLayoutBench` recheck after the closure rewrite fix: the
first-iteration managed checksum is still `306,658`, and F# CPS matches it.
Do not compare that directly against the 1,000-iteration checksum: this bench
alternates fixtures and widths by iteration, so the longer managed row
(`308,566,100` over 1,000 iterations, `655.96/s`) is a mixed-fixture sum. The
matching one-iteration rows are:

| Runtime | checksum | run | speed |
|---|---:|---:|---:|
| .NET `html-layout 1` | `306,658` | `3.851ms` | `259.69/s` |
| F# CPS `htmlLayoutBench 1` | `306,658` | `16.810ms` | `59.49/s` |

The F# compile row for that broad entry was `lowerMs=209.066s`,
`compileMs=210.327s`, with `cps=126.876s`, `linearity=10.776s`,
`lower=30.354s`, `codegen=42.303s`, code size `11,059,643`, and `131,902`
labels. Closure conversion stayed fixed on the broader entry too:
`closureConvert=20.559s`, top closure group `17.107s`, and the hot
`layoutIncrementalWithBidi` rewrite `14.016s`.

Compile-speed follow-up: `JS_FSHARP_FAST_ITERATION=1` now also caps CPS top-level
and local shape fixed-point inference at two iterations (`JS_FSHARP_TOP_SHAPE_MAX_ITERS`
and `JS_FSHARP_LOCAL_SHAPE_MAX_ITERS` can override that). This is deliberately an
iteration mode, not a semantic shortcut: the broad `htmlLayoutBench 1` checksum
still matched `306,658`, while lower-only time dropped from `211.531s` to
`138.229s`. The full compile/run row with stale snapshot loading was
`lowerMs=135.363s`, `compileMs=197.025s`, `cps=117.118s`,
`linearity=10.150s`, `lower=28.961s`, `codegen=40.781s`, code size
`11,057,176`, `131,813` labels, and runtime `16.941ms` (`59.03/s`). The
remaining lower-only profile under fast mode was still dominated by source-DCE
(`43.968s`), top-level shape inference (`34.255s`), lower-bindings
(`26.243s`), and module optimization (`19.125s`).

An accumulator rewrite of `sourceValueReferences` preserved the same broad
checksum and code size but only nudged fast lower-only source-DCE from
`43.968s` to `43.479s` (`total=139.023s`), so the real source-DCE cost is still
reflection/source-tree scanning rather than immutable `Set.union` churn.

Current post-rewrite verification: default `htmlLayoutBench 1` still matches
checksum `306,658`; the sampled full compile/run was `lowerMs=209.413s`,
`compileMs=218.165s`, `cps=128.735s`, `linearity=11.150s`,
`lower=31.986s`, `codegen=46.276s`, code size `11,059,643`, `131,902`
labels, and runtime `22.433ms`. The fresh managed rows were
`html-layout 1` = `4.006ms` / `249.64/s` / `306,658`,
`html-layout 1000` = `666.92/s` / `308,566,100`, and
`html-layout-case-b-pack 1000` = `307.45/s` / `313,263,321,663,000`.

Coverage increment: `htmlLayoutWithUaBench` adds `engine/UserAgentCss.fs` to the
CPS layout source slice and parses `UserAgentCss.css + cssFixture` before the
same HTML parse → mutable DOM → `layoutRootOptimized` path. Managed
`html-layout-with-ua 1` was `5.316ms` / `188.10/s` / checksum `304,093`; the
managed 1,000-iteration mixed-fixture row was `366.67/s` /
`306,001,100`. F# CPS fast iteration with `engine/UserAgentCss.fs` in the
source list matched checksum `304,093` with `lowerMs=138.627s`,
`compileMs=198.580s`, `cps=117.864s`, `linearity=10.226s`,
`lower=29.110s`, `codegen=41.363s`, code size `11,057,605`, `131,698`
labels, and runtime sample `33.486ms` (`29.86/s`).

Query parity follow-up: the broad query rows regressed because instance
`string.Equals` calls were not handled by CPS instance-method lowering.
`tag.Equals(tagName, StringComparison.OrdinalIgnoreCase)` in
`Query.matchesSimpleSelector` lowered to a method-value F# closure call and its
boxed result was consumed as a raw bool; `querySelectorAll root "main"` therefore
accepted every mutable DOM node. Instance `Equals` now lowers like the static
`String.Equals` path, including the ordinal-ignore-case branch through
`method_str_toLowerCase` + `str_eq`.

Reduced repro over `engine/{Dom,MutableDom,ParserCombinators,HtmlParser,Query}.fs`
plus `.tmp/fcs-html-query-split-repro.fs`: managed
`queryNthCountEntry 2` / `queryNthScoreEntry 2` were `2` / `344`. Before the fix
CPS produced `21` / `2,409,742,710,168`; after the fix it produced `2` / `344`.
The parser-shape probe still returns `Simple(Element "main")` for
`main :nth-child(2)` because the current query tokenizer drops bare digits;
that source-level spec issue is separate from the compiler parity bug.

Official broad-source recheck after rebuilding the harness:

| Entry | compiled checksum | Managed checksum | lowerMs | compileMs | runtime |
|---|---:|---:|---:|---:|---:|
| `htmlLayoutQueryAllNthBench 1` | `172` | `172` | `32.013s` | `13.080s` | `78.968ms` |
| `htmlLayoutQueryAllBench 1` | `849` | `849` | `32.005s` | `13.465s` | `86.244ms` |
| `htmlLayoutQueryBench 1` | `4,167` | `4,167` | `34.984s` | `14.107s` | `61.955ms` |

Iteration note: for these broad rows, the limiting cost is entry-specific
`buildHighLangEntry` work (`source-dce`, shape collection/inference, lowering,
module optimization), not F# parsing. A benchmark mode that merely reuses the
parse tree would not remove the ~32-35s `lowerMs`; useful speed work needs to
cache or restructure entry-specific HighLang construction, or continue using
reduced repro sources until the next broad parity check is necessary.

Compile-speed checkpoint: the broad source-DCE pass was the first iteration
blocker on the full layout source slice. The source dependency scanner now has a
typed `SynExpr` fast path for common expression cases and avoids the worst
generic union-reflection path; broad `htmlLayoutBench 1` source-DCE dropped from
~45-54s to ~9.9s, with the hot
`Browser.IncrementalLayout.layoutIncrementalWithBidi` source scan dropping from
~6.8-7.2s to ~1.6s. Query parity still matches managed:
`htmlLayoutQueryBench 1` checksum `4,167`, with current sample
`lowerMs=14.105s`, `compileMs=11.099s`, runtime `69.764ms`.

Correctness checkpoint: the remaining raw `List.collect` capture in the broad
layout entry came from `Browser.Cascade.cascade`, where
`decls |> List.collect expandShorthandWithReset |> List.collect expandShorthand`
fell through to a generic `FSharpCall`. The lowering now treats named top-level
functions found in the inferred function-shape map as callable arguments, while
still keeping the guard that prevents local functions named `collect` from being
misclassified as `List.collect`. Targeted `cascade` lowering now emits explicit
list-collect loops instead of `fsharp_call(List.collect)`.

Remaining broad-layout status: after the `List.collect` fix the broad
`htmlLayoutBench 1` compile passed the previous LowIR closure-capture failure
and reached codegen (`compile-ir total ~= 200s`, code size ~11.5MB, ~126.9k
labels in the sampled run). The compiled benchmark did not return after several
minutes and was interrupted, so broad runtime/checksum needs a smaller repro or
timeout investigation before recording a fresh parity row. The new dominant
compile costs are top-level shape inference (~58s), CPS (~117s), and codegen
(~42s) on the broad layout slice.

Project-wide query recheck after the engine source graph grew: using
`engine/Engine.fsproj` exposed two additional F# semantic gaps before runtime:
`Result<_,_>` patterns/construction (`Ok`/`Error`) and primitive `int32`
conversion. Both now lower through the ordinary F# value-shape path rather than
escaping as generic variables. The same reduced query slice
(`Dom.fs`, `MutableDom.fs`, `ParserCombinators.fs`, `HtmlParser.fs`, `Query.fs`,
`FSharpHtmlLayoutBench.fs`) still matches checksum `4,167`; current sample:
`lowerMs=11.580s`, `compileMs=10.509s`, runtime `86.078ms`.

Project-wide query runtime fix: the fatal CLR/native stack overflow was caused
by type-shape contamination from project sources pruned by entry source-DCE.
`collectTypeShapes` still scanned the whole parse tree, so adding unrelated
`js/Lang/Ast.fs` could publish simple type/union-case names into the layout
entry's F# type environment even though no JS AST bindings were live. Entry
builds now collect type shapes only from modules that still have kept bindings
or are opened by those bindings. Full diagnostics can still use the unfiltered
type-shape dump.

Validated rows after the filter:

| Source set | checksum | lowerMs | compileMs | runtime |
|---|---:|---:|---:|---:|
| explicit engine slice | `4,167` | `16.658s` | `11.937s` | `98.129ms` |
| `js/Js.fsproj` + explicit engine slice | `4,167` | `35.796s` | `14.987s` | `63.406ms` |
| `engine/Engine.fsproj` + `FSharpHtmlLayoutBench.fs` | `4,167` | `51.477s` | `16.772s` | `64.894ms` |

The project-file path is now correct but still slow to lower because the parse
tree and source-DCE scan include many non-live project-reference sources. The
next compile-speed work should keep reducing entry build cost; the plain
`dotnet build FSharpLayoutCompiler --no-restore --no-dependencies` edit cycle is
also still about `36s`, so use `FSHARP_FAST_SKIP_BUILD=1
experiments/fcs-renderer/fsharp-fast-run.sh ...` for benchmark reruns after a
successful rebuild.

Compile-speed project-input follow-up: `.fsproj` expansion now defaults to the
project's own `Compile` items and no longer recursively inlines
`ProjectReference` sources. That matches how referenced assemblies work in the
managed build and avoids dragging unrelated JS/compiler/text modules through
entry source-DCE. The old broad behavior is still available for explicit
experiments with `JS_FSHARP_EXPAND_PROJECT_REFERENCES=1`, or by passing additional
projects/sources directly.

Validated row after the default change:

| Source set | checksum | lowerMs | compileMs | runtime |
|---|---:|---:|---:|---:|
| `engine/Engine.fsproj` + `FSharpHtmlLayoutBench.fs` | `4,167` | `17.127s` | `11.399s` | `62.164ms` |

The previous same-command row was `lowerMs=51.477s`, so this removes about
`34s` of avoidable iteration cost for engine-project query probes without
changing the checksum.

Lower-only timing for the same default project-input path is now
`parseMs=2.799s`, `buildMs=17.392s`, `totalMs=20.191s`,
`mainFreeVars=0`. The up-to-date `fsharp-fast-run.sh` assembly refresh path is
not the main limiter (`dotnet build js/Js.fsproj --no-restore` was about
`1.63s` in the sampled no-op run); editing the monolithic
`FSharpLayoutCompiler/Program.fs` still forces the expensive harness rebuild
(`36.91s` in this checkpoint).

Compile-speed collector follow-up: multi-file CPS parses now reuse one
`FSharpChecker`, and entry binding collection has a typed `ParsedInput` /
`SynModuleDecl` path with the old reflective walker kept as fallback. This
mainly helps project-file inputs where the collector must visit many compile
items. The `engine/Engine.fsproj + FSharpHtmlLayoutBench.fs` query-first lower-only
row moved from `parseMs=2.789s`, `buildMs=16.996s`, `totalMs=19.786s` to
`parseMs=3.254s`, `buildMs=13.686s`, `totalMs=16.940s`; `collect-bindings`
dropped from `7.975s` to `4.511s`. Runtime parity still matched .NET for
`htmlLayoutQueryFirstBench 1` (`776`). The smaller explicit CSS source slice
does not benefit materially, so remaining iteration cost is still source-DCE
and top-level shape inference over the kept bindings, not CPS file parsing.

CSS component-value routing checkpoint: declaration parsing now tries a direct
typed route from `ComponentValue list` before falling back to faithful
serialization plus `parseValue`. The direct route is intentionally narrow:
single dimensions, numbers, percentages, hashes, named colors, `currentColor`,
negative numeric/dimension token pairs, and simple `calc()` expressions over
one operand, unary minus, or one binary operator. Composite/richer values still
use the existing serialized parser path.

Follow-up, 2026-06-29: the same component-tree route now also covers common
CSS color functions and simple linear gradients without serializing to a string
first. This is parser generalization, not benchmark lowering: `rgb()` /
`rgba()` accept modern space/slash and legacy comma forms, `hsl()` / `hsla()`
share the same argument splitter, and simple `linear-gradient()` /
`repeating-linear-gradient()` values consume comma-separated component stops
with named/hash colors plus percentage or px/em/rem stop positions. Richer
radial/conic gradients, transforms, and Color 4 functions still fall back to the
serialized parser path.

Validation:

| Entry | Runtime | iterations | checksum | elapsed/speed |
|---|---|---:|---:|---:|
| `html-layout-css-parse-value-360px` | .NET | `1,000,000` | `19,829,000,000` | `745.894ms`, `1.34M/s` |
| `html-layout-css-direct-parsed-component-value-360` | .NET | `1,000,000` | `19,829,000,000` | `334.191ms`, `2.99M/s` |
| `htmlLayoutCssDirectParsedComponentValue360Bench` | F# CPS | `100,000` | `1,982,900,000` | `173.865ms`, `575.16k/s` |
| `html-layout-css-parse-value-calc` | .NET | `100,000` | `7,100,000` | `341.556ms`, `292.78k/s` |
| `htmlLayoutCssParseValueCalcBench` | F# CPS | `100,000` | `7,100,000` | `430.541ms`, `232.27k/s` |
| `html-layout-css-direct-parsed-component-value-calc` | .NET | `100,000` | `7,100,000` | `53.962ms`, `1.85M/s` |
| `htmlLayoutCssDirectParsedComponentValueCalcBench` | F# CPS | `100,000` | `7,100,000` | `64.013ms`, `1.56M/s` |
| `html-layout-css-direct-parsed-component-value-linear-gradient` | .NET | `10,000` | `590,000` | checksum parity spot check |
| `htmlLayoutCssDirectParsedComponentValueLinearGradientBench` | F# CPS | `10,000` | `590,000` | `388.52k/s` |
| `html-layout-css-direct-parsed-component-value-color-functions` | .NET | `10,000` | `1,784,480,000` | `121.904ms`, `82.03k/s` |
| `htmlLayoutCssDirectParsedComponentValueColorFunctionsBench` | F# CPS | `10,000` | `1,784,480,000` | `75.795ms`, `131.93k/s` |
| `htmlLayoutCssFirstDeclarationValue0Bench` | .NET | `10,000` | `34,314,292,086` | `904.769ms`, `11.05k/s` |
| `htmlLayoutCssFirstDeclarationValue0Bench` | F# CPS | `10,000` | `34,314,292,086` | `1,131.660ms`, `8.84k/s` |

The calc route initially returned checksum `0` under F# CPS because
`trimComponentWhitespace` used `List.rev`; that lowered through an array path
(`arr_len_smi`) even though the value was an F# list, corrupting the singleton
`CvFunction` list before parser dispatch. The helper now trims with an explicit
list scan and manual reverse. The serialized/string `parseValue` math route now
also tokenizes to the component-value tree and calls the same component math
parser before falling back to the legacy string parser. That removes the
separate string-calc parity failure while keeping richer fallback behavior for
cases the component parser does not yet cover.

F# source-list note: declaration/style parser probes need
`engine/ParserCombinators.fs` alongside `engine/CssParser.fs`. Omitting it
leaves `check`/`create`/`expect` as unresolved top-level captures and produces a
misleading closure-lowering failure; the project-file input path includes it.

Broad HTML layout compile-speed checkpoint: `fsharp-fast-run.sh` now leaves
`JS_FSHARP_FAST_ITERATION=1`, and top-level shape inference defaults off in that
mode unless `JS_FSHARP_TOP_FUNCTION_SHAPES=1` is explicitly set for optimizing
runtime/perf measurements. On `htmlLayoutWithUaBench 1` over `engine/Engine.fsproj`
plus `FSharpHtmlLayoutBench.fs`, this removed the previous ~47s top-level shape
phase from the normal debug loop. The Unicode enum pattern blocker is also gone:
external `Unicode` enums are reflected into `TypeShapes`, and `Unicode.Ucd.*`
intrinsics now report enum return shapes such as
`EnumValue("Unicode.GraphemeClusterBreak")` instead of generic int shapes.

Current broad lower timing after those fixes is still too high for comfortable
iteration: `parseMs=2.693s`, `buildMs=82.376s`, `totalMs=85.069s`,
`lower-bindings=41.477s`, `optimize-module=17.412s`. A guard skips record-copy
parameter inference when all parameter shapes are already known, cutting the
same lower timing from about `90.447s` total / `45.836s` lower-bindings. The
actual benchmark path is not usable yet as a tight loop: with a 180s timeout it
reached CPS/codegen but timed out after `highlang-done lowerMs=87.487s`,
`cps-precfg total=24.602s` (`closureConvert=18.701s`), and
`cps-pipeline total=38.136s` before later backend stages completed. Remaining
free vars in the lowered entry are `Bidi.Algorithm.*`, `Bidi.Types.*`,
`Renderer.Text.*`, `List.singleton`, `List.tryFindBack`, `Set.add`, and a few
`System.Diagnostics` / `System.IO` process/file APIs.

Follow-up: fast iteration now defaults HighLang optimization to one pass
(`JS_HL_OPT_MAX_PASSES=2` opts back into the old fast-mode depth, and non-fast
mode still defaults higher). On the same broad UA lower, one pass moved
`optimize-module` from about `18.5s` to `6.9s` and lower-only time from
`92.520s` to `76.500s` in the measured run. With `../text/bidi/Bidi.Core.fsproj`
included explicitly, `Bidi.*` disappeared from the free-var list; the current
row is `parseMs=2.868s`, `buildMs=78.133s`, `totalMs=81.002s`,
`lower-bindings=45.719s`, `optimize-module=7.120s`. Pulling the fuller
renderer/text source stack
(`Unicode.Core`, `Bidi.Core`, `OpenType.Core`, `Shaper.Core`, `Text.Engine`,
`Renderer`) now lowers past the previous `Renderer.Text` free vars too. It
exposed one real compiler heuristic bug, fixed by requiring `DotSet` record
field lowering to prove the selected record actually has the assigned field
before using record-field slots. The full source-stack lower then finished
with `parseMs=3.638s`, `buildMs=123.946s`, `totalMs=127.585s`; remaining free
vars were host/BCL plus small helpers. The small F# helper surface has since
been reduced without source-shape special-cases: `List.singleton` lowers to a
one-element F# list, `List.tryFindBack` scans the list and keeps the last
matching option, `Array.averageBy` reuses collection `sumBy` plus typed float
division, `op_LogicalNot` aliases to the raw bool `not` lowering, and
bare/typed `Array.empty` now lowers to zero-length F# arrays through the
static/path/value forms. Follow-up reductions removed the remaining small F#
helpers: `Set.add` is a list-backed functional set insert, `HashCode.Combine`
lowers to a deterministic integer combiner for internal cache keys, and
`invalidArg` lowers to a HighLang throw. Current full source-stack lower after
the compile-speed cleanup is `parseMs=4.243s`, `buildMs=113.427s`,
`totalMs=117.671s`, `mainFreeVars=11`; phase timing is still dominated by
`lower-bindings=62.958s`, with `source-dce=12.057s`,
`collect-bindings=6.773s`, and `optimize-module=9.669s`. The kept changes are
general compiler work: source-reference candidate lists are memoized without
changing their contents, entry/whole-module lowerers reuse the folded
environment constant map instead of rebuilding enum constants for every
binding, eager shape inference is skipped when `if`/value binding lowering
already produced a non-unknown shape, and filtered SynExpr child fields are
cached instead of recomputed through reflective union-field scans. Failed A/B
tests: removing dotted-prefix source-DCE candidates was invalid and dropped
reachable web-font/SVG/cache bindings; disabling local function shape inference
did not improve the full stack; making match result shape fully lazy made the
full lower slower; caching parsed patterns reduced `lower-bindings` slightly
but increased source-DCE/total time (`totalMs=119.949s`), so it was removed.
Follow-up after the `OpenType.Binary.W` coverage pass: the full source-stack
lowering still takes about the same time, but the writer no longer escapes as a
free variable. Current sample:
`parseMs=4.100s`, `buildMs=113.092s`, `totalMs=117.192s`,
`lower-bindings=63.813s`, `optimize-module=9.501s`, `mainFreeVars=10`.
Remaining free vars are boundary/runtime items:
`CompressionMode.Decompress`, `Encoding.ASCII.GetString`, `File.ReadAllBytes`,
`GZipStream`, `ConcurrentDictionary`, `System.Diagnostics.Process*`,
`System.IO.File.Exists`, `monoFontCache.GetOrAdd`, and
`p.StandardOutput.ReadToEnd`.

Follow-up: the temporary `OpenType.Binary.W` bridge has been removed rather
than kept as a benchmark-shaped shortcut. HighLang now collects source-defined
F# object-model metadata, lowers simple primary constructors into class values,
stores constructor parameters plus private fields as instance slots, binds those
slots for member-body reads/writes through `LocalValues`/`LocalStores`, handles
explicit receivers such as `this.u32()`, accepts nullary lambdas, and repacks
expanded method arguments when the member definition has a tuple parameter
pattern. Source-class collection uses a typed `ParsedInput`/`SynModuleDecl`
path, cutting the accidental reflective class scan from `154.469s` to
sub-second samples (`0.441-0.669s`). Current full source-stack lower without
any writer-specific shape or method cases: `parseMs=4.644s`,
`buildMs=116.063s`, `totalMs=120.707s`, `mainFreeVars=10`; remaining free vars
are the same host/BCL/runtime boundary items listed above.

Follow-up: the remaining non-boundary items were removed without benchmark
shortcuts. `ConcurrentDictionary<K,V>` now shares the general dictionary shape
and constructor path, with `GetOrAdd` lowered as a normal lookup / factory /
insert sequence over the existing dictionary representation. `Encoding.ASCII`
`GetString(byte[])` and `GetString(byte[], int, int)` lower through the general
F# `byte[]` load path and preserve .NET ASCII replacement behavior for bytes
above `0x7f`; this is not a hand-shaped OpenType/Pcf tag special case. The full
source-stack lower now reports `mainFreeVars=7`; remaining free vars are the
real host/runtime boundary surface: `CompressionMode.Decompress`,
`File.ReadAllBytes`, `GZipStream`, `System.Diagnostics.Process.Start`,
`System.Diagnostics.ProcessStartInfo`, `System.IO.File.Exists`, and
`p.StandardOutput.ReadToEnd`. Compile-speed cleanup also made application
classification lazier: normalized method arguments are cached per application,
regex/static path classification computes the qualified path only on matching
guards, and source-class constructor lookup first checks cheap class-name keys.
Latest lower-only timing after these changes is `parseMs=4.317s`,
`buildMs=112.359s`, `totalMs=116.676s`; a phase-timed sample put
`lower-bindings=61.326s`.
The full entry is still not runnable until file/process/gzip are modeled as an
explicit host boundary or moved out of the compiled slice; do not replace those
with fake empty-file/process results.

Follow-up on compile-iteration health: local function return-shape inference no
longer falls back to fully lowering a local function body just to discover its
shape. Unknown stays unknown in that analysis; the real lowering pass still
lowers the body once. This removed an analysis/lowering phase coupling rather
than adding a benchmark-shaped shortcut. Exposing that coupling also found a
general dispatch bug around `truncate`: qualified `List.truncate`/`Seq.truncate`
partial applications now use collection semantics in the apply path, while
unqualified numeric `truncate` remains numeric. Targeted dump of
`Browser.Cascade.matches` now shows the previous `fsharp_call(List.truncate)`
sites as list-take loops. Final wide lower sample:
`parseMs=3.932s`, `buildMs=113.595s`, `totalMs=117.528s`,
`lower-bindings=60.799s`, `source-dce=13.519s`, `optimize-module=9.685s`,
`mainFreeVars=7`. Overall wall time is noise-level versus the prior row, but
the remaining free vars are again only the real host/runtime boundary surface:
`CompressionMode.Decompress`, `File.ReadAllBytes`, `GZipStream`,
`System.Diagnostics.Process.Start`, `System.Diagnostics.ProcessStartInfo`,
`System.IO.File.Exists`, and `p.StandardOutput.ReadToEnd`.

Follow-up on compile-speed mechanics: the application lowerer now avoids
reflection-heavy repeated appending/traversal for common typed `SynExpr` forms.
Application flattening uses an accumulator, expression-name extraction and
wrapper/dot-get checks use typed `SynExpr` cases before falling back to the old
generic reflection path, method argument normalization is lazy, and function
alias resolution reuses the already-computed callable path unless the callable
name is unknown. This is compiler plumbing, not a source or benchmark-specific
lowering rule. A gated `JS_FSHARP_LOWER_PROFILE=1` lower-expression profiler was
added to expose self/inclusive lowering costs without affecting default runs.
The wide `htmlLayoutWithUaBench` lower-only sample improved from the prior
`lower-bindings=60.799s`, `totalMs=117.528s` checkpoint to
`parseMs=5.166s`, `buildMs=93.171s`, `totalMs=98.337s`,
`lower-bindings=48.942s`, `optimize-module=9.166s`, `mainFreeVars=7`. The
remaining top self-time buckets are now the large application dispatch chain,
`LetOrUse`, and `Match` lowering. Checksum spot checks stayed stable:
`htmlLayoutCssDirectParsedComponentValueCalcBench 10000` remained `710000`
and `htmlLayoutCssFirstDeclarationValue0Bench 10000` remained
`34314292086`.

Follow-up on the text/layout boundary: layout-time text measurement now goes
through `Browser.TextMetrics`, a deterministic resource-free implementation
that does not touch `engine/FontCache.fs`, `Renderer.Text`, OpenType, gzip, file
I/O, or `fc-match`. `MathLayout` also stopped shaping glyphs during layout; it
emits backend-neutral `SetFont`/`FillText` draw ops and leaves real glyph
shaping to paint/rendering. This is an engine boundary cleanup, not a benchmark
stub: the compiled document/layout slice should not synchronously load fonts or
spawn host processes. The final wide lower-only sample over
`htmlLayoutWithUaBench 1` with the full engine/text/renderer source list is
`parseMs=4.156s`, `buildMs=63.727s`, `totalMs=67.884s`,
`lower-bindings=30.528s`, `optimize-module=7.116s`, kept source bindings
`643/3250`, reachable functions `549`, and `mainFreeVars=0`. This is the first
wide `htmlLayoutWithUaBench` lower sample in this series with no unmanaged host
free vars.

Runtime follow-up, 2026-06-29: the broad `htmlLayoutWithUaBench` entry now
returns through generated F# CPS code with the current deterministic
`Browser.TextMetrics` layout boundary. With the full text/layout source list
(`Unicode.Core`, `Bidi.Core`, `OpenType.Core`, `Shaper.Core`, `Text.Engine`, the
engine common layout files, `FSharpFontCacheStub.fs`, and `FSharpHtmlLayoutBench.fs`),
the lower-only row is `parseMs=3.113s`, `buildMs=69.297s`, `totalMs=72.410s`,
`mainFreeVars=0`. The corresponding runtime benchmark compiles 844 functions,
emits `12,053,224` bytes / `276,359` labels, and returns checksum `304093` with
`lowerMs=71.549s`, `compileMs=174.473s`, `elapsedMs=10.742`, `93.10/s`.

The older "full engine/text/renderer source list" wording was also rechecked
with `../renderer/Renderer.fsproj` explicitly present. Source-DCE parses more
input (`2690` bindings in this invocation) but still keeps the same layout slice
(`640` bindings, `548` reachable functions), and lower-only reports
`parseMs=4.284s`, `buildMs=82.825s`, `totalMs=87.110s`, `mainFreeVars=0`. The
renderer-inclusive runtime benchmark emits the same code size and labels,
returns checksum `304093`, and measures `lowerMs=71.470s`,
`compileMs=172.700s`, `elapsedMs=12.635`, `79.15/s`.

The current managed .NET yardstick for the same one-iteration component is
`5.112ms`, `195.62/s`, checksum `304093`. That puts the CPS runtime at about
`47.6%` of .NET for the layout/text boundary source list and about `40.5%` of
.NET with renderer sources present in the input universe. Compile time remains
the larger iteration bottleneck: CPS/codegen for the broad entry still spends
most of its time in `layoutIncrementalWithBidi`, `evalCalcTypedWithPercentageBase`,
`HtmlParser.mInBody`, and `Cascade.valueToStyle`; `layoutIncrementalWithBidi`
alone codegens with a `114,912`-byte frame and `178,197` LowIR blocks.

Current broad lower recheck after the component-value parser cleanup:
`htmlLayoutWithUaBench 1` over the explicit text/layout source list reports
`parseMs=3.152s`, `buildMs=66.138s`, `totalMs=69.291s`, `mainFreeVars=0`.
The measured large early phases were source-DCE `8.452s`, top-level shape
inference `24.594s`, lower-bindings `13.152s`, and module optimization
`7.015s`. The largest observed top-level shape scan was still
`layoutIncrementalWithBidi`, so the remaining iteration-speed work should focus
on general source/reference and shape-observation mechanics rather than adding
value-parser-specific compiler rules.

Compile-speed follow-up: the top-level call-observation walker now accumulates
observations into a mutable buffer instead of building recursive `@` chains, and
has a typed `App` traversal so it does not rediscover application children
through reflective field scans after already flattening the application. It also
limits observed target signatures to functions whose parameter shapes still
contain unknowns; this changes observation volume, not the language semantics.
The wide `htmlLayoutWithUaBench 1` lower sample stayed closed with
`mainFreeVars=0`: `parseMs=2.969s`, `buildMs=66.660s`, `totalMs=69.630s`.
Within that, top-level shape inference moved to `21.599s` and first-pass
`collect-observations` to `15.622s` (`layoutIncrementalWithBidi` observation
sample `5.075s`, `8` observations). The total lower row is effectively flat
because later lower-binding/module timings are noisy, but the observation walk
is smaller. A broader identifier-set prefilter was tried and removed: it cut
observation traversal but precomputing body identifier sets pushed top-level
shape inference to `46.850s` and total lower to `93.268s`.

Runtime recheck for the same source list still matches managed .NET checksum
`304093`. Managed .NET `html-layout-with-ua 1` measured `5.341ms`,
`187.21/s`; F# CPS measured checksum `304093`, `lowerMs=74.247s`,
`compileMs=158.074s`, `elapsedMs=11.946`, `83.71/s`, about `44.7%` of .NET.
Backend compile remains dominated by the same large owners:
`layoutIncrementalWithBidi`, `evalCalcTypedWithPercentageBase`, `mInBody`, and
`valueToStyle`.

Backend compile-speed follow-up: a symbolic label-live-in equation experiment
was tried and removed. It was general, but its per-reference kill sets were too
allocation-heavy: on `HtmlParser.mInBody` the phase trace regressed live-in time
from about `1.7s` to about `3.7s`. The kept change is narrower and semantic-free:
`jitFlattenS` now tail-iterates right-nested `Seq` chains instead of recursively
walking the right spine, matching the existing structured lowerer shape. The
same `htmlLayoutWithUaBench 1` trace stayed checksum-stable at `304093`; backend
codegen moved from `36.599s` in the comparable pre-change trace to `34.385s`
(`compile=31.136s`, `emit=3.249s`). Hot owners remained the same:
`layoutIncrementalWithBidi` body `5.049s`, live-ins `5.027s`;
`valueToStyle` body `1.389s`, live-ins `1.994s`; `mInBody` body `0.721s`,
live-ins `1.111s`. End-to-end CPS runtime for this one-iteration row measured
`compileMs=166.669s`, `elapsedMs=10.570`, `94.61/s`, checksum `304093`; the
compile total is noisy because CPS dominated that sample (`102.210s`), so treat
the codegen subtotal as the useful signal.

CPS compile-speed follow-up: the broad `htmlLayoutWithUaBench 1` trace showed
that closure conversion was not spending time in repeated second rewrites:
`rwClosureSecondPasses=0`, with the large cost in first-pass closure body
rewrite plus CFG/SSA and CPS optimization. A general closure-conversion
lookup-cache experiment over identifier maps was tried and removed because it
regressed the same row (`layoutIncrementalWithBidi` rewrite about `11.984s` to
`13.016s`, broad closure conversion about `15.211s` to `16.640s`), so the hot
cost is not plain `Map.tryFind`.

The kept change is a source-independent CPS optimizer convergence policy.
Before this, the optimizer used the full six-iteration cap whenever any pass
changed even a single cleanup/prune node. The broad optimizer trace was:
iteration 1 removed most of the program bloat (`752,681` to roughly `236k`
nodes), iteration 2 still had real continuation forwarding/inline progress,
iteration 3 still had `128` single-use inlines, but iteration 4 only removed
`1` parameter, `2` args, and `1` primitive. The optimizer now continues after
an iteration only if continuation topology changed, or if residual cleanup/prune
progress reaches `JS_CPS_OPT_MIN_ITERATION_PROGRESS` (default `32`). On the same
row it stopped after iteration 4 with `residualProgress=4`, producing
`236,371` CPS nodes / `21,094` continuations versus the previous six-iteration
trace's `236,364` / `21,093`. Code size and labels stayed identical
(`12,180,899` bytes, `281,334` labels), checksum stayed `304093`, and the
traced compile row moved from `compileMs=162.498s` to `157.889s`
(`cps=90.793s`, `linearity=9.355s`, `lower=19.957s`, `codegen=37.762s`).
Runtime measured `11.333ms`, `88.24/s` in that noisy one-iteration sample.

Verification for the CPS optimizer policy: `dotnet build
experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj
--no-restore` passed with the existing warning set, and `dotnet build
test-cps/Test.fsproj --no-restore` passed. A follow-up full
`dotnet run --no-build --project test-cps/Test.fsproj` now passes as well. The
two failures seen during the first pass were fixed in general compiler paths:
the raw private-union-tag backend lowering is again selected only under the
existing `JS_CODEGEN_RAW_PRIVATE_UNION_TAG` flag, with the structured
forwarding-aware fallback preserved for the disabled case; and safe literal
`LowOp` fold results now enter the same literal-forwarding table as literal
`LetAtom` bindings, so later safe ops can consume them without reconstructing
intermediate bindings. Neither fix is benchmark- or source-name-specific.

Fresh broad recheck after rebuilding the layout compiler harness with those
fixes: `htmlLayoutWithUaBench 1` over the explicit engine/text source list still
returns checksum `304093`. The trace again stopped CPS optimization after
iteration 4 on residual cleanup progress, with `236,371` nodes / `21,094`
continuations. The row measured `lowerMs=67.693s`, `compileMs=157.675s`,
`cps=90.925s`, `linearity=11.894s`, `lower=18.722s`, `codegen=36.112s`, and
emitted `12,000,306` bytes / `247,678` labels. The one-iteration runtime sample
was worse and should be treated as noisy (`elapsedMs=23.051`, `43.38/s`);
checksum stability and compile-phase shape are the useful signals from this
sample.

CPS cleanup traversal follow-up: iteration-1 cleanup was still a glaring
compile-time cost because every removable alias `let` called `substituteExpr`
over the whole remaining body. On the broad row, that meant tens of thousands of
full-body walks (`78,369` alias lets removed in iteration 1). Cleanup now carries
a scoped alias environment through one traversal, with ordinary binders,
continuation parameters, catch parameters, and function parameters still
shadowing aliases. This is the same source-independent cleanup rewrite, not a
layout/text special case. Verification: `dotnet build test-cps/Test.fsproj
--no-restore` passed, full `dotnet run --no-build --project
test-cps/Test.fsproj` passed, and `dotnet build
experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj
--no-restore` passed. `test-cps/CpsOptimizeTests.fs` now includes focused
coverage for alias-chain collapse and binder shadowing in cleanup.

Broad `htmlLayoutWithUaBench 1` after the cleanup rewrite stayed checksum-stable
at `304093` and still stopped after optimizer iteration 4 with the same final
`236,371` CPS nodes / `21,094` continuations and the same emitted
`12,000,306` bytes / `247,678` labels. The important timing change was
iteration-1 cleanup: `19.118s` before this rewrite, `0.835s` after it, while
removing the same `78,369` lets. End-to-end compile for the traced row moved
from `compileMs=157.675s` to `134.697s`; CPS moved from `90.925s` to `71.254s`.
The full phase row was `lowerMs=69.554s`, `linearity=9.276s`, `lower=19.038s`,
`codegen=35.107s`, `elapsedMs=11.039`, `90.59/s`.

Broad layout correctness checkpoint, 2026-06-29: the current engine/layout
source slice exposed more general F#/JS semantic-boundary bugs, all fixed without
source-shaped compiler special cases. Scalar `min`/`max`/`compare` lowering now
requires a bare/FSharp.Core operator name, so qualified/local functions such as
`Specificity.max` remain ordinary function calls. F# tuple comparison now lowers
lexicographically and is covered by a generic local-qualified `max` fold probe.
Map dispatch no longer treats `ListValue(TupleValue [_; _])` as a map shape;
`Map.ofList` still produces an explicit map shape, but a list of pairs no longer
drives Map semantics. Finally, static `List.toArray` recognition no longer
steals instance calls like `buf.ToArray()`, so `ResizeArray.ToArray()` reaches
the instance-method lowering path.

Focused probes after those fixes: `localQualifiedMaxFoldBench 10` matched .NET
checksum `102633`; `resizeArrayToArrayBench 10` matched .NET checksum `2210`;
`stringByteTupleMapTryFindBench 12` stayed `69851211`; and
`arrayToListPipeBench 10` stayed `10240`. A broad
`htmlLayoutWithUaBench 1` run over `engine/Engine.fsproj`,
`../text/bidi/Bidi.Core.fsproj`, and `FSharpHtmlLayoutBench.fs` now compiles and
returns checksum `304093`. The sample measured `lowerMs=64.205s`,
`compileMs=139.104s`, `elapsedMs=13.640`, `73.31/s`, emitted `12,192,976` bytes /
`249,085` labels, and compiled 871 functions. The .NET one-iteration yardstick
for the same checksum was previously about `185-195/s`, so this sample is roughly
`38-40%` of .NET runtime while compile time remains the dominant iteration
problem.

Compile-speed measurement, not a keeper: `JS_CPS_OPTIMIZE=0` preserved the
`304093` checksum, but made the same broad row much worse. Compile time rose to
`266.360s`, emitted code grew to `15,327,508` bytes / `272,796` labels, LowIR
blocks grew from about `620k` to `742k`, and the no-opt generated code still ran
around `40/s` in the traced sample. The default CPS cleanup is therefore not
just diagnostic overhead; it materially reduces downstream lowering/codegen
work. The next compile-speed target should stay structural: closure conversion
(`~15s` in this slice), SSA construction for giant functions, and LowIR/codegen
block/`flattenS` churn.

Closure-conversion timing with `TRACE_CC_TIMING=1` narrowed the pre-CFG cost:
the 493-function top group spent about `14.5s` in closure conversion, with
`rwClosure=12.7s`; `layoutIncrementalWithBidi` alone spent about `11.6s`
rewriting a `34,288`-node body with `118` captures and `7` boxed vars. A
speculative known-box single-pass rewrite was measured and removed because the
hot functions contain nested `TLetRec` and correctly stayed on the full rewrite
path. The real fix is to make nested closure/boxing propagation cheaper, not to
special-case the layout source.

F# library lowering now has a shared shadow-aware gate for bare names. Qualified
library calls still lower by resolved F# identity, and unqualified F# library
calls such as `set`, `dict`, or collection operators still lower when unshadowed,
but local/value bindings with the same bare name win. This removed final-token
conversion checks such as `lastName = "dict"`/`"set"` and routed conversion
shape inference, option final-name fallbacks, collection lowering, and function
shape observations through the same policy. `--check-fsharp-collection-dispatch`
now covers local `set`/`dict` shadows plus unshadowed top-level `set`/`dict`;
`--check-fsharp-scalar-operators`, `--check-fsharp-map-ops`, and
`--check-fsharp-char-predicates` still pass.

FSharp.Core helper lowering now uses the same shadow-aware identity rule for
`id`, `ignore`, `fst`, `snd`, `not`, and `op_LogicalNot`. These helpers no
longer lower solely because the final identifier matches a known core helper:
real FSharp.Core calls still erase/project/boolean-test as before, while local
functions named `id`, `ignore`, `fst`, or `snd` stay ordinary F# calls. The
expanded `--check-fsharp-scalar-operators` covers both real helper lowering and
local shadowing; `--check-fsharp-collection-dispatch` and
`--check-fsharp-map-ops` still pass.

Map/Set shape-driven member lowering is now consistent across the direct and
main application paths. The direct path no longer treats a map-shaped source as
enough proof for bare `tryFind`, `find`, `containsKey`, `remove`, `add`, or
`change`, and no longer treats a list-shaped source as enough proof for bare
`add` as `Set.add`; those shape fallbacks now use the same shadow-aware bare-name
gate as the main application table. `--check-fsharp-collection-dispatch` covers
local shadows for all six map-shaped calls, while `--check-fsharp-map-ops` and
`--check-fsharp-scalar-operators` still pass.

Parser helper dispatch no longer uses parser-source shape as semantic evidence.
`ParserCombinators.atEnd`/`peek`/`advance` lowering now requires the raw or
canonical callable name to resolve to `ParserCombinators.*`; a local `atEnd` in
a parser-shaped source remains an ordinary F# call. The parser-char source-shape
fast paths have since been removed. `--check-fsharp-char-predicates` covers the
local `atEnd` case, and a one-iteration CSS tokenizer smoke still compiles and
runs: `tokenizeCssBench css 1` over `ParserCombinators.fs`, `CssParser.fs`, and
`FSharpCssRealParserBench.fs` returned checksum `22705`.

Static helper lowering for environment/time/string helpers now also requires
qualified or canonical identity. Bare `GetEnvironmentVariable`, `GetTimestamp`,
`StartNew`, and `Join` no longer trigger `System.Environment`,
`System.Diagnostics.Stopwatch`, or `System.String.Join` semantics just because
their final identifier matches. `--check-fsharp-member-calls` now covers local
same-named functions for those helpers plus a qualified `System.String.Join`
case; `--check-fsharp-char-predicates` and `--check-fsharp-scalar-operators`
still pass.

`System.Convert.To*` lowering now follows the same exact-identity rule. Return
shape inference, local numeric parameter inference, partial application, and
main application lowering all classify only `Convert.To*` or
`System.Convert.To*`; local `Local.System.Convert.ToInt32`/`ToByte`/etc. remain
ordinary F# calls. `--check-fsharp-member-calls` covers local shadows and real
`System.Convert` members for signed, unsigned, and float conversions. A
representative `htmlLayoutDoubleTryParse360Bench 10` run over
`engine/Engine.fsproj` plus `FSharpHtmlLayoutBench.fs` still matches checksum
`46000`. The direct color-shape benchmark is still blocked by an unrelated
closure/free-variable lowering failure for `CssParser.parseColorValueBenchmarkShape`.

Static `System.String` null checks and static `System.Char` case/UTF-32 helpers
now use exact BCL identity as well. `String.IsNullOrEmpty`,
`String.IsNullOrWhiteSpace`, `Char.ToUpper*`, `Char.ToLower*`, and
`Char.ConvertFromUtf32` no longer lower by final identifier alone; local
`Local.System.String` and `Local.System.Char` shadows stay ordinary F# calls.
The `Char.ToUpper`/`ToLower` static path now returns a typed `CharValue` from a
coerced char code instead of falling through to string-case conversion when the
argument shape is unknown. `--check-fsharp-member-calls` covers local shadows and
real BCL calls for all of these helpers. A one-iteration HTML tokenizer run over
`engine/Dom.fs`, `engine/ParserCombinators.fs`, `engine/HtmlParser.fs`, and
`FSharpHtmlRealParserBench.fs` still compiles and returns checksum `3613`.

FSharp.Core helper lowering for `hash`, `isNull`, and
`LanguagePrimitives.PhysicalHash` no longer uses bare final-name dispatch.
`hash` and `isNull` now require resolved FSharp.Core operator identity, while
`PhysicalHash` requires `LanguagePrimitives.PhysicalHash` or
`Microsoft.FSharp.Core.LanguagePrimitives.PhysicalHash`. The scalar regression
suite covers local shadows for bare `hash`, `isNull`, bare `PhysicalHash`, and a
local `Local.LanguagePrimitives.PhysicalHash`, plus real core helper lowering.
A one-iteration text-engine unicode mini-conformance run over
`../text/engine/Text.Engine.fsproj` and `FSharpTextEngineBench.fs` still compiles
and returns checksum `0`.

BCL collection constructor lowering no longer dispatches on final identifier
alone. `Dictionary`, `ConcurrentDictionary`, `HashSet`, `Stack`, `List`, and
`ResizeArray` constructors now require exact public BCL identity, with bare names
allowed only when no F# source type shadows that name. Type-shape inference was
tightened at the same boundary: bare F# `List<'T>` remains an F# list shape,
`ResizeArray<'T>` and `System.Collections.Generic.List<'T>` remain mutable
resize-array shapes, and source-defined `List`/`Dictionary`/etc. records no
longer inherit private BCL collection shapes. `--check-fsharp-collection-dispatch`
covers local bare and `Local.System.Collections.*` shadows plus real BCL
constructors. Adjacent `--check-fsharp-member-calls`,
`--check-fsharp-scalar-operators`, and `--check-fsharp-char-predicates` still
pass; `textEngineUnicodeMiniConformanceFailuresBench` over
`FSharpTextEngineBench.fs` returns checksum `0` at 2,129.93/s in a one-iteration
smoke.

`System.Text.StringBuilder` and BCL stream constructor lowering now use the same
exact-identity rule. A local source type named `StringBuilder`, including
`Local.Text.StringBuilder`, no longer gets private string-builder semantics from
the final identifier alone; qualified `System.Text.StringBuilder()` still lowers
to `StringBuilderValue` and the existing `Append`/`ToString` lowering.
`MemoryStream`, `DeflateStream`, and `BrotliStream` constructor lowering now
requires `IO.*`/`System.IO.*` or `IO.Compression.*`/`System.IO.Compression.*`
identity, so local source classes with those final names stay source classes.
Type-shape inference for the same BCL types was tightened to exact BCL paths or
unshadowed short names instead of unconditional simple-name matches.
`lowerNewObject` now dispatches through the typed target shape rather than
repeating final-name constructor cases. `--check-fsharp-member-calls` covers
local string-builder/stream shadows, real constructor lowering, and real
append/to-string lowering. Adjacent `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, and `--check-fsharp-char-predicates` still
pass; the text unicode mini-conformance failure smoke over
`FSharpTextEngineBench.fs` returns checksum `0` at 3,466.20/s.

F# option/value-option constructor lowering is now guarded by source union-case
identity. Source unions with cases named `Some`, `None`, `ValueSome`, or
`ValueNone` no longer get stolen by private option/value-option semantics in
expression lowering, pattern lowering, or pattern environment inference. Nullary
source union cases still use the compact immediate-tag representation when that
optimization is enabled, but they keep `UnionValue` shape instead of private
option shape. Binding lowering now threads declared source-union return shape
through expected-shape lowering in all current lower-function paths, which fixes
annotated nullary constructors such as `let f () : ShadowOption = None`.
`--check-fsharp-union-constructors` covers shadowed option/value-option names
and real option/value-option positives. Verification: build,
`--check-fsharp-union-constructors`, `--check-fsharp-member-calls`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-char-predicates`, old-name source scan, option constructor and
pattern guard scans, and `textEngineUnicodeMiniConformanceFailuresBench` checksum
`0` at 2,175.33/s in a one-iteration smoke.

Scalar operator boundary follow-up, 2026-06-30: the remaining final-name-only
scalar/operator lowering holes are now behind FSharp.Core operator/function
identity gates. `truncate`, `op_Exponentiation`, `op_UnaryNegation`,
`op_Equality`, `op_Inequality`, `op_BooleanAnd`, `op_BooleanOr`,
`op_ComposeRight`, and `op_ComposeLeft` no longer get private math/operator
semantics solely because a source binding has that final name. The same gates
now cover return-shape inference, float constraint inference, direct
application lowering, extra-argument application lowering, and the normal
application lowering path. `--check-fsharp-scalar-operators` now includes local
shadows for all of those names plus a real FSharp.Core `truncate` positive.
Verification: build, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-char-predicates`, `--check-fsharp-union-constructors`,
old-name source scan, scalar-operator guard scan, whitespace scan, and
`textEngineUnicodeMiniConformanceFailuresBench` checksum `0` at 1,495.89/s in a
one-iteration smoke.

Scalar operator boundary addendum, 2026-06-30: the extra-argument fallback path
and partial equality/inequality closure path now use the same FSharp.Core
operator identity gates. The earlier pass fixed the primary application arms,
but fallback lowering still had raw `op_Equality`, `op_Inequality`, and
`op_Exponentiation` final-name branches, and partial equality/inequality could
still synthesize private comparison closures from a local same-named function.
`--check-fsharp-scalar-operators` now includes local partial-shadow cases for
`op_Equality` and `op_Inequality`; the scalar fallback guard scan is clean.
Verification: build, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-char-predicates`, `--check-fsharp-union-constructors`,
old-name source scan, scalar fallback guard scan, whitespace scan, and
`textEngineUnicodeMiniConformanceFailuresBench` checksum `0` at 2,868.62/s in a
one-iteration smoke.

Option.get fallback boundary follow-up, 2026-06-30: extra-argument and
all-argument fallback lowering no longer has raw `Option.get` branches. Both now
route through `shouldLowerFSharpOptionGet`, which preserves the legacy real
`Option.get` expression spelling while requiring FSharp.Core `OptionModule.Get`
identity or the normal shadow-aware option-operation gate. The collection
dispatch regression now includes a local `Local.Option.get` shadow alongside the
existing real `Option.get` positive. Verification: build,
`--check-fsharp-collection-dispatch`, `--check-fsharp-member-calls`,
`--check-fsharp-scalar-operators`, `--check-fsharp-char-predicates`,
`--check-fsharp-union-constructors`, option-get guard scan, old-name source
scan, whitespace scan, and `textEngineUnicodeMiniConformanceFailuresBench`
checksum `0` at 1,928.27/s in a one-iteration smoke.

Choice-case boundary follow-up, 2026-06-30: private FSharp.Core Choice lowering
now goes through `tryPrivateChoiceCaseInfo`, which refuses `ChoiceNOfM`
semantics when a source union case with the same simple name is known. This
covers return-shape inference, extra-argument application lowering, normal
application lowering, pattern environment inference, and pattern lowering.
`--check-fsharp-union-constructors` now includes a source union with
`Choice1Of2`/`Choice2Of2` cases plus real `Choice<int,int>` positives, verifying
source shadows keep `UnionValue`/source tags while real Choice cases still use
`ChoiceValue`. Verification: build, `--check-fsharp-union-constructors`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-char-predicates`,
choice private guard scan, old-name source scan, whitespace scan, and
`textEngineUnicodeMiniConformanceFailuresBench` checksum `0` at 2,619.86/s in a
one-iteration smoke.

Result-case boundary follow-up, 2026-06-30: source unions with cases named `Ok`
or `Error` can now coexist with real annotated `Result<'ok,'err>` constructors
and matches. Binding bodies with declared `ResultValue` return shape now route
through expected-shape lowering, so `let f () : Result<int,string> = Ok 1`
still lowers through private FSharp.Core Result semantics even when a source
union in the same module also defines `Ok`. Result pattern lowering now uses a
typed private-result guard: `ResultValue` scrutinees take private Result tags,
while source-union scrutinees keep source union tags.
`--check-fsharp-union-constructors` now covers source `Ok`/`Error` shadows plus real `Result`
positives in the same source file. Verification: build,
`--check-fsharp-union-constructors`, `--check-fsharp-member-calls`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-char-predicates`, result pattern guard scan, old-name source
scan, whitespace scan, and `textEngineUnicodeMiniConformanceFailuresBench`
checksum `0` at 2,611.65/s in a one-iteration smoke.

Bare conversion identity follow-up, 2026-06-30: the `set` and `dict` conversion
predicates now keep exact bare-name support for the real FSharp.Core top-level
functions while requiring the `ofList` member name for qualified `Set.ofList` /
`SetModule.OfList` forms. The collection dispatch regression now separates real
top-level `set`/`dict` positives from opened-local `set`/`dict` shadows so the
shadow scan cannot poison the real built-in environment. Verification: build and
`--check-fsharp-collection-dispatch`.

HighLang semantic-node verification follow-up, 2026-06-30: the CPS test suite
now explicitly checks that `FSharpCall` and `FSharpOp` remain F# semantic nodes
through HighLang optimization instead of being treated as JS calls or generic
machine ops. The stale RGBA-specific static-string map tests were removed after
the backend moved to the generalized string/string and pair-set static lookup
helpers; this restored the core CPS test project as a usable verification gate.
Verification: `dotnet build test-cps/Test.fsproj`,
`dotnet run --no-build --project test-cps/Test.fsproj`, F# compiler build,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`,
`--check-fsharp-member-calls`, old-name source scan, and whitespace scan.

Resolved F# callee follow-up, 2026-06-30: F# call lowering now constructs a
`ResolvedFSharpCallee` record carrying the source name, canonical alias target,
last name, and shadowing decision once, then routes scalar/core call lowering
through that explicit callee classification. The old tuple-shaped compatibility
predicates remain for unmigrated shape-inference and collection/BCL paths, but
the main scalar lowering path no longer re-derives source-vs-library meaning
from separate `funcName`/`canonicalFuncName`/`lastName` arguments at each match
arm. Build hygiene also improved: linear-IR benchmark counters now include
F# closure-call nodes, managed CSS benchmark scoring covers layer statements,
and managed style/text/layout benchmark score tables cover the newly added
display, border, overflow, and whitespace cases. Verification: clean F#
compiler build, `dotnet build test-cps/Test.fsproj`,
`dotnet run --no-build --project test-cps/Test.fsproj`,
`--check-fsharp-scalar-operators`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-member-calls`, old-name source scan, and whitespace scan.

Resolved F# callee shape-observation follow-up, 2026-06-30: the explicit
callee record now covers the array/list/seq/array2D/option/map/set/string,
static-library, collection-empty, core, scalar, and pipe helper families instead
of only the scalar/core path. Expression return-shape inference and both
local-function call-observation passes now resolve the callee once and pass that
classification through pipe/map/collection decisions, so a source call and an
opened library helper no longer get reinterpreted from loose
`funcName`/`canonicalFuncName`/`lastName` triples at each inspection point.
Tuple-shaped compatibility wrappers remained for direct application lowering,
some BCL/native/parser helper paths, and collection/string application cases;
those were the next cleanup target after this checkpoint. Verification: F#
compiler build, `dotnet build test-cps/Test.fsproj`,
`dotnet run --no-build --project test-cps/Test.fsproj`,
`--check-fsharp-scalar-operators`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-member-calls`, and active-source old-name scan.

Explicit HighLang call-semantics follow-up, 2026-07-04: the generic
`HighLang.Call` node was removed. HighLang now has only explicit
`RuntimeCall`, `JsCall`, `FSharpCall`, and `WasmCall` call forms, so no shared
pass can reinterpret an unqualified call differently depending on whether it
originated in JS or F#. The old semantic-validation warning for generic calls
and the migration-only rejection tests were removed; tests now cover the real
boundaries: legacy `Builtin` rejection, explicit semantic builtin preservation,
and source-specific call validation. JS diagnostics and F# layout compiler
walkers were updated to recurse through explicit call forms only. Verification:
`dotnet build test-cps/Test.fsproj --no-restore -v:minimal`, symbol scan for
removed generic-call names, full `dotnet run --no-build --project
test-cps/Test.fsproj`, F# layout compiler build,
`--check-fsharp-frontend-boundary`, `--check-fsharp-condition-semantics`,
`--check-fsharp-member-calls`, and `--check-fsharp-collection-dispatch`.

Resolved F# callee application-lowering follow-up, 2026-06-30: both application
lowering paths now create a resolved callee once and use it for pipe, core,
library, static-library, array/list/seq/array2D, option, map, set, string, and
collection-empty predicates. The fallback code still keeps the canonical name as
derived data for local-function and shape lookup, but library semantics are no
longer recomputed from loose name triples inside direct application match arms.
Remaining tuple-shaped call classifiers are now narrower: float math, numeric
parse/convert, BCL/native constructors, collection-empty shape lookup, and type
name shape lookup; these were the next cleanup targets after this checkpoint.
Verification: F# compiler build,
`dotnet build test-cps/Test.fsproj`,
`dotnet run --no-build --project test-cps/Test.fsproj`,
`--check-fsharp-scalar-operators`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-member-calls`, active-source old-name scan, whitespace scan, and
tracked diff whitespace check.

Resolved F# callee wrapper-removal follow-up, 2026-06-30: float math,
LanguagePrimitives, defaultof, numeric Parse/TryParse, System.Convert, BCL
string/collection/StringBuilder/stream constructors, typed empty/default
TypeApps, parser TryParse helpers, known static function probes, and the late
scalar/operator fallback now consume `ResolvedFSharpCallee` directly. The old
tuple-shaped compatibility helper API was removed, and the guard scan for
`shouldLowerFSharp...` / `tryClassify...` tuple wrappers is now clean. The
remaining name-pair consumers are non-F#-library boundaries: alias resolution
itself, fallback local-call shape lookup, native ABI probes, and source
record/union constructor lookup. Verification: F# compiler build,
`dotnet build test-cps/Test.fsproj`,
`dotnet run --no-build --project test-cps/Test.fsproj`,
`--check-fsharp-scalar-operators`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-member-calls`, `--check-fsharp-char-predicates`,
`--check-fsharp-union-constructors`, tuple-wrapper guard scan, active-source
old-name scan, whitespace scan, and tracked diff whitespace check.

Resolved native ABI callee follow-up, 2026-06-30: Native/document-world ABI
dispatch now has its own `ResolvedNativeAbiCallee` and
`shouldLowerResolvedNativeAbiCall` predicate instead of repeating
source-name-or-canonical-name checks in every lowering arm. This keeps the ABI
boundary separate from F# library identity while preserving the existing shadow
rule: real `Native.*` calls lower through explicit ABI/document-world helpers,
while local `Local.Native.*` and bare same-name functions remain ordinary source
calls. Verification: F# compiler build,
`--check-fsharp-native-abi`, `--check-fsharp-scalar-operators`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-member-calls`,
`dotnet build test-cps/Test.fsproj`,
`dotnet run --no-build --project test-cps/Test.fsproj`, active-source old-name
scan, whitespace scan, and tracked diff whitespace check.

Resolved Unicode UCD callee follow-up, 2026-06-30: Unicode UCD builtin lowering
now has its own `ResolvedUnicodeUcdCallee` carrying source, canonical, syntactic,
and last-name evidence. `tryLowerUnicodeUcdCall` consumes that boundary record
instead of rebuilding `[source; canonical; syntactic]` name lists internally.
This preserves the existing identity rule: real `Unicode.Ucd.*` functions lower
to UCD builtins, while local `Local.Unicode.Ucd.*` shadows remain ordinary
source calls. Verification: F# compiler build, `--check-fsharp-unicode-ucd`,
`--check-fsharp-member-calls`, `--check-fsharp-scalar-operators`,
`--check-fsharp-native-abi`, `dotnet build test-cps/Test.fsproj`,
`dotnet run --no-build --project test-cps/Test.fsproj`, active-source old-name
scan, whitespace scan, and tracked diff whitespace check.

Resolved List.contains follow-up, 2026-06-30: the remaining collection contains
lowering arms now consume the existing resolved F# list-module predicate instead
of directly checking source and canonical names for `List.contains`. This keeps
list-module identity at the explicit `ResolvedFSharpCallee` boundary and avoids
one more lowering-site rule where the same syntax could mean different things
depending on language origin. Verification: F# compiler build,
`--check-fsharp-collection-dispatch`, `--check-fsharp-member-calls`, targeted
raw-list-name scan, active-source old-name scan, whitespace scan, and tracked
diff whitespace check.

Resolved parser/TryParse callee follow-up, 2026-07-01: numeric `TryParse`
tuple-match lowering and parser helper lowering now consume `ResolvedFSharpCallee`
directly. Parser helper dispatch uses an explicit resolved predicate for
`ParserCombinators.*` / `Browser.ParserCombinators.*` identities instead of
inline source/canonical name checks in the application lowering arm. This keeps
the local-shadow rule centralized: real parser helpers lower through the typed
helper path, while `Local.ParserCombinators.*` remains an ordinary F# call.
Verification: F# compiler build, `--check-fsharp-member-calls`,
`--check-fsharp-char-predicates`, `--check-fsharp-scalar-operators`, targeted
parser/TryParse raw-name scan, active-source old-name scan, whitespace scan, and
tracked diff whitespace check.

Resolved callee ownership tightening, 2026-07-04: application fallback no longer
reclassifies Unicode UCD calls by appending fresh syntactic/callable candidate
names to an already-resolved callee. `resolveApplicationFSharpCallee` is the
single point that combines source, canonical, raw syntactic, alias, and callable
identity evidence; lowering consumes the resulting `SemanticFacts` only. The
parser-helper regression also now distinguishes shape metadata from source
ownership: shape-only `Values` entries do not shadow opened
`Browser.ParserCombinators.*` semantics, while entries marked through
`SourceValueNames` do. Verification: F# layout compiler build,
`--check-fsharp-unicode-ucd`, `--check-fsharp-native-abi`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-char-predicates`, `--check-fsharp-frontend-boundary`,
`--check-fsharp-condition-semantics`, `--check-fsharp-scalar-operators`, and
`dotnet build test-cps/Test.fsproj --no-restore -v:minimal`.

Resolved source-constructor follow-up, 2026-07-01: record-like and source-class
constructor lookup now share an explicit resolved source-constructor candidate
helper over `ResolvedFSharpCallee` instead of assembling source/canonical/last
name lists at the lowering sites. The helper is type-annotated as
`ResolvedFSharpCallee` so it cannot be inferred as another boundary record with
similar field names. Verification: F# compiler build,
`--check-fsharp-member-calls`, `--check-fsharp-union-constructors`,
`--check-fsharp-collection-dispatch`, targeted constructor raw-name scan,
active-source old-name scan, whitespace scan, and tracked diff whitespace check.

Resolved source-union constructor follow-up, 2026-07-04: application lowering no
longer falls back from a failed resolved-callee source-union check to
`hasSourceUnionCase env lastName` plus arity. Source union constructor detection
now goes through `tryResolvedSourceUnionCaseRequest`, which returns both the
matched request name and the simple case name. That keeps qualified constructor
evidence alive through arity selection while preventing ordinary same-final-name
calls from becoming constructors after the resolved callee boundary. Verification:
F# layout compiler build, `--check-fsharp-union-constructors`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-char-predicates`,
`--check-fsharp-frontend-boundary`, `--check-fsharp-condition-semantics`, and
`dotnet build test-cps/Test.fsproj --no-restore -v:minimal`.

Resolved qualified-library-operator follow-up, 2026-07-01: local-function
fallback classification now uses `isResolvedQualifiedFSharpLibraryOperator`
instead of separately checking source and canonical names with the raw
qualified-library predicate. Both direct and normal application lowering now
ask the explicit `ResolvedFSharpCallee` boundary whether a callee is a resolved
F# library operator before deciding that a same-shaped binding should not be
treated as a local function value. Verification: F# compiler build,
`--check-fsharp-member-calls`, `--check-fsharp-scalar-operators`,
`--check-fsharp-collection-dispatch`, targeted raw qualified-library scan,
active-source old-name scan, whitespace scan, and tracked diff whitespace check.

Parser char-predicate experiment removal, 2026-07-01: the old
`BENCHMARK_EXPERIMENT_FSHARP_PARSER_CHAR_PREDICATES` lowering path was removed.
Bare parser-local helpers such as `isWhitespace`, `isDigit`, `isHexDigit`,
`isIdentStart`, `isIdentChar`, and `isAttrNameChar` now have no alternate
compiler semantics, even under an env var. The typed `System.Char`/`Char`
predicate gate remains the semantic path for character predicates. Verification:
F# compiler build, `--check-fsharp-char-predicates`,
`--check-fsharp-member-calls`, `--check-fsharp-scalar-operators`, parser-char
experiment scan, active-source old-name scan, whitespace scan, and tracked diff
whitespace check.

Parser token-helper experiment removal, 2026-07-01: the old
`JS_FSHARP_INLINE_PARSER_TOKEN_HELPERS` path was removed from compiler source.
Application lowering no longer recognizes `cssPeekToken`/`htmlPeekToken` or
`cssAdvanceToken`/`htmlAdvanceToken` by source name, and binding-body lowering
no longer rewrites parser helpers named `cssPeekToken`, `htmlPeekToken`,
`cssAdvanceToken`, `htmlAdvanceToken`, or `skipWS`. The intermediate no-op
parser helper hook was removed from binding lowering as dead plumbing. Parser
helper optimization now remains limited to the explicit resolved
`ParserCombinators.*` boundary; repeated token-helper traffic should be handled
by generic representation, liveness, or codegen improvements. Verification:
F# compiler build, `--check-fsharp-char-predicates`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`,
parser-token hook scan, active-source old-name scan, whitespace scan, and
tracked diff whitespace check.

Resolved private union constructor follow-up, 2026-07-01: private
option/value-option, result, and choice constructor lowering now goes through
resolved-callee predicates instead of repeating raw final-name/source-union
checks at application and return-shape inference sites. The source-union shadow
rule is unchanged: source unions with cases named `Some`, `None`, `ValueSome`,
`ValueNone`, `Ok`, `Error`, or `ChoiceNOfM` still take source union semantics,
while real FSharp.Core private cases keep their compact typed representations.
Verification: F# compiler build, `--check-fsharp-union-constructors`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`, targeted
private-union raw-check scan, active-source old-name scan, whitespace scan, and
tracked diff whitespace check.

Private union pattern-boundary follow-up, 2026-07-01: option/value-option and
choice pattern lowering now use shared private-pattern predicates instead of
duplicating raw case-name/source-union checks in both pattern environment
inference and pattern lowering. Result patterns already used a shared predicate
and continue to share the same source-union shadow rule. Verification: F#
compiler build, `--check-fsharp-union-constructors`,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`, targeted
private-pattern raw-check scan, active-source old-name scan, whitespace scan,
and tracked diff whitespace check.

Source union constructor boundary follow-up, 2026-07-01: source union
construction lowering now routes through an explicit resolved source-union
helper instead of application paths reading `env.Types.UnionCases` directly.
Private option/result/choice recognition stays separate, and source union case
resolution still uses the existing constructor candidate logic. Verification:
F# compiler build, `--check-fsharp-union-constructors`,
`--check-fsharp-collection-dispatch`, source-union raw-map scan, active-source
old-name scan, whitespace scan, and tracked diff whitespace check.

Regression-lowering context follow-up, 2026-07-01: `lowerFunctionForEntry`
now reuses a parsed/type-shaped lowering context within the current compiler
process instead of reparsing and rebuilding source/type/alias context for every
entry inspected by semantic regression checks. The member-call regression now
runs with collected source classes in its helper environment, which exposed and
fixed a real constructor-boundary bug: qualified source constructor lookup no
longer falls back to the final simple name. A local `MemoryStream(value:int)`
class therefore no longer steals `System.IO.MemoryStream()`, and record/class
source constructor lookup uses the same qualified-source rule. Verification:
F# compiler build, timed `--check-fsharp-member-calls` at `0:42.71`,
`--check-fsharp-union-constructors`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, active-source old-name scan, source
constructor lookup scan, whitespace scan, and tracked diff whitespace check.

Top-level shape-inference source-class follow-up, 2026-07-01: top-level
function shape inference and function-shape diagnostics now receive the same
source class table as normal lowering. This removes another classless source
environment; only enum/constant/float synthetic helper environments still use
`Classes = Map.empty`. The member-call regression continues to exercise local
source classes that shadow BCL constructor names while qualified `System.*`
constructors keep BCL semantics. Verification: F# compiler build, timed
`--check-fsharp-member-calls` at `0:34.16`,
`--check-fsharp-union-constructors`, `--check-fsharp-collection-dispatch`,
classless-environment scan, active-source old-name scan, whitespace scan, and
tracked diff whitespace check.

Nullary source-union constructor follow-up, 2026-07-01: the zero-argument
source-union construction fallback no longer checks `env.Types.Unions`
directly from the application pattern name. It now uses the same resolved
source-constructor candidate boundary as records and source classes, and emits
the resolved union shape name instead of the syntactic final identifier. This
keeps qualified source syntax from acquiring semantics from an unrelated simple
union name. Verification: F# compiler build,
`--check-fsharp-union-constructors`, timed `--check-fsharp-member-calls` at
`0:35.58`, `--check-fsharp-collection-dispatch`, source-constructor raw-map
scan, active-source old-name scan, whitespace scan, and tracked diff whitespace
check.

Typed source-property boundary follow-up, 2026-07-01: annotated source-class
parameters now use source-class shapes in the same parameter-shape helpers used
by top-level lowering, local function inference, source-class constructors, and
source-class members. This fixed a real semantic leak where `value:
LocalStringish` could be typed enough for method calls but still have
same-named properties like `.Length` and `.Count` stolen by generic collection
length lowering. The name-based DotGet path and the qualified-name member path
now share explicit receiver-shape predicates: `.Length`, `.Count`, and
`.IsEmpty` require string/array/list/map/dictionary/set/stack/resize-array
shapes; `.IsSome` and `.IsNone` require option/value-option shapes; `.Value`
requires lazy/option/value-option shapes. Other source-class properties fall
through to source-class member/property lowering instead of changing meaning by
property name alone. Verification: F# compiler build, minimal
`LocalStringish.Length` lowered dump, timed `--check-fsharp-member-calls` at
`0:36.90`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, and `--check-fsharp-union-constructors`.

Scoped source-class type annotation follow-up, 2026-07-01: declared return
shapes, merged binding return shapes, typed expressions, downcasts, type
applications, and `new` target shapes now use the same source-class-aware type
shaper as parameters. This closes the next shape-loss path where a function
returning `LocalStringish : LocalStringish` could leave the caller without
source-class receiver evidence before a same-named property like `.Length`.
The member-call regression now includes returned-source-class receivers for
`StartsWith`, `Length`, and `Count`; the minimal returned `LocalStringish.Length`
dump lowers through the source-class property body. Verification: F# compiler
build, minimal returned-source-property lowered dump, timed
`--check-fsharp-member-calls` at `0:41.18`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`, and
`--check-fsharp-union-constructors`.

Array-backed instance method boundary follow-up, 2026-07-01: instance `Add`
and `Clear` no longer acquire JS-array semantics from method names alone.
`Add` keeps dictionary/hash-set/resize-array/stack lowering and only falls back
to array push for explicit `JsArrayValue` or `ArrayBackedListValue` receivers.
`Clear` now requires an explicit array-backed mutable receiver shape before
emitting `method_arr_splice`; unknown receivers stay ordinary member calls. The
member-call regression now covers unknown `value.Add(1)` and `value.Clear()`,
and the minimal dump shows `fsharp_call(value.Add)` / `fsharp_call(value.Clear)`
instead of array builtins. Verification: F# compiler build, minimal
unknown-receiver lowered dump, timed `--check-fsharp-member-calls` at `0:40.10`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`, and
`--check-fsharp-union-constructors`.

Enum instance method boundary follow-up, 2026-07-01: `HasFlag` now requires an
`EnumValue` receiver before lowering to an integer bit test. Unknown receivers
no longer acquire enum semantics from the method name and remain ordinary member
calls. The member-call regression includes both a real flagged source enum and
an unknown `value.HasFlag(1)` receiver; the minimal dump shows
`ICmp(IAnd(value, flag), flag)` for the enum case and
`fsharp_call(value.HasFlag)` for the unknown case. Verification: F# compiler
build, minimal HasFlag lowered dump, timed `--check-fsharp-member-calls` at
`0:41.39`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, and `--check-fsharp-union-constructors`.

Object `ToString` receiver boundary follow-up, 2026-07-01: instance `ToString`
no longer lowers unknown receivers through generic F# string conversion by name
alone. Known typed F# receivers still lower through typed string conversion,
strings/builders keep their dedicated paths, and unknown receivers remain
ordinary member calls. The
member-call regression now covers unknown `value.ToString()` and typed
`int.ToString()`. The minimal dump shows `fsharp_call(value.ToString)` for the
unknown case and `fsharp_int64_to_string(...)` for typed `int`. Verification:
F# compiler build, minimal ToString lowered dump, timed
`--check-fsharp-member-calls` at `0:42.63`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`, and
`--check-fsharp-union-constructors`.

F# array-backed `ToString` correction, 2026-07-04: F# arrays/lists no longer
pretend `.ToString()` is JS `method_arr_join`. Those receivers now remain
ordinary member calls until the compiler/runtime has real .NET array/list
`ToString` support; typed scalar `int`/`char`, `string`, and `StringBuilder`
paths still use explicit F# string conversion semantics. Verification: F#
compiler build, `test-cps`, `--check-fsharp-member-calls`, and
`--check-fsharp-collection-dispatch`.

F# string concat join cleanup, 2026-07-04: the last `String.concat` fallback to
JS `method_arr_join` was removed. Proven F# list/array/resize-array string
collections now use the typed traversal path only; if the semantic gate admits a
shape without a typed traversal, lowering fails visibly instead of silently
switching to JS array semantics. `System.String.Join` and `String.concat`
regressions now both assert that lowered code does not contain `method_arr_join`.
Verification: F# compiler build, `test-cps`, `--check-fsharp-member-calls`, and
`--check-fsharp-collection-dispatch`.

Source constants in shape inference follow-up, 2026-07-04: top-level function
shape inference now receives the source top-level constant map separately from
semantic constants, matching the main lowering environment. Source constants
therefore remain source values during analysis even when their qualified path
looks like a framework enum/static value such as
`System.StringComparison.OrdinalIgnoreCase`. The function-shape diagnostic path
also stopped seeding the first entry parameter as `int32`; diagnostics now use
the same unseeded inference default as entry lowering unless source annotations
provide stronger evidence. Verification: F# compiler build,
`--check-fsharp-member-calls`, `--check-fsharp-condition-semantics`,
`--check-fsharp-frontend-boundary`, `--check-fsharp-scalar-operators`,
`--check-fsharp-semantic-boundary-entry-many textEngineMetricsBench
experiments/fcs-renderer/src/FSharpTextEngineBench.fs`, and
`--check-fsharp-semantic-boundary-entry-many scoreDirectParsedComponentValueCalc
experiments/fcs-renderer/src/FSharpHtmlLayoutBench.fs`.

Exact source-storage fallback follow-up, 2026-07-04: shared reference lowering
now checks exact source-owned storage (`LocalValues`, `TopValues`, and
`SourceConstants`) before consulting F# semantic constant metadata. This fixes
the next boundary leak where a source constant or aliased source value with a
framework-looking path could still be stolen by external enum/static metadata
inside `tryLowerResolvedReference` or `lowerAliasedReference`. The broader
`Values` shape map remains below semantic fallback because it still mixes source
and reflected semantic shape evidence; splitting that map is still future
cleanup. Verification: F# compiler build, `--check-fsharp-member-calls`,
`--check-fsharp-scalar-operators`, `--check-fsharp-frontend-boundary`,
`--check-fsharp-condition-semantics`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-semantic-boundary-entry-many textEngineMetricsBench
experiments/fcs-renderer/src/FSharpTextEngineBench.fs`, and
`--check-fsharp-semantic-boundary-entry-many scoreDirectParsedComponentValueCalc
experiments/fcs-renderer/src/FSharpHtmlLayoutBench.fs`.

Source-owned value-shape split follow-up, 2026-07-04: `LowerEnv.Values` is no
longer used as source ownership proof by value/callable resolution or by
receiver/member classification rules that require a source-owned target. The
new `SourceValueNames` set carries which `Values` entries are source bindings,
while reflected member shapes remain plain shape evidence. Top-level lowering,
entry lowering, document-world lowering, and top-level shape inference seed
`SourceValueNames` from source bindings and parameter values; synthetic
regression envs now mark source-owned shadow values explicitly. Callable shape
resolution, record field lookup, record-path fallback lowering,
instance-member receiver tests, and `LongIdentSet` property-set gates now use
exact source storage or `SourceValueNames` instead of trusting raw `Values`.
Local-function fallback classification in both expected-shape application
lowering and normal application lowering now uses source-callable shape lookup
instead of raw `Values`, so reflected function shapes do not make a call look
like a source local function. Unknown local `HL.Var` shape refinement before
typed property/member lowering now uses the same source-owned helper instead of
raw `Values`, so reflected receiver shapes cannot activate F# typed member
semantics. The same source-owned receiver refinement now also gates expected
argument-shape inference for instance calls and unresolved instance-method
lowering. Bare fallback path lowering still emits unresolved `HL.Var` nodes,
but now annotates them with concrete shapes only from source-owned values; a
shape-only `Values` entry no longer makes `shapeOnlyString.Length` look like a
typed string property. Alias fallback now follows the same rule: a shape-only
alias target still produces an unresolved variable, but without a concrete
shape from raw `Values`. `LongIdent` shape inference now also applies this
boundary to final-name fallback: `missing.Length` no longer infers from a
shape-only `Length` entry in `Values`, while an explicitly source-owned
`Length` entry still carries its shape. Bare nonlocal identifier shape
inference now follows the same rule: `ghost` no longer gets `StringValue` from
a shape-only `ghost` entry, while a source-owned `ghost` still carries its
shape. Source locals now also shadow same-name zero-field source union cases
during shape inference; a visible source union case `ghost` still infers its
union shape when unshadowed, but a local `ghost: string` remains `StringValue`.
Application lowering now applies the same source-callable shadow rule before
standalone source-union construction fallback: a local function named `Pair`
inside a module that also has a union case `Pair` remains an int-returning
source call instead of becoming `Token.Pair`. Application result-shape inference
uses the same boundary for function-shape fallback: `ghost 1` no longer gets a
return shape from a shape-only
`ghost: FunctionValue` entry, while a source-owned `ghost` still carries its
return shape. The late
qualified-function fallback used by source-callable recovery also enumerates
only exact/source-owned value names before accepting a `FunctionValue`, so
reflected function shapes no longer manufacture source callables. The
member-call regression now covers both shape-only and source-owned record-path
metadata: a shape-only
`ghost: UniqueRecord` entry cannot lower `ghost.OnlyOne`, while a source-owned
entry can, and shape-only `shapeOnlyString: string` metadata cannot refine an
unknown local var shape or annotate a bare fallback path, alias fallback value,
bare identifier inference, qualified final-name inference, or application
result shape; it also covers local-over-union shape shadowing for identifiers
and callables. This lets a shape-only `Values` entry for
`System.StringComparison.OrdinalIgnoreCase` keep semantic enum lowering, while a
source-owned entry with the same name still shadows the enum. Verification: F#
compiler build,
`--check-fsharp-member-calls`, `--check-fsharp-frontend-boundary`,
`--check-fsharp-scalar-operators`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-condition-semantics`,
`--check-fsharp-semantic-boundary-entry-many textEngineMetricsBench
experiments/fcs-renderer/src/FSharpTextEngineBench.fs`,
`--check-fsharp-semantic-boundary-entry-many scoreDirectParsedComponentValueCalc
experiments/fcs-renderer/src/FSharpHtmlLayoutBench.fs`, and
`--check-fsharp-semantic-boundary-entry-many directBlockRootGeometryBench
experiments/fcs-renderer/src/FSharpDirectLayoutBench.fs`.

HighLang condition construction got the same cleanup pass: the old compatibility
`whileLoop` and imperative-style `While` helpers were removed from
`compiler/IR/HighLang.fs`. Shared/generated HighLang now has to call the
domain-specific helpers (`rawBoolWhileLoop`, `fsharpBoolWhileLoop`,
`jsBoolValueWhileLoop`, or `jsTruthyWhileLoop`) so loop construction cannot hide
whether the branch expects raw scalar bools, F# bools, tagged JS bool values, or
JS truthiness.

The legacy builtin migration normalizer was also removed from
`compiler/IR/HighLang.fs`. Existing regression tests still build legacy
`HL.Builtin` fixtures, but the conversion to explicit `SemanticBuiltin` refs now
lives in `test-cps/HighLangOptimizeTests.fs` as a private test-only helper. The
shared IR module no longer exposes a production API that can turn string
builtin names into semantic domains after the fact.

Resolved source-union constructor inference follow-up, 2026-07-04: local-use
shape inference now consumes the same resolved `(requestName, caseName)` pair as
application lowering. It no longer resolves the callee semantically and then
asks `resolveUnionCaseForArgExprs` to rediscover the union from raw `funcName`
plus final case name. The union-constructor regression now has two qualified
source unions that both expose `Item`; `QualifiedA.Item` and `QualifiedB.Item`
must infer and construct their own union types instead of falling through,
choosing the wrong duplicate case, or collapsing the result shape to
`UnknownValue`. The follow-up also fixed relative qualified return annotations:
`QualifiedA.Duplicate` inside module `FSharpUnionConstructorRegression` now
resolves before the unqualified `Duplicate` alias. If a path still produces a
F# aggregate constructor semantic builtin with unknown local shape, the frontend
recovers `RecordValue`/`UnionValue` from the explicit builtin metadata.
Verification: F# compiler build and `--check-fsharp-union-constructors`.

Application callee classification follow-up, 2026-07-04: application lowering no
longer recomputes source-callable shadowing from fresh `funcName`/`lastName`
candidate lists. The resolver owns that decision and exposes it through
`ResolvedFSharpCallee.Resolution`; dispatch now uses a single
`resolvedFSharpCalleeIsSourceBinding` predicate before consuming semantic
intrinsic facts. This keeps intrinsic handling on resolved metadata instead of
late syntactic-name checks. Verification: F# compiler build,
`--check-fsharp-member-calls`, `--check-fsharp-union-constructors`, and
`--check-fsharp-frontend-boundary`.

Type-application semantic classification follow-up, 2026-07-04:
`TypeApp` lowering and shape inference now use
`ResolvedFSharpCallee.Resolution` directly for generic semantic values such as
`Array.empty<int>`, `List.empty<int>`, `Seq.empty<int>`, and `defaultof<int>`.
The old local `typeAppHasSourceBinding`/`typeAppHasSourceValueBinding` scans
rebuilt source-shadowing answers from candidate names after callee resolution.
Collection-empty regression coverage now also asserts that semantic collection
empties are not source bindings and that source-binding callees suppress the
semantic fact path. Verification: F# compiler build,
`--check-fsharp-collection-dispatch`, `--check-fsharp-scalar-operators`, and
`--check-fsharp-frontend-boundary`.

External enum/source-union precedence follow-up, 2026-07-04: qualified external
enum resolution no longer asks whether any source union anywhere has the same
simple case name. That global simple-name scan could make an unrelated source
DU case named `OrdinalIgnoreCase` suppress
`System.StringComparison.OrdinalIgnoreCase`. The resolver now suppresses
external enum metadata only when the requested qualified path itself denotes a
source union case in the current type environment; exact source constants and
source enums still win before semantic enum metadata. Verification: F# compiler
build, `--check-fsharp-member-calls`, `--check-fsharp-union-constructors`, and
`--check-fsharp-collection-dispatch`.

Application callee-resolution follow-up, 2026-07-04: application shape
inference, local/top-level call-shape observation, expected-shape application
lowering, source-union constructor probing, and normal application lowering now
share `resolveApplicationFSharpCalleeFromExpr` instead of reconstructing
`funcName`/`lastName`/alias evidence independently. The focused regression
forces a `"<unknown>"` expression-name path for
`System.String.IsNullOrEmpty "x"` and verifies that the AST-qualified callee
still carries the typed BCL semantic fact and that return-shape inference uses
the same application resolver. While tightening this, the old globally unique
suffix aliases were removed from per-binding source alias maps: a nested
`Shadow.Some` binding must not become a bare-visible `Some` outside `Shadow`
just because no other source binding has that suffix. Same-module, opened
module, explicit, and relative qualified aliases remain. Verification: F#
compiler build, `--check-fsharp-member-calls`,
`--check-fsharp-union-constructors`, `--check-fsharp-collection-dispatch`,
`--check-fsharp-scalar-operators`, `--check-fsharp-frontend-boundary`,
`--check-fsharp-condition-semantics`, `--check-fsharp-unicode-ucd`,
`--check-fsharp-native-abi`, and `test-cps`.

The normal application lowering path also stopped rebuilding a private
`semanticFacts`/`hasSemanticFact` mini-API. It now calls the same
`shouldLowerResolved...` and `tryResolved...` helpers used by shape inference
and expected-shape lowering, so source-binding suppression and semantic
classification stay behind one resolved-callee API instead of being hand-coded
inside dispatch.

Static value-reference follow-up, 2026-07-04: F# value references now resolve
to a `ResolvedFSharpValueReference` record carrying the requested name,
canonical name, optional source owner, optional semantic name, and typed
semantic facts. The old `normalizeFSharpValueReference` union remains as a
compatibility wrapper, but semantic consumers now read facts from the resolved
record so same-spelling source values make framework enum/static-value facts
inert. Regression coverage asserts that an exact source
`System.StringComparison.OrdinalIgnoreCase` owns the reference with no active
semantic enum facts, while an unowned shape-only value entry still resolves to
the typed `System.StringComparison` enum fact. Verification: F# compiler build,
`--check-fsharp-member-calls`, `--check-fsharp-union-constructors`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-frontend-boundary`,
`--check-fsharp-condition-semantics`, and `test-cps`.

HighLang condition-boundary follow-up, 2026-07-04: added a regression that
`HL.IfFSharpBool` remains an explicit F# condition in HighLang, then lowers to
`Core.TIfRawBool` only at the HighLang-to-Core boundary. This documents the
current representation contract: F# source booleans are still visible before
Core, and the raw `0`/`1` branch interpretation starts at Core rather than being
silently shared with JS truthiness or tagged JS bools. Verification: F# compiler
build and `test-cps`.

Static value-reference consumer follow-up, 2026-07-04: framework static values,
float constants, integer constants, and external enum cases now have
record-consuming helpers over `ResolvedFSharpValueReference`; the older
string-taking helpers just resolve the reference and delegate. The central
resolved-reference fallback resolves once, checks source-owned storage/shape
first, and refuses typed semantic facts when the resolved reference is
source-owned. This removes another local "name means framework value" decision
from identifier/path lowering while preserving the existing compatibility entry
points. Verification: F# compiler build, `--check-fsharp-member-calls`,
`--check-fsharp-union-constructors`, `--check-fsharp-frontend-boundary`, and
`--check-fsharp-condition-semantics`.

Function-param shape lookup follow-up, 2026-07-04: call argument adaptation and
under-application closure generation no longer activate `FunctionParamShapes`
from ad hoc `expressionName`/last-name candidate lists. They now resolve the
application callee and require `SourceBindingCallee` before using source
function parameter-shape metadata. The member-call regression includes a parsed
`System.Math.Round` application with a poisoned local `Round` alias/param-shape
entry and asserts that the local metadata does not leak into the explicit
framework call. Verification: F# compiler build and `--check-fsharp-member-calls`.

Resolved source-callable shape follow-up, 2026-07-04: application return-shape
lookup, fallback call-shape lookup, function-value parameter-shape probing, and
`FunctionParamShapes` lookup now share `resolvedSourceCallableCandidateNames`.
That helper returns candidates only for `SourceBindingCallee`; semantic
framework callables expose no source-callable names to shape lookup. This
removes another copy of post-resolution `expressionName`/last-name candidate
construction. Regression coverage asserts that a source-owned
`System.String.IsNullOrEmpty` exposes source candidates, while the semantic BCL
callable exposes none. Verification: F# compiler build,
`--check-fsharp-member-calls`, and `--check-fsharp-frontend-boundary`.

Function shape-observation follow-up, 2026-07-04: recursive/local and
top-level function parameter inference now also use resolved source-callable
metadata before recording direct or higher-order call observations. The old path
observed calls by final `lastName`; now source-owned `ghost 1` still records an
argument shape, while semantic `System.String.IsNullOrEmpty "x"` does not record
a fake local/top-level `IsNullOrEmpty` observation. Verification: F# compiler
build and `--check-fsharp-member-calls`.

Collection callable-argument follow-up, 2026-07-04: the remaining collection
callable-argument probes now go through resolved source-callable callee
metadata instead of rebuilding local `expressionName`/last-name candidate lists.
The shared helper keeps lambda syntax callable by construction, treats
source-owned function metadata as callable, and makes function-param metadata an
explicit opt-in for the expected-shape path. Semantic BCL callables no longer
become higher-order source functions by final-name collision. Verification:
F# compiler build, `--check-fsharp-member-calls`,
`--check-fsharp-frontend-boundary`, `--check-fsharp-union-constructors`,
`--check-fsharp-condition-semantics`, and `test-cps`.

Applied-function shape inference follow-up, 2026-07-04: higher-order collection
and pipeline shape inference now also consumes `resolvedSourceCallableCandidateNames`
instead of rebuilding source candidates from `expressionName`, `fnLastName`, and
current-module guesses. A new regression keeps `List.sumBy ghost [1]` working
when `ghost` is source-owned, while a deliberately poisoned
`System.String.IsNullOrEmpty` function-return map no longer shapes
`List.sumBy System.String.IsNullOrEmpty ["x"]`. Verification: F# compiler
build, `--check-fsharp-member-calls`, `--check-fsharp-frontend-boundary`,
`--check-fsharp-union-constructors`, `--check-fsharp-condition-semantics`, and
`test-cps`.

Fallback callable predicate follow-up, 2026-07-04: expected-shape and normal
application fallback dispatch now use a shared
`resolvedSourceCallableHasFunctionValue` helper instead of probing
`resolveSourceCallableValueShape env funcName/lastName` directly. The expected
shape path keeps its explicit bare-local callable exception, but same-spelling
semantic and shape-only callables no longer become fallback F# function values
after callee resolution. Verification: F# compiler build,
`--check-fsharp-member-calls`, `--check-fsharp-frontend-boundary`,
`--check-fsharp-union-constructors`, `--check-fsharp-condition-semantics`, and
`test-cps`.

Application shape final-fallback follow-up, 2026-07-04: the last
`inferExprShape` application fallback no longer probes `functionReturnShapes` or
source-owned `Values` by `lastName` after resolved source/semantic dispatch has
failed. Source-owned function applications still infer through
`directReturnShape` and resolved source-callable candidates; an explicit
unknown `System.NotReal.Semantic "x"` call with poisoned `Semantic` and
`System.NotReal.Semantic` return-shape metadata now remains `UnknownValue`.
Verification: F# compiler build and `--check-fsharp-member-calls`.

Local numeric parameter inference follow-up, 2026-07-04: the local numeric
shape pass now resolves each application once with the shared application callee
resolver and classifies arithmetic/comparison/conversion constraints from the
resolved callee. It no longer recomputes `expressionName`/`lastName` for every
numeric predicate. A regression with a source-owned local `max` binding confirms
`max value 1.0` does not infer `value` as float through the semantic core
`max`. Verification: F# compiler build and `--check-fsharp-member-calls`.

TypeApp and F# resize-array intrinsic follow-up, 2026-07-04: TypeApp lowering
and shape inference for `Array.empty`, `List.empty`, `Seq.empty`, `Map.empty`,
and `defaultof` now use the shared application callee resolver instead of local
`innerName`/final-name probes. F# string split, `StringBuilder.Append`, and
typed resize-array/stack/hash-set writes now emit F# semantic resize-array
intrinsics; `fsharp_resize_array_splice` was added as a normal F# intrinsic
alias for clear/remove-style operations so F# lowering no longer leaks
`method_arr_push`, `arr_set`, `method_arr_splice`, `arr_len_smi`, or
`runtime_length` into the F# semantic boundary for the CSS parser color path.
Verification: F# compiler build, `test-cps`, `--check-fsharp-member-calls`,
`--check-fsharp-collection-dispatch`, `--check-fsharp-frontend-boundary`,
`--check-fsharp-union-constructors`, `--check-fsharp-condition-semantics`,
`--check-fsharp-semantic-boundary-entry-many textEngineMetricsBench
experiments/fcs-renderer/src/FSharpTextEngineBench.fs`,
`--check-fsharp-semantic-boundary-entry-many directBlockRootGeometryBench
experiments/fcs-renderer/src/FSharpDirectLayoutBench.fs`, and
`--check-fsharp-semantic-boundary-entry-many scoreDirectParsedComponentValueCalc
engine/ParserCombinators.fs engine/CssParser.fs
experiments/fcs-renderer/src/FSharpHtmlLayoutBench.fs`.

F# resize-array IndexOf follow-up, 2026-07-04: typed F# array-backed `IndexOf`
now emits `fsharp_resize_array_index_of` / `fsharp_resize_array_index_of_from`
wrappers instead of leaking JS `method_arr_indexOf` through HighLang. This keeps
the current JS-array-backed runtime implementation as an alias while preserving
F# collection semantics in the compiler IR. Verification: F# compiler build,
`--check-fsharp-member-calls`, `--check-fsharp-collection-dispatch`, and
`--check-fsharp-semantic-boundary-entry-many parseHtmlShapeBench engine/Dom.fs
engine/ParserCombinators.fs engine/HtmlParser.fs
experiments/fcs-renderer/src/FSharpHtmlRealParserBench.fs`.

F# array-backed pop follow-up, 2026-07-04: `Stack.Pop` and other typed F#
array-backed collection pops now emit `fsharp_array_backed_pop` instead of
falling through to JS `method_arr_pop`. The helper is a normal F# semantic
intrinsic with a JS runtime alias, so the backend can keep the current array
implementation without letting HighLang conflate F# stack semantics with JS
array semantics. Verification: F# compiler build, `test-cps`,
`--check-fsharp-member-calls`, and `--check-fsharp-collection-dispatch`.

## Parked

| Topic | Resume when |
|---|---|
| Whole-program optimization | `ProgramOptimizationContract` can distinguish private F# layout data from pinned DOM/runtime/JS contracts. |
| Broad helper/source inlining | Generated code shows it removes more branch/field traffic than it clones. |
| Representation specialization across boundaries | Conversions are explicit at public JS/DOM/runtime edges. |

## Tracker Hygiene

- Remove default-on pass details once checksums, tests, and benchmark rows have
  absorbed them.
- Keep only active A/B results, semantic boundaries, and the next inspection
  queue here.
- Rerun the .NET yardstick after parser source or fixture changes.

## Commands

Verification before default-enabling risky optimizer work:

```bash
dotnet build test-cps/Test.fsproj --no-restore
dotnet run --no-build --project test-cps/Test.fsproj
dotnet build experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj --no-restore
dotnet run --no-build --project experiments/fcs-renderer/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj -- --check-pinned-contracts
```

Refresh parser rows by running `--benchmark-fsharp-parser-entry-many` for
`parseCssShapeBench css 100` while the CSS 500 crash is still open,
`tokenizeCssBench css 500` over `engine/ParserCombinators.fs`,
`engine/CssParser.fs`, and `experiments/fcs-renderer/src/FSharpCssRealParserBench.fs`;
`parseHtmlShapeBench html 500` and `tokenizeHtmlBench html 500` over
`engine/Dom.fs`, `engine/ParserCombinators.fs`, `engine/HtmlParser.fs`, and
`experiments/fcs-renderer/src/FSharpHtmlRealParserBench.fs`; and
`--benchmark-dotnet-parsers 500` for the managed yardstick. Use
`JS_COMPILE_IR_TIMING=1`, `JS_LOWIR_OPT_TRACE=1`, and a fresh
`JS_DUMP_IR_CODE_PREFIX` when inspecting code shape.
