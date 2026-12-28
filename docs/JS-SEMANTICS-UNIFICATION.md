# JS semantics unification: baseline tier and HL/CPS tier

Status: phase 2 in progress on branch js-semantics-unify. Phase 1 (the audit) measured master d13b0ecd
and js-engine-gaps-3 ab4adf5b; gaps-3 is now on master (c3669b31), and the branch starts from master
524bc666. Rows marked "gaps-3" describe what that merge brought. Done in phase 2: the seven semantics both
tiers had wrong ("Differences both tiers share", below), step 1, step 2, and the baseline rest-array
method call, the Arguments object, TDZ in closures and `switch` (baseline; HL xfail, below). Next: the
cost of mapped arguments, step 3, the tier-differential gate.

## The problem

JS reaches machine code on two paths that start from the same JsIR (`js/Compile/JsIR.fs`):

- **baseline**: `js/Compile/BaselineV4.fs`, a threaded-code emitter whose "words" are hand-assembled x64.
  Page JS runs here.
- **HL/CPS**: `js/Compile/JsIRToHL.fs` lowers JsIR to HighLang; the shared pipeline (HLToCore, CPS,
  `compiler/IR/LowerToLowIR.fs`) and the shared code generator (`compiler/CodeGen/LowCodeGen.fs`) finish
  it. JS uses it for `SUSPEND_TIER=hl --suspend-conformance-test` and for the opt-in page tier-up
  (`JS_HOT_CALL` / `JS_HOT_BACKEDGE`: `js/Compile/Compile.fs pageTiering` ->
  `JsIRToHL.tryCompileTierFunction` / `tryCompileTierLoop`).
  `JS_HOT_TIER=1` enables both eligible hot calls (8,000 prior calls) and live loops (32,000 taken
  backedges). Set an individual threshold to `0` to disable that path. `JS_HOT_TIER=0` disables
  both regardless of thresholds. Without any of these settings page JS stays on baseline.
  Use `scripts/bench_tier_startup.py` for recorded page loads and `scripts/bench_tier_sustained.py`
  for repeated JS work. Run `--trace` separately to distinguish publication from native entry.

Every observable semantic a tier implements by itself, instead of calling an operation both tiers call, is
a place where the tiers can disagree, and they do. On master d13b0ecd the HL tier has 408 expected failures
(1013 cases): 319 are the owner decision that suspension is baseline-only, 34 are gaps both tiers share,
and **55 are HL-only drift**. js-engine-gaps-3 brings the drift to **18** (it fixes delete, names, object
literals, receivers), and what is left falls into three families: operators and coercion (7), function
objects and metadata (9), bindings (2).

The tier-up path makes this more than a test problem: a hot function that moves from baseline code to HL
code in the middle of a page must keep its meaning.

## Target rule

> Every observable JS semantic is either
> 1. a **shared runtime operation** (a builtin registered in `js/Runtime`, a QuoteLang runtime function,
>    or an engine intrinsic in a runtime-context slot or the realm-intrinsics array) that both tiers call
>    for the general case, or
> 2. a **JsIR-level desugaring** done once, in the parser (`js/Lang/Parser.fs`) or in
>    `js/Compile/JsAstToJsIR.fs`, before the tiers split.
>
> A tier may only put a **fast path** in front of the shared operation: a guard that recognises a case
> whose answer is unobservable (two Smis, an own data property under an inline cache, an array whose
> iteration is pristine) and otherwise calls the shared operation with the original operands. A fast path
> never decides a case the shared operation would decide differently.

