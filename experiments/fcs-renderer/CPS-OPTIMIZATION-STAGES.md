# CPS Optimization Stages

Date: 2026-06-16

This is the stage and representation reference. It should record current rules, not completed experiment history.
Functional CPS and join-point research details live in `FUNCTIONAL-CPS-OPTIMIZATION-TRACKER.md`.

## Representation Invariants

- `JsNewArray` is only for JavaScript array semantics.
- F# `T[]` is a fixed-length F# array/vector, not a resizable JS array.
- F# `ResizeArray<T>` is a dynamic vector object/builder, not an F# array and
  not a list. Current F# lowering still uses a private JS-array-backed vector
  path for `ResizeArray` as temporary implementation debt; do not expose that as
  JS semantics or use it as proof for fixed F# arrays/lists.
- F# lists are nil/cons values, not arrays.
- F# list indexed access walks cons cells. It is not raw slot/index access on
  the cons representation.
- F# list-producing collection helpers must preserve list shape even when the
  element payload shape is incomplete. In particular, `List.choose` over
  partially-applied or value-bound callbacks still returns a `ListValue`; its
  `.Length` must lower through F# cons-list length, not generic
  `runtime_length`.
- F# maps use map-specific shape and operations, even when a literal private map
  has a compact backing representation. In the current private list-backed map
  representation, `Map.Count` lowers through F# list length; it must not fall
  through to generic JS/runtime length or JS array length.
- F# tuples, records, DUs, and options are fixed F# aggregates behind F# constructors/projections.
- F# option equality is structural F# equality. `None = None` is true,
  `Some _ = None` is false, and `Some a = Some b` must compare the payload
  with the payload's typed equality. Do not lower option equality as pointer
  equality or tag-only union equality.
- Nullary private F# DU cases may use immediate SMI tags only behind typed F# union operations.
- DOM/shared data is the JS/F# ABI boundary. Hidden-slot/shared-object layout belongs there, not in normal private F# data by default.
- Dedicated heap/runtime layouts for normal F# arrays, lists, records, DUs,
  tuples, options, and dynamic vectors are expected. They must sit behind
  F#-named operations so JS interop nodes keep JS semantics.
- F# array, tuple, cons, record, and union constructors lower to
  `LetFSharpPackedAggregate`, not `LetJsNewArray`. The current backend may still
  share a compact physical allocation path internally, but the IR semantics are
  F# aggregate semantics.
- Signed F# scalar fields stored in compact 32-bit SMI aggregate slots must be
  sign-extended when loaded through SMI field-get builtins before untagging or
  widening. Reference field getters still load unsigned heap offsets; do not
  make a blanket zero/sign-extension rule across both paths.
- F# record update is a record copy/update over typed record fields. It is not
  hidden-slot mutation and not JS object spread.
- F# scalar string conversion is typed F# conversion. `string x` and
  `.ToString()` for known strings, chars, and ints must lower through F# string
  helpers or typed char conversion, not through JS array join or generic JS
  stringification.
- F# typed float lowering distinguishes raw local float64 bits from tagged
  number values. `RawFloat64Value` is a local F# scalar representation;
  `FloatValue` remains the tagged JS/F# number value. Tagged lowering is the
  default; raw float intrinsics are opt-in with
  `JS_FSHARP_RAW_FLOAT_INTRINSICS=1`. Raw floats may use raw float intrinsics for
  arithmetic and comparisons, but they must be boxed before storage in F#
  aggregate slots or JS arrays, unboxed on shaped aggregate reads, and adapted
  at known direct F# call boundaries when caller and callee parameter shapes
  differ.
- F# string/collection helpers keep F# semantics even when they use temporary
  builder storage internally. `for c in text` binds `CharValue`, `String.Split`
  overloads honor typed char separators/options, and `String.concat` over F#
  arrays/lists must not route through JS `Array.join`.
- F#-lowered local closures must reach HighLang as named closure values, currently
  through `HL.LetRec` plus closure creation. Do not emit raw `HL.Lambda` from
  F# lowering unless the downstream HighLang/CFG path has an explicit lambda
  contract for it.
- Current remaining debt: a dedicated `ResizeArray` physical layout. Its private
  builder path currently maps through JS array ABI helpers such as
  `arr_alloc_empty_capacity`, `method_arr_push`, length, and indexed get. Do not
  use that temporary vector backing as permission to optimize normal F# data as
  JS arrays.
- JS array ABI fast paths are legal in generic LowCodeGen only for JS array
  builtins such as `arr_len_smi`, `arr_get_index`, and `method_arr_push`. They
  must use the shared `TypedPtr.Offsets` layout constants and do not imply any
  F# data representation choice.
- HighLang condition nodes carry language/representation intent. `HL.IfJsBool`
  branches on values already normalized to the JS boolean representation;
  `HL.IfFSharpBool` is for F# source booleans; `HL.IfRawBool` is for
  helper/machine scalar booleans; `HL.IfJsTruthy` is for JavaScript truthiness
  and must lower through explicit JS truthiness helpers. F# bool conditions may
  collapse to raw `0`/`1` branches only at the HighLang-to-Core boundary, where
  the representation contract is explicit. After that boundary, the split is
  preserved through CFG, CPS, Linear CPS, LowIR, and codegen as
  `*JsBool`/`CaseJsBool` and `*RawBool`/`CaseRawBool` nodes.
- HighLang semantic-domain classification is now explicit for source-neutral,
  F#, JavaScript, shared ABI, runtime, and machine operations. CPS, Linear CPS,
  and LowIR primitive nodes expose the same classifier from their string builtin
  names and closed JS/machine primops. This is the current bridge while builtin
  metadata remains name-based; passes must still treat explicit JS structural
  nodes and JS-classified builtins as JavaScript semantics.
