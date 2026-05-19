# Summaries

Research notes will be appended here as sources are read.

## Cross-Cutting Takeaways So Far

- OSR is fundamentally state transfer: extract origin execution state, map it to an abstract/source state, then materialize target state.
- Mature systems do not encode each syntax case in runtime glue. They define a stable abstract frame or scope descriptor and make compilers preserve mappings to it.
- The hard split is extraction vs semantic mapping. Extraction is backend/register/stack metadata. Semantic mapping is compiler IR state and control metadata.
- Graal's model says frame states belong in the IR early, are updated by optimization, and are anchored at side-effecting/state-split nodes. This is directly relevant to avoiding B3 source-shape guesses.
- Exception handling in CPS is naturally represented by explicit handler continuations, often double-barrelled CPS: every function call has both a return continuation and an exception-handler continuation.
- Our failed rejected-await attempts match the literature's warning: a single fulfilled continuation entry is not a complete abstract target state for exceptional control. Rejected await needs a handler/control continuation, not a value patch.

## Deoptless

Local files: `papers/deoptless.pdf`, `papers/deoptless.txt`.

Important points:

- Defines OSR as exceptional control transfer between origin and target function versions while active frames must be rewritten.
- Separates OSR into source-state concepts: extract origin state, map origin to source, map source to target, materialize target state.
- Notes that origin and target can have vastly different concrete state formats, and inlining can split one physical frame into multiple target frames.
- Says much OSR complexity comes from weak abstractions that fail to cleanly separate state extraction from state mapping.
- Describes `Framestate` instructions inserted early. They capture operand stack, locals, and program counter, and optimization keeps them updated. `Checkpoint` anchors potential OSR exits after effects.
- Their deoptless path uses multiple optimized continuations selected by execution context; if no continuation matches, it can compile one or fall back.
- OSR-in compiles a one-shot continuation from the current bytecode PC to function end and pre-seeds the frontend abstract stack with interpreter operand-stack values.

Relevance to us:

- We currently do something close to one-shot OSR-in for await resume, but our abstract state is incomplete: it has values and some control slots, not a full continuation/control target for the rejected edge.
- The right abstraction is not "special-case statement await". It is "source-state at await has two possible successor continuations: normal and abrupt/rejected."
- B3 can stay extraction-focused if it records enough abstract state. But the abstract state must identify control successor(s), not just data slots.

## Flexible OSR in LLVM / OSRKit

Local files: `papers/osrkit-flexible-osr-llvm.pdf`, `papers/osrkit-flexible-osr-llvm.txt`.

Important points:

- Avoids machine-stack rewriting by treating OSR transition as a function call/tail call to a continuation function.
- Encodes OSR at IR level, not machine-code level.
- An OSR target continuation takes live variables at source point `L`, optionally runs compensation code, then jumps to continuation point `L'`.
- Compensation code is the explicit mechanism for cases where origin and target states do not line up exactly.
- Open OSR can generate the target continuation on demand. The continuation generator replaces the function entry point, removes dead code, replaces live variables with function parameters, and fixes phis.

Relevance to us:

- The function-call OSR style validates our managed wrapper approach. We do not need stack surgery.
- Compensation code is a useful mental model for B3-to-CPS mismatches. But it should be generated from structured descriptors, not handwritten runtime cases.
- For await, `L'` cannot always be the fulfilled post-await body. For rejected await, `L'` is the current exception/finally handler continuation. Our generator currently has only one `L'`.

## Self Dynamic Deoptimization

Local files: `papers/dynamic-deoptimization-self.pdf`, `papers/dynamic-deoptimization-self.txt`.

Important points:

- Self reconstructs source-level state from optimized machine state using scope descriptors.
- Scope descriptors record the virtual call tree of a physical frame, argument/local locations or constants, and expression-stack entries.
- Physical PC maps to virtual PC: a pair of scope descriptor and source position.
- Deoptimization transforms one optimized activation into one or more unoptimized activations.
- Using unoptimized target methods makes value placement unambiguous: all source variables and expression-stack slots have clear target locations.
- Deoptimization can be lazy: middle frames are marked and transformed when control returns to them, simplifying stack manipulation.

Relevance to us:

- This supports making a boring, canonical target representation. Complexity decreases when the target state is unoptimized/structured enough that every slot has an unambiguous destination.
- We are currently targeting an optimized-ish Linearity continuation body. For hard cases, a more canonical mini-interpreter/CPS target may be simpler than reconstructing arbitrary selected subtrees.
- The key missing descriptor is virtual PC/control position, not source names. For async, virtual PC should likely include `awaitId` plus `outcomeKind` plus handler stack identity.

## Graal IR for Speculative Optimizations

Local files: `papers/graal-ir-speculative-optimizations.pdf`, `papers/graal-ir-speculative-optimizations.txt`.

Important points:

- FrameState captures where to continue interpreting and how to reconstruct VM state from optimized physical state.
- FrameState maps locals and operand stack slots to IR values; code emission maps those IR values to physical locations.
- State-split nodes are side-effecting VM-state changes: stores, invocations, monitor operations. They carry the VM state after execution.
- Guards do not need to be permanently pinned to one deopt state early; with complete FrameState mapping, they can float and later use the last dominating state split.
- Instructions between state splits may be re-executed after deopt because they have no global side effects. Side effects define state boundaries.
- At merges, FrameState must be present if any incoming branch has a state split, preventing deopt from re-executing wrong branch effects.
- FrameStates can be hierarchical to represent inlined activations.
- Virtual objects are split into identity nodes and state nodes so deopt can materialize eliminated allocations.
- The paper explicitly calls out "explicit representation of exception edges as normal control flow" as part of the IR design.

Relevance to us:

- B3 snapshots should probably be anchored at semantic state-split boundaries. Await is definitely a state split: it installs continuation and returns to the event loop.
- Try/finally entering/leaving handler regions and completion-box writes are also state-split/control-state boundaries. If B3 knows only data stack but not handler/control successor, it is underspecified.
- We should stop thinking of B3 snapshots as only locals/eval/control arrays. They need an abstract VM-state node: data slots plus continuation PC plus current handler stack plus completion state.
- Graal's "last dominating state split" model suggests a way to reduce case count: define legal OSR points only at complete semantic state boundaries, not inside arbitrary lowered helper sequences.

## Compiling with Continuations, Continued

Local files: `papers/compiling-with-continuations-continued.pdf`, `papers/compiling-with-continuations-continued.txt`.

Important points:

- Advocates named, second-class continuations for compiler IR: every intermediate value and every control point is named.
- Local continuations represent branches, joins, and loops directly.
- Exceptional control is represented with double-barrelled CPS: functions take both an exception-handler continuation and a return continuation.
- Handler continuations are just continuations with a fixed exception type; applying a handler continuation is raising an exception.
- Local continuations are also used for exception handlers.
- This representation makes control-flow and exception edges explicit enough for optimization and code generation.

Relevance to us:

- Await is not just a value-producing operation. It captures both return and exception continuations across a suspension point.
- Current Linearity `AwaitResume` captures the return/fulfilled continuation. Rejected await needs either the handler continuation captured as a sibling entry, or a double-barrelled await-resume closure that stores both `k_return` and `k_throw`.
- Try/finally complexity is exactly what double-barrelled/handler CPS is meant to make explicit. If B3 does not identify `h`, runtime code will rediscover it badly.