The model already exists: `for...of`. `forofOpen` / `forofNext` / `forofClose`
(`compiler/QuoteLang/ForOfRuntime.fs`) decide everything; the runtime answers "an array whose iteration
is unobservable" by returning the array itself, and baseline then indexes it in place (`BaselineV4.fs
emitForOf`) while HL always calls `forofNext`. Both are right and they agree. js-engine-gaps-3 adds two
more of the right shape: a strict-mode failed `delete` is a JsIR conditional calling the `StrictFailure`
intrinsic, and object spread is the `CopyDataProperties` intrinsic.

Corollary for the front-ends: `JsIRToHL.fs`, `BaselineV4.fs` and the `LowJsOp` arms of `LowCodeGen.fs`
must not contain spec algorithms (ToPrimitive, ToBoolean, StrictEquality, OrdinaryCallBindThis,
SetFunctionName / function metadata, global reference resolution). They contain the calling sequence and
fast-path guards only.

## Inventory

### Already decided above the split (fine)

Desugarings, or calls of intrinsics/builtins written into JsIR; both tiers see the same calls.

| Semantic | Where | Runtime operations it emits |
|---|---|---|
| Classes (heritage, members, call check, derived-constructor checks, `super`) | Parser `parseClassBody`, `rewriteClassSuper` | intrinsics ClassInherit, ClassDefineMembers, ClassCallCheck, DerivedConstructorCheck / Return |
| Private names | Parser; JsAstToJsIR `privateRead` / `privateWrite` | `js_private_get` / `js_private_set`; PrivateDefine / Has / NameAlloc |
| Destructuring (patterns, defaults, array and object rest) | Parser `desugarDestructRecursive` | `iter_take`, ArrayRest; object rest = copy, then `delete` per excluded key |
| Parameter defaults, `arguments` | Parser `parseParametersWithDefaults`, `injectArguments`, `Ast.mapParametersToArguments` | a `...arguments` rest parameter; formals copied from `arguments[i]`, or (sloppy, simple parameters, no direct eval) every use of a formal is `arguments[i]` itself (mapped) |
| Spread in calls, arrays, `new` | JsAstToJsIR `lowerSpreadArray` | SpreadAppend, ArrayAppend, `fn_apply`, `js_construct_apply` |
| Object literal members after the first non-plain one; object spread; `__proto__:` | JsAstToJsIR `lowerObject` | DefineAccessor, DefineData (with NamedEvaluation flag), CopyDataProperties, ObjectLiteralProto (gaps-3; master used `js_object_assign`, a Set) |
| NamedEvaluation | JsAstToJsIR `inferredName`, NamedEvaluation intrinsic form (gaps-3) | `FuncDef.InferredName`, `JsIR.jsVisibleName` |
| Function kind facts | Parser `FunctionInfo`, `FuncDef` | FormalLength, IsStrict, IsArrow / IsMethod (gaps-3), SourceId / Start / End |
| Strict `delete` failure | JsAstToJsIR `strictDelete` (gaps-3) | `delete ... ? true : StrictFailure(6, key, obj)` |
| Template literals | JsAstToJsIR | `to_string` and `+`; tagged: TemplateObject with a site key from the parser (source id and offset): cached per site in the realm's template registry, `raw` and the object frozen |
| Regex literals | JsAstToJsIR `leaf` | `regex_compile` |
| Optional chaining | Parser | `x == null ? undefined : ...` |
| Compound assignment, `++` / `--` | JsAstToJsIR `lowerCompound`, `lowerPreUpdate`, `lowerPostUpdate` | compound: binary operators; update: `EUnary(PreInc/PreDec)` is the value operation ToNumeric(v) ± 1 (`js_increment` / `js_decrement`, Smi fast path on both tiers), postfix keeps `EUnary(ToNumeric)` (`to_numeric`) as the old value |
| Temporal dead zone (static part) | JsAstToJsIR `LowerScope.Pending` | a use of a `let` / `const` lowered before its declaration in the same function: the TdzError realm intrinsic (ReferenceError). Uses from a closure or another `switch` case: the dynamic part, below |
| `this` of sloppy functions | BaselineV4 prologue, JsIRToHL prologues | both call `js_sloppy_this` (undefined / null -> globalThis, a primitive -> ToObject through the realm's toObject) for a `this` that is not an object |
| Script `var` / function bindings | BaselineV4 `compileGlobalVarDeclareWord`, JsIRToHL `scriptVarNames` | `baseline_global_var_create`: a non-configurable property of the global object, created once |
| Logical assignment | JsAstToJsIR `compoundToBinary` | `&&`, `||`, `??` |
| `with` | `Ast.desugarWithBody` | `WithHasBinding(o, "x") ? o.x : x` for each free name (HasProperty, then `@@unscopables`; `Array.prototype[@@unscopables]` exists) |
| Direct eval | JsAstToJsIR `lowerCall` | realm intrinsics directEval / originalEval |
| Explicit receiver calls | Parser CallWithThis | a call with an explicit `this` |
| Evaluation order of member assignment | JsAstToJsIR `lowerAssignment` | receiver, key, value in source order (probe 16: both tiers right) |
| Iteration protocol of `for...of` | runtime | forofOpen / forofNext / forofClose / forofDone |
| Key snapshot of `for...in` | runtime | `obj_keys_enum_proto` |

### Lowered separately by each tier

"Same op": **yes** = both tiers end in the same runtime operation for every case they do not decide on a
fast path; **partial** = for some inputs, or the same core reached through different entry points with
different checks around it; **no** = different code. "Right" is checked against Node 22 where a probe or
conformance case exists. State as of js-engine-gaps-3 unless marked "master".

| # | Semantic | Baseline | HL | Same op | Right / note |
|---|---|---|---|---|---|
| 1 | Named Get `o.x` | IC words `compileNamedReadICWord`, `compileMethodNamedReadICWord` (own / proto / accessor / dyn-map / string / function-prototype guards); miss `baseline_named_get`, `obj_get_by_name`, `invoke_accessor_getter` | `LLetJsPropGet` -> `baseline_named_get`; in loops HlIcSeed -> `LetICGet` (LowCodeGen's IC) | yes | both; two IC implementations |
| 2 | Computed Get `o[k]` | `compilePropertyReadWord`: element / string fast paths, `computed_string_dynmap_get_ic`, then `obj_get_by_val` + `invoke_accessor_getter` | `js_get_by_val` | partial | two by-value entries around one core (`createCoercionBuiltins`) |
| 3 | Named Set `o.x = v` | `compileNamedWriteICWord`, miss `baseline_named_set` | `baseline_named_set` | yes | |
| 4 | Computed Set | `compilePropertyWriteWordCore`: `ic_try_set_own_dynmap_key`, `obj_set_by_val` | `js_set_by_val` | partial | as row 2 |
| 5 | Strict-mode Set (a refused assignment throws) | `baseline_named_set_strict`, `obj_set_by_val_strict` | `js_strict_set_check` before the ordinary Set | partial | one core (`strict_set_refuse`), two calling sequences; HL's check-then-set runs [[GetOwnProperty]] twice, which a proxy observes |
| 6 | Get / Set on a nullish base | the words throw the TypeError inline (`typeErrorDiag*` + thrower) | `coercibleReadWrapper` in LowerToLowIR (gaps-3: also computed writes) | no | both right on the cases; two throwers with different messages |
| 7 | `delete o.x`, `delete o[k]` | `compilePropertyDeleteKeyWord`: nullish TypeError inline, `reflect_delete_property` | gaps-3: `reflect_delete_property` behind a nullish test that throws by reading `obj.delete`; master: `obj_delete_by_name` / `obj_delete_by_key`, which have no implementation (compile error) | partial | baseline; the HL nullish throw borrows the Get error |
| 8 | `delete x` | `compileGlobalBindingDeleteWord` | `reflect_delete_property(globalThis, "x")` | no | |
| 9 | Global name read | `compileGlobalBindingReadICWordCore`: global lexical cells, IC, ReferenceError when missing | `JsPropGet(globalThis, name)`; never a ReferenceError | no | baseline (probe 6) |
| 10 | `typeof` of an undeclared name | `compileGlobalBindingTypeofReadICWord` | `JsPropGet`, then `js_typeof` | no | both right (HL because it never throws) |
| 11 | Global `var` / function declarations, global writes | `compileGlobalVarDeclareWord`, `compileGlobalDeclarationWord`, `compileGlobalNamedWriteICWord`, `baseline_global_lex_store` | `JsPropSet(globalThis, ...)` | no | neither: the bindings are configurable on both (probe 10) |
| 12 | Script `let` / `const` / `class` across scripts | global lexical cells (`baseline_global_lex_cell`) | locals of the program function, invisible to later scripts | no | baseline |
| 13 | `typeof v` | `js_typeof`; `typeof v === "lit"` decodes heap tags inline (`emitTypeofCodeFromRdi`) | `JsTypeOf` -> `js_typeof` | partial | both right (probe 22); the inline decoder is a second copy of `js_typeof`'s table |
| 14 | ToBoolean in conditions | `emitFalsyJumpPatches`: immediates inline, heap values `js_not` | `truthyIf`: `js_not(js_not(v))` | yes | |
| 15 | `!v` | `js_not` | `JsNot` inline in LowCodeGen: `v < 5` (decides immediates only) | no | baseline; on HL `!""`, `!NaN`, `!-0`, `!0n` are false (probe 1, `corejs-trim-forced`) |
| 16 | `+` | add word, slow `js_add_slow_runtime` (ToPrimitive default, `@@toPrimitive`, Symbol TypeError, BigInt) | `JsAdd`: Smi path, then LowCodeGen `jsOpToPrimitive` (valueOf / toString only, no hint, no `@@toPrimitive`, no Symbol check) and the primitive `js_add_slow` | no | baseline (probes 5, 27) |
| 17 | `-` `*` `/` `%` | `js_*_slow_runtime` (ToNumeric, BigInt) | inline, `jsOpToPrimitive`, primitive `js_*_slow` | no | baseline |
| 18 | Unary `-` | `js_neg_runtime` | `JsNeg` inline, slow `js_mul_slow(x, -1)` | no | baseline (probe 4: on HL `-5n` is a number) |
| 19 | Unary `+` | `to_number_runtime` (gaps-3: Smi fast path) | `to_number` | yes | same body |
| 20 | `**` | `math_pow` | `math_pow` | yes | |
| 21 | `===`, `!==`, `switch` cases | `strictEqual` behind `emitStrictEqFastPath` | `JsStrictEq` inline in LowCodeGen, no slow call | no | baseline (probe 2: on HL `5n === 5n` is false, `switch (5n)` misses) |
| 22 | `==`, `!=` | `loose_eq` behind a Smi fast path | `JsEq` inline, then `loose_eq` | partial | HL's inline part crashes on `f == null` with a function f (2 HlSkip) |
| 23 | `<` `<=` `>` `>=` | `jsLessThan` / `jsLessOrEqual` (ToPrimitive number, BigInt) | `jsRelational` inline (Smi, float, string), then `js_relcmp` | no | baseline (`relational-and-equality-with-objects`) |
| 24 | Bitwise, shifts, `~` | `js_bit*`, `js_sh*`, `js_bitnot` with Smi fast paths | the same builtins | yes | |
| 25 | `in`, `instanceof` | `js_in`, `js_instanceof` | the same | yes | |
| 26 | `??`, `&&`, `||` | jump words (`emitNullishJumpPatches`, `emitFalsyJumpPatches`) | `JsEq(v, null)`, `truthyIf` | yes in effect | |
| 27 | Object literal | static shape descriptor (`compileObjectLiteralStaticWord`) or `compileCreateObjectWord` (inline allocation, prototype from the context); members `obj_define_own_data_by_name` (gaps-3; master: a named-write IC, a Set) | `obj_create_default`; members `obj_define_own_data_by_name` (gaps-3; master: `JsPropSet`) | partial | members shared since gaps-3; OrdinaryObjectCreate is implemented twice |
| 28 | Array literal | `compileArrayFromStackWord` (inline allocation) | `JsNewArray` (LowCodeGen) | no | equivalent today; two allocators |
| 29 | Function object creation and metadata | `compileFunctionObjectWord` (inline) + `FuncTable.setMeta` (FormalLength, source span; gaps-3: no-prototype and sloppy-ordinary bits computed in BaselineV4 from IsArrow / IsMethod / Kind / IsStrict) | closure record in LowerToLowIR (`LLetMakeClosure`): `callMeta` = number of parameters, no `setMeta` | no | baseline: HL `length` counts every parameter (probe 9), has no source text (probe 28), no page-function marker, an arrow or method gets a `prototype`, a sloppy function lacks `arguments` / `caller` |
| 30 | `fn.name` | `jsVisibleName fn` into the function object | gaps-3: `withFunctionName (jsVisibleName fn)` on the ident; master: the ident's own name, inferred names lost (probe 20) | yes (gaps-3) | |
| 31 | `prototype` own property | lazy `objGetFunctionPrototype`, gated by the setMeta bits | same lazy path, no bits | no | baseline (gaps-3); HL: a function expression has no own `prototype` before it is read, an arrow gets one when read (probe 8, `fn-prototype-property-attributes`) |
| 32 | Generator function objects | `coroInitFunction` | refused | n/a | owner decision |
| 33 | `this` of a plain call | caller passes undefined; a sloppy callee's prologue substitutes globalThis (`compileFunctionBodyIntoSlot`) | gaps-3: the same rule in `lowerFuncDef` (and `tryTierEntry`); master: caller passed globalThis, strictness ignored (probes 7, 21) | same rule, three copies | both lack ToObject of a primitive `this` (probe 31) |
| 34 | Calls | call words -> `b4:call-rooted-stack` adapter (Compile.fs) | `fn_apply(callee, this, array)` | no | equivalent; HL allocates an argument array per call |
| 35 | `new` | `compileConstructNoThisFromStackWord` | `js_construct_apply` | no | equivalent today |
| 36 | Rest parameter | `emitInitializeRestParameterInline` | `restParameterArray` (loop over `js_args_base`) | no | equivalent; two copies |
| 37 | Closures, per-iteration `let` | env objects, `emitCloneEnvInline` per iteration | heap cells; the `for (let ...)` header has one cell for the whole loop | no | baseline (probe 23) |
| 38 | `with` lookups | the JsIR desugaring only | `chooseWith` adds a second `js_in` chain on top of the desugaring | no | HL looks twice; both ignore `@@unscopables` (probe 25) |
| 39 | `arguments` in nested functions | captured like any binding | `arguments$N used but not defined` (`fn-tostring-nested-and-args`) | no | baseline |
| 40 | `for...in` skipping deleted keys | gaps-3: `js_in` test per key | gaps-3: `js_in` test per key, its own loop | same op, two loops | |
| 41 | try / catch / finally completion | FinallyScope, completion temps | `lowerCompletionScope` | n/a (control flow) | master: HL crashed on a property read of a literal null inside `try` (2 HlSkip; gone in gaps-3) |
| 42 | Generators, async, await | coroutine frames, `emitSuspendYield` | refused | n/a | owner decision |
| 43 | Errors the engine throws | `emitThrowValueInRaxForWord`, prebuilt TypeErrors with diagnostics | LowCodeGen `ThrowWithUnwind`, `getTypeErrorThrow` | partial | messages differ |
| 44 | `Error.stack` frames | per-block code-position tables (`FuncTable.registerCodePositions`) | none: HL frames are not described | no | baseline |

**Count.** 44 semantics are lowered by each tier separately. 8 end in the same operation (1, 3, 14, 19,
20, 24, 25, 26), 2 implement one rule twice (30 after gaps-3, 33), 9 share part of the path (2, 4, 5, 7,
13, 22, 27, 40, 43), 3 are control flow or the suspension decision (32, 41, 42), and 22 are separate
implementations. Of those 22, HL's copy is wrong against the spec in 14 (rows 9, 12, 15-18, 21, 23, 29,
31, 37-39, 44; add the crash in the partial row 22), both copies are wrong in 1 (row 11), and both are
equivalent today in 7 (6, 8, 10, 28, 34-36), where the risk is future drift, not a known bug.

**Largest families:**

1. **Operators and coercion** (rows 13-23, 11 rows, 7 HL xfails). HL's operators are implemented in the
   *shared* code generator: `LowCodeGen.fs` `LowJsOp`, `jsOpToPrimitive`, `jsRelational` re-implement
   ToPrimitive, ToBoolean and StrictEquality and call the *primitive* builtins (`js_add_slow`,
   `js_mul_slow`) that `createCoercionBuiltins` (`js/Runtime/Builtins.fs`) wraps for everybody else. That
   is also JS semantics in a backend file, which the FCS/JS separation (`docs/FCS-JS-SEPARATION-AUDIT.md`)
   wants out.
2. **Function objects and metadata** (rows 29-31, 36, 44; 9 HL xfails). One object, two builders; only
   baseline records FuncTable metadata, and since gaps-3 baseline also *computes* the own-property bits.
3. **Bindings, scope, `this`** (rows 8-12, 33, 37-39; 2 HL xfails, and the reason tier-up refuses any
   function with free names: `checkTierBody` "non-local binding").
4. **Property access** (rows 1-7, 27): two IC engines over shared slow paths; strict Set, nullish base and
   delete each have per-tier entry points. gaps-3 cleared its xfails; the duplication remains.

## HL expected failures, grouped by root cause

Both columns measured (`SUSPEND_TIER=hl --suspend-conformance-test`, exit 0 on both):
master d13b0ecd total=1013 pass=600 xfail=408 fail=0 skipped=5; js-engine-gaps-3 ab4adf5b total=1029
pass=662 xfail=364 fail=0 skipped=3. Groups come from the observed failure each xfail prints, and from
whether the case is also an xfail on baseline.

| Group | master | gaps-3 | Inventory rows | Cases |
|---|---|---|---|---|
| S. Suspension refused on HL (owner decision) | 319 | 320 | 32, 42 | every case of gen-*, async*, yield-star, ordering, mixed, and suspending cases in other categories |
| B. Same gap on both tiers (also xfail on baseline) | 34 | 26 | shared gaps | async generators do not parse (8), core-js RegExp / Symbol detection (10 on master), `new.target`, iterator helpers, ... |
| D1. `delete` | 29 | 0 | 7 | `*-delete-*`, every object rest (the rest desugaring deletes), `define-property-defaults-false`, IC cases with deletes |
| D2. Operators and coercion | 7 | 7 | 15, 16, 17, 23 | `symbol-toprimitive-hints`, `date-prefers-string-in-addition`, `valueof-returning-object-falls-back`, `relational-and-equality-with-objects`, `boolean-contexts-do-not-call-valueof`, `symbol-to-string-coercion-throws`, `corejs-trim-forced` (`!!""`) |
| D3. Function objects and metadata | 13 | 9 | 29, 30, 31, 39 | `fn-tostring-declaration`, `-native`, `-non-ascii`, `-nested-and-args`, `function-prototype-tostring-requires-function`, `function-length-with-defaults-and-rest`, `class-super-js-parent-returns-existing-instance`, `fn-prototype-property-attributes`, `fn-own-property-names` (new in gaps-3; the `fn-tostring-*` cases now print `function f() { [native code] }`: the name is there, the source is not); master also `fn-name-bound`, `fn-name-length-descriptors`, `class-method-attributes-and-names`, `ic-getter-on-function-prototype`, `with-var-initializer-names-anonymous-functions`, `function-constructor-parameters-and-body` |
| D4. `this` and strictness | 2 | 0 | 33 | `class-methods-are-strict`, `static-method-this-and-inheritance` |
| D5. Writes to a nullish base | 2 | 0 | 6 | `computed-write-on-undefined-throws`, `computed-write-on-nullish-evaluation-order` |
| D6. Bindings | 2 | 2 | 9, 37 | `undeclared-name-throws-reference-error`, `let-captured-per-iteration` |
| Skipped (crash / nondeterministic) | 5 | 3 | 22, 41 | `f == null` crash (2), `large-arrays`; master also null read in `try` (2) |

master: 408 = 319 + 34 + 55. gaps-3: 364 = 320 + 26 + 18.

Group S counts the cases whose observed failure is the suspension refusal; async generators fail to
parse on both tiers and are counted in B. The 18 remaining HL-only failures on gaps-3 are three
families: operators and coercion (7), function objects and metadata (9), bindings (2).

## Differential probe

40 small scripts (`tests/tier-diff/`, expected values from Node 22 in `expected.tsv`), run with
`SUSPEND_PROBE` on both tiers of master d13b0ecd and of js-engine-gaps-3 ab4adf5b (p37 excluded there).

**HL-only differences on gaps-3** (10): 1 `!` of heap falsy values (`""`, NaN, -0, 0n), 2 BigInt `===`
and `switch`, 4 unary minus of a BigInt gives a number, 5 `@@toPrimitive` hint and Date in `+`,
6 no ReferenceError for an undeclared name, 8 a function expression has no own `prototype`, 9 `length`
counts parameters after a default, 23 one `let` binding for the whole `for` loop, 27 Symbol in `+` / `*`
does not throw, 28 no source text from `toString`.
Fixed by gaps-3 (HL-only on master): 7 / 21 strict `this` and class methods, 20 inferred names, the four
probes using `delete` (10, 13, 24, 30), 37 (a null read inside `try` crashed the HL process).

**Differences both tiers shared** (fixed once, above the split or in the runtime, on js-semantics-unify;
each is a conformance case of category `plain-shared-semantics`, checked against Node):

| Probe | Script | Node | Both tiers before | Fix |
|---|---|---|---|---|
| 3 | `var x="5"; ++x` and `++o.a` | 6 | 51 | prefix update lowered as the value operation ToNumeric(v) ± 1 (`js_increment` / `js_decrement`), postfix through `to_numeric`; BigInt included |
| 10 | script `var` / function bindings, `delete globalThis.gv` | false,false,false | true,true,true | `baseline_global_var_create` on both tiers (HL: per script `var` / function name before the body) |
| 11 | read of a `let` before its declaration | ReferenceError | no error | static TDZ in JsAstToJsIR (TdzError intrinsic); closures and other `switch` cases checked at run time (baseline; HL xfail) |
| 17 | sloppy `arguments` mapped to formals | 2,3 | 1,1 | `Ast.mapParametersToArguments`: a formal IS `arguments[i]` (a compiler binding reaches the array from nested functions; a call of a formal passes `this` undefined) |
| 25 | `with` and `@@unscopables` | 1,9 | 1,2 | the WithHasBinding realm intrinsic in the guard; `Array.prototype[@@unscopables]` added |
| 31 | sloppy method called on a primitive: `typeof this` | object | number | `js_sloppy_this` in both prologues (ToObject through the realm's toObject) |
| 38 | tagged template object: one per site, frozen | false,true,true | false,false,false | TemplateObject caches per site key and freezes (`LangIntrinsicsRuntime.templateObject`) |

The Arguments object (done after the seven, one change above the split). The parser's `injectArguments`
puts `makeArguments(arguments, callee, strict)` (Ast.Intrinsic.MakeArguments, a realm-intrinsics entry,
SpecGapsRuntime) first in the body: the arguments array (the `...arguments` rest parameter both tiers
already bind) becomes the Arguments object in place. Its [[Prototype]] is %Object.prototype%, a hidden
slot (`HiddenSlot.argumentsObject`) marks it, and it has own @@iterator %Array.prototype.values% and own
`callee`: the function, or for a strict function the %ThrowTypeError% accessor pair. The function
object reaches the statement through a binding JsAstToJsIR adds (`FuncDef.CalleeBinding`,
`Ast.CalleeBindingName`), which baseline sets at entry like a self binding and HL binds to the
function's LetRec binder. What the marker changes: IsArray (`Array.isArray`, concat spreading, flat,
ArraySpeciesCreate: ArrayRuntime `isArraySpec`, SpecGapsRuntime `isArrayValue`),
`Object.prototype.toString` (`[object Arguments]`) and JSON.stringify (an object). The element fast
paths still treat it as array storage. Cost: when baseline reads the arguments only as `arguments[i]` /
`arguments.length` from the caller's area (the rest-frame reads), the statement is dropped with the
array. `Object.defineProperty` of an accessor on an array used to be ignored. Now an accessor on a
non-index key goes to the array's expando companion when it has one; an array without a companion
still ignores it.

The dynamic dead zone (done after the Arguments object, one change above the split, JsAstToJsIR
`markPendingCases`). A `let` / `const` gets a check at run time only where lowering cannot decide: a
function created before its declaration completes mentions it (a function declaration of the block is
created on entry, a function expression or arrow textually before the end of the declaration), or another
case of its `switch` mentions it (the cases of a switch are now one scope; each case used to be its own
block). Such a binding is declared at the start of its block holding the hole marker (`LHole`, the value 7),
its declaration becomes an assignment, and a read from another function or another case is
`x === hole ? TdzError : x`; a write computes its value first, then checks (`tdzWrite`). Reads in the
declaring function and case are not checked: static `Pending` already throws for a use before the
declaration there. Not covered: destructuring assignment targets and `delete`, module top level, and a
`switch` case test expression. Script top level keeps the global lexical cells, which check in the runtime.
HL: a function that has such a binding and a closure capturing it throws TypeError "Cannot read
properties of undefined" before its first statement runs. Its JsIR and linearity IR (box, store 7,
closure, assignment) look right, and the same binding read from another `switch` case without a closure
works. The two dead-zone cases are HL xfails until this is found. Found while testing, also on master:
baseline `for (...) { let v = ...; fns.push(() => v) }` shares one `v` between iterations (closures see
the last value, Node gives one per iteration); HL is right.

Per-iteration `let` / `const` in closures (done after the dead zone, one change above the split,
JsAstToJsIR `withPerIteration` / `byValueCaptures`). Baseline keeps one environment per function and
used to clone it at the end of an iteration only for bindings of a `for` head: a `let` declared in the
loop body was shared by every iteration's closures, and the clone left closures of earlier iterations
with stale copies of the function's other captured variables (`var c; for (let i...) fs.push(() => c++)`).
HL boxes a body binding per iteration but shared the head binding (`for (let i...) fs.push(() => i)`
gave 333). Now a function expression or arrow created in a loop body captures the per-iteration
bindings it mentions by value: it is lowered inside `((p1, ..) => function ...)(b1, ..)`, an arrow
wrapper called on the spot whose parameters stand for the bindings. That is exact when nothing assigns
the binding after its declaration (a `for` step runs on the next iteration's copy), which is the
condition for a binding to be listed (`assignedNames`); the binding is then no longer captured, so
baseline does not clone, and loops without closures do not change. Not covered: a binding the body
writes (baseline's clone, HL xfail `let-loop-binding-written-in-the-body`), a function declaration in
the loop body, and a binding in its dead zone when the closure is made.

makeArguments used to define `callee` and @@iterator with descriptor objects; on an array that sets the
attributes with `obj_set_prop_flags`, which clones a shape, so every call that kept its arguments
added two shapes (a 100k-iteration bench did not finish). Now `JsHeap.defineOwnDataWithFlags` defines
them on the array's companion through the flag-aware transitions (`objDefineOwnPropertyByNameFlags`
accepts an array with a companion). jsruntime `arguments objects keep the shape count flat` runs
300k calls and checks the shape count.

The parameter mapping (row 17) is skipped when it cannot be observed (`argumentsMappingUnobservable`):
no parameter is written anywhere in the function or a nested one, and `arguments` is only read as
`arguments[i]` / `arguments.length`. The mapped rewrite now also maps a `for (a in o)` / `for (var a of
xs)` head that names a parameter (it was left unmapped).

Found while testing, baseline only (master too), now fixed: a method
call through a literal index of a rest-parameter array, `function f(...r){ return r[0](2) }`, threw
"Cannot read properties of undefined", and so did `arguments[0](x)` in a function with parameters. The
rest-frame-read analysis (BaselineV4 `computeRestFrameReadNames`) took `r[0]` for an element read from
the caller's argument area and did not allocate the array, but a method call passes the array as
`this`. A method call on the rest array (or an alias of it) now keeps the array.

Probe 8 (`(function(){}).hasOwnProperty('prototype')`) was wrong on both tiers on master; gaps-3 fixed it
on baseline only, through the FuncTable bits HL functions do not get (row 29): a fix that landed in one
tier because the rule lives in that tier.

## Plan: operation families to unify, in order

Each step: choose or write the shared operation first; move both tiers onto it, keeping only fast
paths; delete the duplicate; remove the cleared HL xfails; add the Node-checked probes as conformance
cases. Gates for every step: `--test`, conformance on both tiers, `tools/gc-stress-gate.sh` at 4096 and
16384 (also with `GC_STRESS_VERIFY=0`), and, where LowCodeGen or LowerToLowIR change,
`tools/lang-name-gate.py`, the FCS sweep and `tools/output-hash.sh` for the runtime.

### Step 1. Operators and coercion out of the shared code generator

**Done** (js-semantics-unify). Every `LowJsOp` arm keeps its inline fast path and calls the operation
the baseline tier calls for the rest, with the original operands, in the JS-operator frame: `+ - * / %`
-> `js_*_slow_runtime`, unary `-` -> `js_neg_runtime`, `< <= > >=` -> `jsLessThan` / `jsLessOrEqual`
(`>` and `>=` with swapped operands, as on baseline), `==` / `!=` -> `loose_eq`, `===` / `!==` ->
`strictEqual` (inline only for equal immediates, unequal immediates and two small integers), `!` ->
`js_not` for a heap value; HL's unary `+` calls `to_number_runtime`. `jsOpToPrimitive` and
`jsOpIfObject` are deleted, and so is the `js_relcmp` slow path. Not done: the fast-path emitters are
still in `compiler/CodeGen` (moving them to the JS pack is separation work; the language-name count of
LowCodeGen did not rise). Cleared on HL: D2 (7) and `bigint-arithmetic-and-strict-equality`, probes 1,
2, 4, 5, 27. HL's inline string and float comparisons of `jsRelational` stay as fast paths (two heap
numbers, two flat strings, a small integer against a heap number); anything else reaches `jsLessThan`.

Plan as written:

Rows 13-23. HL's `JsAdd`, `JsSub`, `JsMul`, `JsDiv`, `JsMod`, `JsNeg`, `JsLt`..`JsGe`, `JsEq` / `JsNe`,
`JsStrictEq` / `JsStrictNe` and `JsNot` keep their Smi (and heap-number) fast paths and call what baseline
calls for everything else: `js_add_slow_runtime`, `js_*_slow_runtime`, `js_neg_runtime`, `jsLessThan` /
`jsLessOrEqual`, `loose_eq`, `strictEqual`, `js_not`. `jsOpToPrimitive` and the inline string / float
classifiers of `jsRelational` are deleted, not moved. The remaining fast-path emitters move from
`compiler/CodeGen` into the JS pack (`compiler/JavaScript`), as the separation audit plans.

- Clears: D2 (7), probes 1, 2, 4, 5, 27; probably the `f == null` crash (2 skips), which is in the
  inline `JsEq`.
- Risk. GC rooting: low; the slow paths already run in the `enterJsOpSlowPath` frame and the call keeps its
  shape, only the address changes. IC interaction: none. Performance: HL loses the inline float and
  string comparisons of `jsRelational` unless they are kept as fast paths that are provably complete
  (two heap numbers, two flat strings); baseline does not change. Separation: lowers the language-name
  count of `compiler/CodeGen`.

### Step 2. Function objects and metadata

**Done** (js-semantics-unify). `JsIR.functionMeta fn` makes the metadata words of the function object
a FuncDef produces (formal length, the no-prototype and sloppy-ordinary bits, the new
`FuncTable.metaPresent` bit, source id and span) and `JsIR.setFunctionMeta` writes them to the FuncTable
slot. Baseline calls them where it allocates the slot. JsIRToHL states the words on the function's
binder (`Ident.FunctionMeta`, opaque words that travel with the binder like `FunctionName`), and
LowerToLowIR hands them with the closure's slot to the front-end's hook (`funcTableSetMeta`). An HL
function stays a closure record (magic 0x43, the runtime's layout). The readers (`fn_meta` length and
source text, `fn_is_page_function`, the no-prototype gate of the function-prototype read, the own-keys
bits) take a 0x43 closure for a page function when its slot has `metaPresent`; runtime functions' slots
stay zero. Cleared on HL: 9 xfails (`function-length-with-defaults-and-rest`,
`function-prototype-tostring-requires-function`, `fn-tostring-declaration` / `-native` / `-non-ascii` /
`-nested-and-args`, `class-super-js-parent-returns-existing-instance`, `fn-prototype-property-attributes`,
`fn-own-property-names`); probes 8, 9, 28. Not done: the rest array as one runtime operation, and
Error-stack positions for HL frames.

Plan as written:

Rows 29-31, 36, 44. One description of a JS function object, produced from the FuncDef once:
FormalLength, source span, the no-prototype / sloppy-ordinary bits, kind, page-function marker
(`FuncTable.setMeta` and its bit rules move out of BaselineV4 into one function both tiers call at
compile time with the FuncDef). HL's `LLetMakeClosure` path gets the FuncTable slot's metadata from it
instead of counting parameters. The rule lives in the JS pack; LowerToLowIR's closure layout is shared
with F# closures (`ClosureLayout`, `BuiltinMetadata.ClosureSlots`) and must not learn JS facts directly.
Rest-parameter arrays become one runtime operation (`args_rest_array(from)`) both tiers call, with an
inline copy loop only as a fast path. Error-stack positions for HL frames come later (they need a
code-position table from LowCodeGen).

- Clears: D3 (9), probes 8, 9, 28; prerequisite for tier-up preserving `fn.toString()` and `length`.
- Risk. GC rooting: low (metadata is compile time; the allocation does not change). IC interaction: the
  function-prototype IC guard (`functionPrototypeICGuardId`) reads the same bits. Performance: none.

### Step 3. Bindings and `this`

Rows 8-12, 33. Runtime operations for resolving an unqualified name outside the function's own scope:
GetValue / PutValue / typeof / delete of a global reference (global lexical cell, then the global
object, else ReferenceError), CreateGlobalVarBinding / CreateGlobalFunctionBinding (non-configurable),
and OrdinaryCallBindThis (undefined for strict code, globalThis or ToObject for sloppy code) as one
prologue fragment generated from `FuncDef.IsStrict` for both tiers. HL drops its program-frame script
lexicals in favour of the global lexical cells, and its second `with` lookup (`chooseWith`).

- Clears: D6 `undeclared-name-throws-reference-error`, probes 6, 10, 31 (10 and 31 are wrong on both tiers); removes the "non-local binding"
  refusal of `tryTierEntry`, which is what keeps most page functions from tiering up.
- Risk. IC interaction: medium; baseline's global-binding ICs keep their fast hit, their miss path calls
  the new operation. GC rooting: low. Performance: HL global reads become cached; the sloppy-`this`
  ToObject adds a tag test on the slow branch of the prologue only.

### Step 4. Property-access entry points

Rows 2, 4-7, 27. One entry per observable operation, called by both tiers on the slow path:
`get(o, key)`, `set(o, key, v, strict)` (strictness an operand; one implementation of the refusal, so
no check-then-set on HL), `requireObjectCoercible` with one TypeError, `deleteProperty(o, key)`,
`defineOwnData` (already shared), and OrdinaryObjectCreate for literals as a runtime operation whose
inline allocation in baseline is a fast path generated from the same shape description. The inline
caches stay tier-owned (they are fast paths) but must miss to these operations.

- Clears: no xfail on gaps-3 (they are gone); removes HL's `obj.delete` trick and the double
  [[GetOwnProperty]] of strict writes, and makes rows 2 / 4 one by-value entry.
- Risk. IC interaction: high (strict miss paths, IC slot population, the named-write IC counter tests).
  GC rooting: medium; baseline words publish operands with `emitRootedRawBuiltinCall`, a changed operand
  order needs the same publication. Performance: miss paths only.

### Step 5. Environments: per-iteration bindings, `arguments`, TDZ

Rows 37, 39 and probes 11, 17, 23. Above the split where possible: a JsIR statement for "copy this loop's
per-iteration bindings" at the continue point, so both tiers implement only "a new environment"; a JsIR
form for the `arguments` object (mapped in sloppy functions with simple parameters); a JsIR
`checkInitialized` for TDZ, emitted only where the parser cannot prove initialization.

- Clears: D6 `let-captured-per-iteration`, `arguments$N` failures.
- Risk. Performance of baseline loops (TDZ checks cost a compare per read where not elided). GC
  rooting: low. IC: none.

### Step 6. Shared gaps above the split

One place each: ToNumeric in prefix update (probe 3), `@@unscopables` in `desugarWithBody` (probe 25),
per-site frozen template objects (probe 38), object rest as CopyDataProperties with excluded keys (no
`delete`, no getter call on excluded keys), non-configurable global `var` (probe 10, if step 3 has not
already done it). Not tier drift, but cheap once the rule is in place.

### Not in this plan

Suspension on HL (320 xfails on gaps-3) stays an owner decision. If it is ever lifted, the coroutine
runtime (`compiler/QuoteLang/CoroutineRuntime.fs`) is already shared; the tier work is the frame layout.

## Enforcement

1. **Tier-differential gate.** A runner mode that executes every non-suspension conformance case on both
   tiers in one process and fails when the two *observed* strings differ, independent of the expected
   string. A case either agrees or is listed in a `TierDivergence` table with its inventory row; the table
   may only shrink (like `tools/lang-names.baseline`). The same comparison applies to test262: the runner
   on branch `test262-runner` already takes `--tier baseline|hl` and writes one `results-<tier>.tsv` per
   tier (a full run of both was in progress on 2026-12-06, `~/Dev/logs/test262/20261206-054641`). The gate
   is then "the HL verdict of a test equals the baseline verdict, or the test is in the divergence list".
   `tests/tier-diff/` seeds it with the probes above.
2. **Front-end operation lint.** A script beside `tools/lang-name-gate.py` that extracts the runtime
   operations each front-end calls (string literals passed to `builtin`, `javaScriptFrontendBuiltin`,
   `javaScriptLowBuiltin`, `emitRawCall`, `emitRootedRawBuiltinCall`, `emit*BuiltinInline`,
   `get*BuiltinWord`, and `BuiltinRegistry.getAddress` in the `LowJsOp` arms) and checks them against
   a checked-in table `tools/tier-ops.baseline` (operation -> the tiers that call it). A name called by
   only one tier, or a name with no registered implementation, fails unless the table lists it as a
   tier-owned fast path. It would have caught `obj_delete_by_name` (no implementation), the
   `js_strict_set_check` / `baseline_named_set_strict` pair, and `js_add_slow` beside
   `js_add_slow_runtime`.
3. **No spec algorithms in LowCodeGen.** After step 1 the `LowJsOp` arms contain a fast path and one
   call; the language-name gate covers `compiler/CodeGen`, and the slow-path builtins are JS pack facts.
4. **Rule for new semantics** (for CLAUDE.md's front-end notes): the shared operation or the JsIR
   desugaring first, then both tiers, then a conformance case that runs on both tiers.

## State of the audit

- master d13b0ecd: built, HL conformance run (numbers above), 40 probes on both tiers.
- js-engine-gaps-3 ab4adf5b: source diff read for JsIRToHL, BaselineV4, JsAstToJsIR, JsIR, LowerToLowIR
  and the runtime builtins it adds; built in a separate worktree, HL conformance run, the probes on
  both tiers (p37 excluded).
- js-semantics-unify, the seven shared semantics (2026-12-06, on master 524bc666): conformance baseline
  total=1071 pass=1042 xfail=29, HL total=1071 pass=688 xfail=380 skipped=3 (master: 1061 / 1032 / 29 and
  1061 / 678 / 380 / 3; the 10 new cases pass on both tiers); `--test` sim 340/343, chrome 59/61,
  dom-fixture 11/14, storage 44/44, jsruntime 473/473; the five `--engine-vm-*` suites, the lang-name gate,
  stress 16384 and 4096 green. Baseline micro-benchmarks (docs/BASELINE-SPEED-PLAN.md loops, 5 runs):
  unchanged or faster (`++` on a local Smi 10.5 -> 7.8 ms, the empty local loop 14.5 -> 12.4 ms). All 39
  probes (p37 excluded) now match Node on baseline; the HL-only differences are those of steps 1 to 3
  (probes 1, 2, 4, 5, 6, 8, 9, 23, 27, 28). The test262 harness's propertyHelper.js no longer reaches
  `obj_delete_by_key` on HL (gaps-3 moved `delete` to `reflect_delete_property`); it now stops on both
  tiers at the `%TypedArray%` byteLength getter, which the test262-runner branch adds.