- HighLang has no generic string-classified `Builtin` node. Builtin-like
  operations that enter HighLang must use `SemanticBuiltin` with an explicit
  semantic domain, operation name, and known/unknown result shape. Lower IR
  legacy builtin nodes may still exist while their boundaries are cleaned up,
  but HighLang frontends must not depend on a later pass guessing semantics from
  a raw builtin string.
- HighLang call sites must carry their ABI/source semantics explicitly as
  `RuntimeCall`, `JsCall`, `FSharpCall`, or `WasmCall`. There is no generic
  `HighLang.Call` node for a later pass to reinterpret; frontends must choose
  the call form before entering shared HighLang optimization.
- F# scalar predicates, integer arithmetic, bitwise operations, and shifts must enter HighLang as F#
  semantic operations, not as source/library-shape-specific rewrites to generic
  machine ops. `FSharpOp` currently carries typed integer comparisons and
  integer binary arithmetic with width and signedness. Core expansion is still
  a bridge, but the contract is that later optimization sees the
  source-language operation explicitly instead of inferring it from final
  identifier names or benchmark source layout.
- F# scalar operator recognition must reject both raw and canonical local/value
  bindings before producing `FSharpOp`. A bare final name such as
  `op_LessThan`, `op_Addition`, `op_BitwiseAnd`, or `op_LeftShift` is not enough evidence: if the resolved
  identity is a local function or other value, it remains an ordinary F# call.

## Pinned Contracts

Whole-program optimization may rewrite only data and calls private to the compiled F# slice. Pinned contracts are observable by JS, the shared runtime, snapshots, or callbacks.

| Pinned contract | Examples | Rule |
|---|---|---|
| Shared DOM/F# heap records | `DomNode`, shared hidden-slot field numbers, object/prototype identity | Do not reorder, retag, compact, remove, or privatize. |
| Shared globals/prototypes | `document`, `window`, `__domRoot`, document-world prototypes | Treat as public roots. Do not DCE, rename, fold, or privatize through global reachability. |
| Registered builtins/runtime entries | Builtin names, arities, effect metadata, managed callback addresses, snapshot registry entries | Use metadata for CSE/DCE/safepoints, but do not rewrite the ABI as private code. |
| Runtime callbacks/exported interop values | DOM methods/properties, CPS exports, managed callbacks, public trampolines | Treat as escaping ABI boundaries; convert private data before crossing. |
| Private F# layout/parser data | Parser/layout records, DUs, tuples, options, arrays, cons lists, builders not reachable from pinned contracts | Eligible for scalar replacement, layout specialization, allocation sinking, and private representation changes. |

Pinned reachability is transitive. If private data is stored into a shared DOM object/global, passed to a registered builtin without stronger metadata, captured by a callback, or returned through a public interop entry, it becomes shared from that point unless the pass inserts an explicit conversion.

The compiler-side carrier is `Js.IR.Types.ProgramOptimizationContract`. The default contract is open-world; parser benchmarks and tiered-up JS must not inherit closed-world assumptions from environment variables alone.

## Stage Placement

| Stage | Use for | Avoid |
|---|---|---|
| F# to HighLang | Preserve source type/representation intent; emit F#-named operations; preserve top-level sharing; recognize narrow source-proven static data or exact helper patterns. | Guessing representation from names, changing F# semantics, broad source inlining, or treating generic collections as static tables. |
| HighLang cleanup | Small semantic-preserving cleanup of lowering scaffolding and pure arithmetic identities. | Serious scalar replacement, CSE, allocation sinking, representation recovery, or broad helper inlining. |
| SSA / CPS read-off | Phi minimality and dead-phi pruning before phis become continuation parameters. | Treating SSA phi cycles as meaningful continuation ABI. |
| CPS optimizer | Pre-linearity administrative continuation cleanup, safe continuation forwarding/inlining, narrow parameter pruning, branch cleanup. | Optimizations that need linear order, allocation/use segments, backend register/copy facts, a real block/join graph, or local-function structure already erased by CoreToCFG extraction. |
| Linear CPS | Main local optimizer: one-shot join normalization, predicate branch formation, private aggregate scalar replacement, constructor/projection forwarding, fresh DU match folding, private field/store-load forwarding, effect-segment value numbering, allocation sinking/removal. | Optimizing through semantically overloaded nodes. If a node says JS, treat it as JS. Do not rely on fragile expression-shape sinking when an explicit block/predicate form is needed. |
| LowIR | Backend cleanup after lowering: alias/literal atom forwarding, dead low-level lets, label parameter pruning/safe constant-label-param specialization, local primitive CSE, compare-result branch substitution, closed-world small direct-call cleanup when explicitly authorized. | Source representation decisions or speculative private aggregate optimization that needs CPS ownership/effect facts. |
| Register allocation/codegen | Copy coalescing, local vreg home release/reuse, stack-slot reuse, target instruction selection, compact branch/immediate encodings, scalar raw-bool branch tests, compact stack-map metadata materialization, narrow block-shape cleanup, inline lowering of known primitives, private direct-call argument transport, exact frame/root-map placement, frame slots only when the body needs them. | IR-level semantic rewrites, representation recovery, broad collection rewrites, or F#-only assumptions in generic LowIR/codegen passes. |
| Whole program | Document-world-only private data layout, private aggregate specialization, boundary thinning, call graph specialization, helper removal. | Changing shared DOM/JS contracts, rewriting registered builtins, assuming tiered-up JS CPS is whole-program, or using an env var as the closed-world proof. |

## Stage Rules

- Keep serious local data optimization in linear CPS unless an earlier stage has unique typed source evidence.
- Keep pass-specific lowering cleanups narrow and gated until measured on both CSS and HTML.
- F# local scalar replacement may run before generic HighLang only when the
  source shape is exact and private. For example, a fresh OpenType reader tuple
  can be replaced by scalar `data/base/pos` locals only if all uses are private
  field reads or position updates and the value is not captured or escaped.
- Do not rely on late `CpsLetRec` contification for current F# parser local
  helpers. Preserve local function/join structure before CoreToCFG extraction
  or convert it into an explicit block/join graph.
- Keep static literal data lowering source-proven and semantic: backend helpers may use compact tables, but user-visible results must be normal F# values.
- Keep F# numeric/string/char fast paths typed. Generic JS operations remain JS semantics.
- Keep `.fsproj` input expansion as source-order plumbing, not a semantic
  lowering pass. It may follow explicit project references and compile items,
  but it is not full MSBuild evaluation and should not be used as proof that all
  referenced code is reachable or private.
- Do not use source-library or project-name substitutions to make F# text stack
  benchmarks pass. OpenType, Unicode, Shaper, Text.Engine, and layout source
  names must not mean different compiler semantics than ordinary F# source. If a
  source-specific probe is temporarily needed, name it
  `BENCHMARK_EXPERIMENT_*`, make it default-off, document the exact question and
  removal condition, and exclude it from yardstick rows until it has either been
  removed or converted into a generic typed/source-proof rule.
- Parser-local lowercase char predicate rewrites such as `isDigit`,
  `isIdentStart`, `isIdentChar`, and `isAttrNameChar` are not F# language
  semantics and must not lower by final name or parser source shape. Qualified
  `System.Char`/`Char` predicates must use the typed member/operator gate
  instead.
- Runtime Unicode/UCD helpers such as `fsharp_ucd_*` are allowed only behind an
  explicit ABI boundary. F# source names such as `Unicode.Ucd.*` must not be
  silently rewritten to those helpers.
- Keep `CharValue` distinct from `IntValue` in F# lowering. String indexing
  yields a typed char; only typed chars may use `str_fromCharCode` for
  char-to-string conversion. Do not treat arbitrary ints, Smis, or JS values as
  chars.
- Preserve typed lexer helper shapes when lowering F# parser code. Helpers such
  as `atEnd`, `peek`, and `advance` over `{ Input: string; Pos: int }` records
  must keep string length and indexed-char results typed; otherwise local chars
  fall back to raw ints and `StringBuilder.Append(char)` silently becomes
  non-F# stringification.
- Parser and layout phase probes must include ordered checksums when order
  matters. A checksum that adds independent per-item scores can miss reordered
  text segments or delayed block newlines even when lengths and contents match.
- Keep F# scalar string conversion out of JS array helper conveniences. A
  one-element `JsNewArray` plus `method_arr_join` may produce a string-looking
  result, but it encodes JS array semantics and loses the F# scalar conversion
  contract needed by parser/color code. F# array/list `ToString()` must also
  not lower to JS `method_arr_join`; leave it as an ordinary member call until
  real .NET array/list `ToString` semantics exist. `String.concat` and
  `System.String.Join` over proven F# string collections must use the typed F#
  traversal path, not JS `Array.join`.
- Lower F# record updates through source-proven record-field copies and updates.
  If the record type or field set is not known, leave the case unsupported
  rather than guessing a JS object shape.
- Tupled arguments for known .NET methods such as `Convert.ToByte(value, radix)`
  must be expanded before method-specific lowering. This is a typed F# method
  rule, not a generic tuple rewrite or JS coercion rule.
- Source member-call syntax must win over same-named union cases, enum cases,
  static values, or local function fallbacks. In F# syntax, calls such as
  `receiver.StartsWith(arg)` may arrive as a callable `LongIdent`; if the base
  identifier is a local value, classify it as an instance/member call before
  considering bare final-name resolution. Otherwise ordinary F# member calls can
  silently become unrelated union literals when a wider source set makes a case
  with the same name reachable. This recovery is a callable-path rule: do not
  scan arbitrary application subtrees looking for identifiers when the callable
  is not syntactically `DotGet` or qualified `LongIdent`.
- Source constants and semantic constants are distinct namespaces in lowering
  and shape inference. A source top-level constant whose qualified path happens
  to look like `System.*`, `Microsoft.*`, `Array.*`, or another protected
  semantic path must remain a source value when it is visible in the current
  source scope; framework enum/static semantics require explicit semantic
  metadata resolution after source lookup has failed. Exact source-owned storage
  maps (`LocalValues`, `TopValues`, and `SourceConstants`) win before semantic
  fallback. The broader `Values` shape map is shape evidence only; source
  ownership in that map is carried separately by `SourceValueNames`, so reflected
  member shapes can support type/return inference without shadowing semantic
  metadata as if they were source bindings. Any lowering rule that needs proof
  of a source-owned receiver or callable, including record field lookup and
  record-path fallback lowering, local-function fallback classification, or
  property set classification, must consult exact source storage or
  `SourceValueNames` rather than raw `Values`. Refinement of unknown local
  `HL.Var` shapes before typed member/property lowering, instance-method
  lowering, or expected argument-shape inference follows the same rule:
  shape-only `Values` metadata is not receiver ownership proof. Bare fallback
  path and alias fallback lowering may still emit an unresolved `HL.Var`, but
  they must not attach a concrete shape from raw `Values` unless the name is
  source-owned. Shape inference for bare nonlocal identifiers and qualified
  `LongIdent` fallbacks follows the same rule: an unresolved identifier or
  dotted expression must not infer from raw `Values` unless the relevant name is
  source-owned. Application result-shape inference may use local
  `functionReturnShapes`, but any fallback into `Values` must also require
  source ownership. Source-local identifiers and source callables shadow visible
  source union cases during shape inference and application lowering; union case
  inference/construction must not run before lexical local/source-callable
  lookup for the same identifier.
- Qualified external enum values are not suppressed by unrelated source union
  cases that happen to share the same final case name. Source enum metadata and
  exact source value storage still win first, and an exact qualified source union
  case path still wins over external enum metadata; do not use global simple
  union-case names as negative evidence for `System.*` enum values.
- F# library/helper lowering consumes resolved callee semantic facts. Candidate
  source names, canonical aliases, syntactic paths, opened-module paths, and
  source-owned shadowing are resolved before application lowering; lowering arms
  must not rebuild or mutate semantic facts from fresh name lists. Shape-only
  `Values` metadata is not a source binding for this purpose either: tests or
  probes that model source-owned shadowing must populate exact source ownership
  carriers such as `SourceValueNames`, `LocalValues`, or `TopValues`. Source
  union constructor inference and lowering carry the matched request name
  alongside the simple case name; they must not rediscover the target union from
  the final identifier after callee resolution.
- Application lowering must use the resolved callee's `Resolution` to decide
  whether a call is a source binding or a semantic library/helper call. Do not
  recompute source-callable shadowing inside application dispatch from
  `funcName`/`lastName` candidate lists; that answer belongs to callee
  resolution, before intrinsic facts are consumed.
- Application shape inference, local/top-level call-shape observation,
  expected-shape application lowering, union-constructor probing, and normal
  application lowering must all use the same resolved application callee path.
  Do not let one stage see extra AST/callable aliases while another stage sees
  only `expressionName` and a final identifier.
- Applied-function shape inference for higher-order collection/pipeline
  operators uses resolved source-callable candidates only. It may use
  source-owned function return metadata for a named argument, but must not
  consume `functionReturnShapes`, `Values`, or aliases for a semantic callable
  just because the framework/helper path shares an exact or final name.
- Once a call has a `ResolvedFSharpCallee`, intrinsic/helper dispatch should go
  through the shared resolved-callee predicates and classifiers. Do not rebuild
  local semantic-fact probes inside application lowering; source-binding
  suppression belongs to the resolved-callee helper layer.
- Function parameter-shape metadata is source-callable metadata. Exact-call
  argument adaptation and under-application closure generation must first
  resolve the application callee and require `SourceBindingCallee`; a final
  syntactic name or same-suffix alias is not enough to activate
  `FunctionParamShapes`.
- Application return-shape and fallback call-shape lookup use the same resolved
  source-callable candidate set. Do not build separate
  `expressionName`/last-name/source-alias lists after callee resolution for
  `functionReturnShapes`, `Values`, or `FunctionValue` return shapes, and do
  not keep a final fallback that probes only `lastName` after all resolved
  semantic/source checks have failed.
- Fallback-call dispatch may ask whether a resolved source callable has
  `FunctionValue` metadata, but it must ask through resolved source-callable
  candidates. It must not probe `funcName` or `lastName` directly after callee
  resolution; exact framework/helper names and final-name collisions remain
  semantic unless the resolved callee is a source binding.
- Local and top-level function parameter/return-shape inference follow the same
  boundary. Direct recursive-call observations and higher-order observations
  through collection combinators may record argument shapes only for resolved
  source-callable targets; a semantic library/helper call with the same final
  name as a source function must not feed shape inference.
- Local numeric parameter inference follows the same call-resolution rule when
  it looks for arithmetic, comparison, float-conversion, or integer-conversion
  constraints. Resolve the application callee once and consume typed semantic
  facts from that result; source-owned bindings such as a local `max` must not
  become numeric operators because their spelling matches a core helper.
- Collection callable-argument detection follows the same resolved-callee
  boundary. Lambda syntax is callable by construction; named arguments must
  resolve to source-callable function metadata before collection dispatch treats
  them as higher-order source functions. Semantic framework/helper callables do
  not become source callables because their final identifier matches local
  metadata.
- Static F# value references follow the same rule. Resolve source ownership,
  canonical name, semantic name, and typed semantic facts into a single value
  reference record before consuming constants, framework enum cases, or static
  framework values. Consumers should take that resolved value-reference record
  as their input; string-based helper entry points are compatibility wrappers
  only. A source-owned value reference must make same-spelling semantic facts
  inert.
- Source alias maps must represent F# lexical visibility. Same-module, opened
  module, and explicit/relative qualified aliases are valid; a globally unique
  suffix such as bare `Some` must not make a nested
  `Outer.Shadow.Some` source binding visible outside `Shadow`.
- F# type-application lowering and shape inference follow the same rule. Generic
  values such as `Array.empty<int>`, `List.empty<int>`, and `defaultof<int>`
  may lower through semantic collection/default rules only when their resolved
  callee is not a source binding; `TypeApp` must not run a separate
  source-shadow scan from the final name.
- Relative qualified F# type annotations such as `Nested.Type` are resolved
  against the current/opened source modules before falling back to an
  unqualified simple type alias. Duplicate simple type names must not collapse
  annotated return shapes to the last collected type.
- F# aggregate constructor builtins (`fsharp_record_new:*`,
  `fsharp_union_new:*`) are explicit F# semantic operations. If a frontend path
  has already emitted one and the local `LoweredExpr` shape is still unknown,
  recover the result aggregate shape from that semantic builtin metadata rather
  than from source syntax.
- F# collection and string-builder helpers must keep F# semantic names through
  HighLang even when the current runtime implementation aliases them to JS array
  helpers. `fsharp_resize_array_push`, `fsharp_resize_array_set`,
  `fsharp_resize_array_splice`, `fsharp_resize_array_index_of`, and
  `fsharp_resize_array_index_of_from` are F# intrinsics. Shared array-backed
  collection operations such as `Stack.Pop` must use F# semantic wrappers such
  as `fsharp_array_backed_pop`; F# lowering must not emit `method_arr_push`,
  `method_arr_pop`, `arr_set`, `method_arr_splice`, `method_arr_indexOf`,
  `arr_len_smi`, or `runtime_length` directly for typed F#
  resize-array/stack/string-split/string-builder operations.
- HighLang condition semantics must remain explicit at construction time.
  Generated/shared HighLang code must choose `rawBoolWhileLoop`,
  `fsharpBoolWhileLoop`, `jsBoolValueWhileLoop`, or `jsTruthyWhileLoop`; the old
  implicit `whileLoop`/`While` aliases are gone because they hid whether a loop
  condition was a raw scalar bool, an F# bool, a tagged JS bool, or a JS
  truthiness value.
- Legacy string-classified HighLang builtins are boundary regression fixtures,
  not a migration path inside the IR module. Production HighLang construction
  must use semantic helper constructors (`fsharpBuiltin`,
  `javaScriptFrontendBuiltin`, `runtimeBuiltin`, etc.) or typed semantic nodes;
  any conversion from `HL.Builtin` to `HL.SemanticBuiltin` belongs in tests or
  one-shot external migration tooling, not `compiler/IR/HighLang.fs`.
- Qualified F# library operators must win over generic function-value fallback.
  `List.collect f xs`, including piped or partially-applied forms where `f` is
  already a lowered local recursive function value, must lower through list
  collection semantics and must not survive as `fsharp_call(List.collect)`.
  Bare local functions with collection-like names still shadow the library
  operator; the rule is for qualified `List`/`Array`/`Seq`/`Map`/`Option`
  operator syntax.
- Set operators need the same resolved-identity treatment. `Set.union` may
  lower through the private set/list representation only when the callable is
  qualified or canonicalized to F# Set semantics. A local function named
  `union`, even if it takes list-shaped values, remains an ordinary F# call.
- Collection conversion names need resolved identity too. `Map.ofList` and
  `Set.ofList` may lower through private map/set representations only from
  qualified or canonical F# library calls; a local `ofList` function must not
  acquire map or set semantics from its final identifier.
- Array/list/seq conversion names follow the same rule. `List.toArray`,
  `Array.ofList`, `Seq.toArray`, `Array.toList`, `List.ofArray`, `List.ofSeq`,
  `Seq.toList`, `Array.toSeq`, `Seq.ofArray`, and `Seq.ofList` may use private
  F# collection representations only when the callable is qualified or
  canonicalized to those F# library identities. Local functions named
  `toArray`, `toList`, `ofArray`, `ofSeq`, or `toSeq` must stay ordinary F#
  calls even when their argument shapes look collection-like. Piped or
  partially-applied conversion forms must use the same resolved callable
  identity, not the bare final identifier.
- Non-nullary F# DU constructors must lower as constructors before generic
  fallback calls once member/record-call forms are ruled out. A single
  tuple-valued argument whose element count matches the case field count is the
  normal tupled-constructor form and must be split through typed tuple
  projections, not captured as a free value named after the union case.
- Source DU constructor lowering must consume resolved callee evidence. The
  resolver may prove that a callable denotes a visible source union case using
  source/canonical/raw syntactic/opened-module evidence, but application
  lowering must not rediscover constructors from `lastName` plus arity. Keep the
  matched request name alongside the simple case name so qualified constructors
  keep their qualifier through overload/arity selection.
- Entry type-shape collection must be driven by lexical/module scope evidence,
  not by scanning arbitrary binding bodies for every identifier. Kept binding
  modules, opened modules, and qualified type annotations are valid type-shape
  reachability inputs; expression-body identifiers belong to value dependency
  analysis and must not reintroduce broad type-shape contamination or compile
  cost.
- Keep pure/no-GC builtin metadata complete at every optimizer stage that uses
  it. Checked and unchecked F# string length/char helpers have the same
  no-effect fact; missing the unchecked variants silently blocks later cleanup.
- Keep unchecked F# array reads source-proven and local. Raw unchecked aggregate
  loads are only valid when the lowering stage has already proved the value is
  a non-null F# array and the index is in range. Do not add named-library
  shortcuts or a global unchecked F# array-read switch; byte-array lane reads
  must come from generic typed-array lowering and range facts. LowIR may combine
  adjacent unchecked typed byte-array reads into `u16`/`u32` big-endian lane
  reads only after that proof, for the same array with consecutive indices, and
  only when the intermediate byte, mask, shift, or/index temporaries are dead.
  A full `0xffffffff` unsigned-clean mask is valid in the `u32` lane pattern
  only because the operand is already an unchecked byte read.
- Do not assume arbitrary W32 values are sign-canonical in W64 registers. LowIR
  may erase `x << 32 >> 32` only when the source is an in-range literal or range
  facts prove a non-negative signed-32 value, and only when the intermediate
  shifted temp is dead.
- Fresh F# array element and length facts are valid only while ownership is
  local and non-escaping. Linear CPS may eliminate a fresh F# array constructor
  when all uses are proven projections or length reads, and LowIR may forward
  from `LetFSharpPackedAggregate` facts. LowIR may also rewrite fresh raw array
  reads to a known-length checked builtin, or to an unchecked raw load only when
  width-aware range facts prove the index is in bounds. Do not apply those
  facts to shared arrays, JS arrays, or data crossing pinned ABI boundaries.
- Fresh F# `byte[]` forwarding must preserve byte-constructor truncation.
  Literal byte-array elements may forward as `value && 0xff`; nonliteral
  elements may forward only when range facts prove the stored value is already
  in `0..255`. Otherwise keep the byte read materialized so codegen performs
  the same unsigned-byte load as the physical representation.
- LowIR may fold representation-local SMI untag/sign-clean/retag chains back to
  the original tagged value only when the producer is a known SMI-returning
  builtin and all raw/sign-clean temporaries are dead. This is a backend
  representation cleanup, not a source semantic rule and not a license to treat
  arbitrary integers or JS values as Smis.
- Keep loop-invariant pure scalar hoisting in linear CPS or explicit block/join
  form. The current string-length hoist is tested but opt-in because parser A/B
  was code-size neutral-to-negative; do not default-enable expression-shaped
  code motion without a code-size or throughput win.
- Keep source-shaped string-method rewrites gated until they pass full parser
  checksums. The failed `ToLower() = literal` experiment showed that isolated
  primitive tests can pass while repeated parser output changes. Even when a
  HighLang lower-literal rewrite is checksum-correct, keep it opt-in unless it
  also improves default code shape or has a clear throughput win.
- Keep exact GC root publication in codegen/LowIR liveness. Do not blanket-zero or blanket-publish every root slot as a substitute for correct stack maps.
- Keep stack-map/root-frame metadata encoding a codegen detail. Shorter
  immediates are fine when they preserve signed offsets and sentinel values;
  they must not change which GC roots are published.
- For x64 direct `qword [stack], imm32` stores, remember the immediate is
  sign-extended to 64 bits. Use it for signed 32-bit metadata values and the
  `-1` bitmap-frame sentinel; keep unsigned bitmap words above `Int32.MaxValue`
  on the register-materialization path.
- Bitmap root frames publish root counts through the frame header/bitmap
  metadata, not the legacy `GcRootSpillCount` context field. Keep the legacy
  context count only for baseline/legacy frame compatibility and cleanup.
- Allocation slow paths may share invariant GC trampoline call code in codegen,
  but each safepoint still owns its exact root-home stores and bitmap-frame
  metadata. If a shared helper is reached by `call`, account for the helper
  return address and any helper-owned callee-saved pushes when passing the
  bitmap-frame stack pointer to the collector.
- Allocation slow paths may save only caller-saved registers that contain
  values live across that allocation, using linear/LowIR liveness. This is
  separate from exact root publication: live heap roots still go through root
  homes and bitmap frames and do not also need caller-save pushes, while live
  scalar temps in caller-saved registers still need ordinary save/restore.
  Callee-saved scratch registers such as `RBX` must still be preserved, but a
  shared helper can preserve them internally so each slow path does not need
  its own push/pop. Do not preserve `RAX` solely out of habit, since it is not
  an allocatable vreg home in this backend.
- Codegen may build exact GC bitmap frames with reverse-order pushes instead of
  a `sub rsp` plus many `[rsp+offset]` stores. This is valid only because the
  final frame layout is unchanged: previous frame at offset 0, bitmap sentinel
  at 8, `RBP` at 16, base offset at 24, slot count at 32, bitmap word count at
  40, and bitmap words at 48+. This is frame instruction selection, not a root
  liveness change and not a F#/JS value-semantics rule.
- Codegen may load the previous GC frame pointer directly from `[rsp]` during
  exact bitmap-frame pop and may use `push 0` for one-word call-alignment pads
  when the existing stack cleanup already accounts for that word. This is stack
  layout-preserving instruction selection only.
- Keep literal executable targets separate from literal value arguments.
  Indirect call targets may use patchable address slots; builtin/JS/F# call
  arguments and `this` values should load as ordinary atoms unless the ABI
  explicitly says the argument is a code address.
- Keep primitive result root classification explicit for scalar builtins. A
  new builtin that returns raw ints, Smis, lengths, tags, or booleans should not
  inherit the default "maybe root" classification.
- Keep raw scalar-bool branch lowering separate from JS truthiness. F# helper
  predicates that return raw `0/1` should use `IfRawBool`/`TIfRawBool`/
  `CpsIfRawBool`/`LIfRawBool`/`CaseRawBool` and branch with a zero test,
  including the fresh-primitive-result `RAX` path, not `or value, 4; cmp value,
  4`.
- Codegen may direct-branch typed F# string literal predicates such as
  `fsharp_string_starts_with_lit` and `fsharp_string_ends_with_lit` by using
  their own null/tag/length/char checks and jumping from the compare result.
  This is a helper-specific raw predicate ABI rule, not generic JS truthiness
  and not a rule for arbitrary F# strings or values.
- HighLang constant branch folding may fold `LBool` typed literals, but integer
  literals are branch-kind specific: `IfJsBool` folds only tagged JS
  `false`/`true`, while `IfRawBool` folds only raw `0`/`1`. `IfJsTruthy` must
  not infer truthiness from arbitrary `LInt` values without an explicit
  source-level proof. Tagged JS `false` is `4`, so `n <> 0` is not a valid
  source-independent condition rule.
- CPS cleanup constant branch folding follows the same branch-kind rule:
  `CpsIfJsBool(CpsConst 4/5, ...)` may fold as tagged JS booleans, and
  `CpsIfRawBool(CpsConst 0/1, ...)` may fold as raw predicate results. A
  `CpsIfJsBool(CpsConst 0/1, ...)` must remain a JS-bool branch, not silently
  become a raw branch.
- LowIR branch folding follows the same rule: `CaseJsBool(Lit 4/5, ...)` folds
  tagged JS booleans and `CaseRawBool(Lit 0/1, ...)` folds raw predicate
  results. Label-param splitting may route literals only through the branch
  kind that produced them; a non-matching literal must keep the original branch
  node, not go through `lit <> 0`.
- After a helper has proven `RAX` is zeroed before `setcc al`, do not add a
  redundant `movzx rax, al`; `xor rax, rax; setcc al` already materializes a
  canonical raw `0/1`. This is the helper ABI rule for those specific raw-bool
  producers, not a generic F# or JS truthiness rule.
- `heap_ref_from_abs_ptr` produces a compressed heap ref and remains rootable
  when live across safepoints. Codegen may separately remember when that ref was
  derived from the current `LetAllocPtr` and use that fresh-ref fact only to
  remove redundant `HeapStore` destination tag guards. Do not use the fresh-store
  fact to weaken root publication or to remove guarded loads from arbitrary
  heap refs.
- Keep direct internal call result rootness conservative unless a whole-program
  or same-program LowIR pass proves every return is scalar. Unknown, indirect,
  JS, and native calls remain possible heap roots by default.
- `DirectCallAbi` is a private same-program ABI marker, not a public function
  ABI. Lowering may mark only direct-call-only functions that are not
  address-taken, not closure-created, do not use `this`/env/`arguments`, and
  have matching direct-call arity. Codegen may pass those arguments in internal
  registers by default, but `JS_CODEGEN_DIRECT_CALL_REG_ARGS=0` must keep the
  stack-argument fallback available. Exported callbacks, indirect calls, JS
  calls, closure calls, and pinned runtime builtins must not use this shortcut.
- Keep call live-set pruning separate from root publication. Saving fewer
  caller-save registers around generated calls is a code-shape optimization;
  exact stack maps still have to publish every live heap value across may-GC
  edges. The current default saves only caller-save registers live after the
  call; `JS_CODEGEN_LIVE_CALLER_SAVES=0` restores the older broad-save shape.
- Exact bitmap call root frames are default-on correctness machinery for may-GC
  calls; `JS_CODEGEN_CALL_ROOT_FRAMES=0` is diagnostic only. Generated direct
  calls use transitive may-safepoint facts, known generated callees rely on
  callee parameter root masks, and unknown/indirect/JS calls publish
  conservative argument and target roots.
- Local RA register reuse is default-on after the inline `MemCopy` operand
  staging fix. Keep `JS_CODEGEN_LOCAL_RA_REG_REUSE=0` as the diagnostic opt-out
  for suspected lifetime/reload bugs. Local RA release, stack-slot reuse, and
  copy coalescing remain separately gated.
- Inline primitives that use fixed machine registers are mini calling
  conventions. Lowerings such as `rep movsb` (`RDI`/`RSI`/`RCX`), `div`/`idiv`
  (`RAX`/`RDX`), or direct call argument shuffles must stage operands away from
  allocatable homes before clobbering those registers, or publish the clobbers
  to RA/codegen.
- Structured block placement must distinguish immediate control successors from
  `CallLabel`/`LeaLabel` references while keeping those referenced helper blocks
  reachable. An out-of-line reference-root experiment was correct but not a
  keeper as measured, so do not retune placement without parser A/B.
- Allocation GC-check branch layout is a codegen choice, not a root-publication
  rule. A tested slow-path-taken/fast-path-fallthrough flip passed correctness
  but grew parser code and slowed HTML/tokenize samples, so leave it off unless
  a broader branch-layout change proves a real win.
- Keep whole-program passes disabled until a `ProgramOptimizationContract` explicitly marks private data and pinned contracts.
- Continuation liveness must include every reference form: direct jumps, catch
  edges, await/resume edges, function-address creation, closure calls, and any
  future lifted-continuation conversion. Do not delete a continuation from
  direct `AppCont` counts alone.
- Do not route list head/tail, array indexing, or generic collection access through packed aggregate field shortcuts without a dedicated F# representation pass.
- Do not treat `ArrayValue`, `ArrayBackedListValue`, or `ListValue` as proof
  of element type. The current scalar `ValueShape` does not carry element shape,
  so collection indexing needs typed F# evidence before returning anything
  more specific than a compatibility fallback.
- Do not inline parser/token/char helpers broadly when it clones control and
  field traffic into many call sites. Parser-token helper lowering by source
  names such as `cssAdvanceToken`/`htmlAdvanceToken` has been removed; repeated
  token-helper traffic should be addressed by representation/liveness/codegen
  work, not source-helper cloning.
- Do not enable broad F# local-function shape inference from syntax alone.
- Do not disable typed top-level/local function shape evidence as a compile-speed
  shortcut. F# integer parameters and collection elements otherwise fall back to
  JS tagged-number untagging and corrupt raw F# integer semantics.
- Do not treat builtin metadata as ownership metadata; pure/no-GC/read-only facts are not permission to privatize an ABI.
- LowIR/codegen may fold exact private-F# SMI field update chains behind the
  unchecked private-field builtins. Do not apply that shortcut to JS objects,
  DOM/shared records, checked/generic field access, collection indexing, or
  chains whose untagged/retagged intermediates remain live.
- LowIR may forward immutable private field reads from a known fresh
  `LetFSharpPackedAggregate` only inside the current effect segment. Clear this
  fact across calls, stores, control joins, and any mutable/generic access. This
  is a F# aggregate fact, not a JS array/object fact, and it does not authorize
  mutable field forwarding.
- LowIR may value-number pure immutable/private F# field reads and F#/JS string
  length reads only within the current effect segment after atom-alias
  canonicalization. Clear the table across calls, stores, allocation pointer
  updates, JS property/array effects, and unproven joins. This is local CSE, not
  a source-pattern rewrite and not permission to CSE arbitrary JS property
  access.
- LowIR literal atom forwarding may rewrite only non-protected `LetAtom(v, Lit)`
  bindings. Label parameters, loop variables, and catch-protected labels remain
  protected unless a local `MultiLabel` pass proves every incoming assignment is
  the same literal.
- LowIR may substitute dominated uses of a fresh `ICmp`/`ICmpU` result in its
  branch arms: the true arm may see the compare result as `1`, and the false
  arm may see it as `0`. This is a control-shape cleanup for scalar compare
  results only; it must not generalize to arbitrary truthy JS/F# values.
- Codegen must keep branch contracts explicit: `CaseJsBool` compares exact
  normalized JS boolean tags (`false = 4`, `true = 5`), while `CaseRawBool`
  zero-tests raw scalar booleans. Direct compare/predicate branch selection is
  allowed only on the raw-bool path; it must not be recovered from side metadata
  on a JS-bool node.
- Do not promote source-language truthiness into generic IR facts. F# boolean
  branching, JS truthiness, raw 0/1 builtin results, and pointer/tagged-value
  tests are distinct contracts unless a typed lowering or local LowIR proof
  connects one specific value to one specific representation.
- Codegen may omit the saved exception-chain stack slot only for bodies with no
  `PushCatch`, `PopCatch`, or `PushCatchFrame`. `ThrowWithUnwind` alone does
  not require a local saved chain slot.
- Codegen should select immediate x64 shift encodings for literal LowIR shift
  counts. Variable shifts still use the `CL` path.
- Codegen should select immediate x64 ALU encodings for literal W64 add, sub,
  and, and or operands when the literal fits the signed 32-bit immediate field.
  Keep W32 cases on the existing path until zero-extension/wrap behavior is
  audited.
- Codegen may opt into direct W32 raw-bool compare branches with
  `JS_CODEGEN_DIRECT_COMPARE_BRANCH_W32=1`, using 32-bit register compares and
  signed or unsigned condition codes. Keep it opt-in unless component
  benchmarks show a real win; the OpenType binary-reader A/B was neutral to
  slightly negative.
- Codegen may raw-lower `fsharp_private_union_tag` for private F# DU tag reads.
  This is a compact helper lowering only; it is not a generic F# representation
  rewrite and must not apply to DOM/shared JS objects.
- Codegen should use direct 32-bit memory-immediate stores for F# packed
  aggregate header/root-mask words when emitting `LetFSharpPackedAggregate`.
  This is target instruction selection for the dedicated F# aggregate allocator,
  not a change to F# aggregate layout or JS array layout.

## Open Work

- Extend linear-CPS private aggregate scalar replacement through safe branch/continuation segments.
- Add explicit linear-CPS/LowIR predicate branches for compare/test expressions
  so compare results do not need to become boolean temporaries when they feed
  only control flow. The raw-bool branch path is now explicit, LowIR handles
  dominated compare-result branch uses by substitution, and codegen can
  zero-test proven raw-bool label parameters, but label parameter propagation
  and general predicate block form are still open.
- Normalize one-shot continuations into explicit join/block form before LowIR,
  then run eta/beta, parameter pruning, and dead-join removal there. LowIR
  jump-label cleanup may promote unprotected jump-only `MultiLabel` entry
  blocks, but that is only a late code-shape cleanup; it is not a substitute
  for argument-carrying join edges.
- Move local-function contification before CoreToCFG extraction, or restore a
  correct Core/CFG inline-dispatch/block-join representation. The existing
  `JS_CPS_CONTIFY=1` gate is a tested harness, but current parser A/B shows it
  is a no-op at the late CPS stage.
- Keep `JS_LINEAR_CONT_PRUNE_PARAMS=1` as research-only until that block/join
  form exists; the current pass removes linear parameters but did not reduce
  emitted parser code.
- The private SMI field-update fold is default-on but small; the next larger
  target is private parser-state scalar replacement/field forwarding with
  ownership and effect facts.
- Add producer/consumer fusion for private collection conversions, such as builder-to-array copies that are immediately consumed and unobserved.
- Add dedicated F# heap/runtime layouts for fixed arrays, `ResizeArray`/dynamic
  vectors, cons lists, records, DUs, tuples, and options behind F# constructor
  and projection builtins.
- Extend collection value shapes with element shapes, then remove the current
  compatibility assumption that general non-string indexed access produces an
  `IntValue`.
- Generalize source-proven static aggregate/data lowering only where the observable result remains a normal F# value.
- Replace broad local-function shape inference with scoped typed proof.
- Thread pinned-contract metadata through future whole-program representation/data-layout passes.
- Design exact root publication for generated internal calls that may transitively allocate.
- Reduce exact call root-frame overhead now that the default path is correct:
  consider static call-site maps, shorter metadata materialization, and keeping
  safepoint root publication separate from caller-save register preservation.
- Keep live caller-save pruning covered by direct-call tests and parser
  checksum rows. It is default-on as a code-shape cleanup, but it is not a
  substitute for exact stack-map/root publication work.
- Audit precompiled low-level/no-GC builtin call stack behavior before adding
  hot runtime-call fast paths; a trial string helper stack-overflowed under
  repeated full CSS parse.
- Inspect and reduce hot `LLetDup`/copy chains in parser loops. Ordinary
  duplication should become liveness/RA metadata where possible; explicit IR
  nodes should remain only for real materialized value splits. This is research
  work and should not be mixed into value-semantics cleanup without a linear
  ownership/liveness contract.
- Split LowIR `Goto` from argument delivery less awkwardly. Current
  `MultiLabel` parameters are assigned by preceding `LetAtom`s because `Goto`
  carries no arguments; that keeps join facts recoverable only by shape scans.
- Inspect repeated F# aggregate field reads and string length/char builtins in
  hot parser loops, then move proven local forwarding/CSE into linear CPS or
  LowIR rather than adding parser-specific source rewrites.
- Keep `JS_LINEAR_LOOP_INVARIANT_HOIST=1` as a research gate until block-form
  LICM can prove better sharing and live-range placement than the current
  one-pattern transform.
- Keep JS array ABI fast paths compact in codegen; the default rel8
  `arr_get_index`/`arr_len_smi` paths and the raw-guarded `method_arr_push`
  no-grow path should stay codegen details, not representation arguments for F#
  arrays or lists.

## Benchmark Discipline

- Track parser rows against .NET after each representation or optimization batch.
- Keep gates for speculative optimizer passes until checksums and parser speeds hold.
- Treat large gaps and huge code as an IR/codegen inspection problem first: inspect linear CPS, LowIR, labels, and disassembly before adding broad optimizations.
