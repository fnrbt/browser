# Mutable DOM vs Immutable Layout Architecture

## The Key Insight

**The DOM is mutable, but layout results are immutable records that get CACHED.**

## Two Layers

### 1. DOM Layer (Mutable)

```fsharp
type DomNode = {
    id: NodeId                      // Stable, never changes
    mutable kind: NodeKind          // Can change (setText)
    mutable children: DomNode list  // Can change (appendChild)
    mutable dirty: bool             // Tracks if this node changed
    mutable subtreeDirty: bool      // Tracks if subtree changed
}
```

**Mutations are cheap:**
- `setText(node, "new text")` → `node.kind <- TextNode "new text"; node.dirty <- true`
- `appendChild(parent, child)` → `parent.children <- parent.children @ [child]`
- Just flips flags, doesn't rebuild anything

### 2. Layout Layer (Immutable Results, Cached by ID)

```fsharp
type MLayoutBox = {
    nodeId: NodeId           // Links to DOM node
    tag: string
    style: Style             // Immutable snapshot
    x, y, width, height      // Computed layout
    children: MLayoutBox list
    recomputed: bool         // Fresh vs cached
}

type LayoutCache = Map<NodeId, CacheEntry>
```

**Layout is incremental:**
```fsharp
layoutIncremental node availWidth cache =
    match Map.tryFind node.id cache with
    | Some entry when not node.dirty && not node.subtreeDirty ->
        // CACHE HIT - return existing MLayoutBox
        (entry.box, cache)
    | _ ->
        // CACHE MISS - compute new MLayoutBox
        let newBox = { ... }  // Fresh allocation
        (newBox, Map.add node.id { box = newBox; ... } cache)
```

## What We Avoid

### Old Immutable Path (NOT used)
```
Element tree (immutable)
  ↓ mutation
Rebuild entire Element tree (expensive!)
  ↓ layout
LayoutBox tree
  ↓ paint
DrawOps
```

**Problem:** Every mutation requires rebuilding the entire Element tree from scratch.

### New Mutable Path (USED)
```
DomNode tree (mutable, stable IDs)
  ↓ mutation (cheap - flip dirty bits)
DomNode tree (same objects, dirty flags set)
  ↓ incremental layout (uses cache)
MLayoutBox tree (only dirty nodes allocated)
  ↓ damage tracking
Dirty rects
  ↓ clipped paint
DrawOps (only for dirty regions)
```

**Win:** Only dirty nodes get new MLayoutBox allocated. Clean nodes return cached result.

## Example: Change Header Text

```fsharp
// Frame N: Initial render
let root = createElement ...
let (layout1, cache1) = layoutIncremental root 800.0 Map.empty
// All 10 nodes computed, cache has 10 entries

// Frame N+1: Mutation
setText headerText "New Text!"
// headerText.dirty = true
// header.subtreeDirty = true (parent)
// root.subtreeDirty = true (ancestor)

let (layout2, cache2) = layoutIncremental root 800.0 cache1
// root: CACHE MISS (subtreeDirty) → traverse children
//   header: CACHE MISS (subtreeDirty) → traverse children
//     headerText: CACHE MISS (dirty) → NEW MLayoutBox allocated
//   intro: CACHE HIT → return cached MLayoutBox (no allocation!)
//   contentDiv: CACHE HIT → return cached MLayoutBox
//   footer: CACHE HIT → return cached MLayoutBox
// Result: Only 3 boxes allocated (root, header, headerText)
//         7 boxes returned from cache
```

## Why This Works

1. **Stable IDs**: DOM nodes have permanent IDs (1, 2, 3, ...)
2. **Dirty tracking**: Mutations flip `dirty` and bubble `subtreeDirty` up to root
3. **Cache by ID**: `Map<NodeId, CacheEntry>` stores previous layout results
4. **Incremental traversal**: Only visit dirty subtrees, skip clean ones
5. **Immutable results**: MLayoutBox is immutable (safe to cache and share)

## vs React/Virtual DOM

**React (Virtual DOM):**
- Immutable virtual tree on every render
- Diff two immutable trees to find changes
- Apply minimal DOM patches

**Our Approach:**
- Mutable DOM with dirty flags
- Cache layout results by node ID
- Skip clean subtrees entirely (no diff needed!)

Both work, but dirty flags + caching is more efficient for browser-style incremental updates.

## The Answer to Your Question

> "didn't you say a mutable dom browser couldn't go by immutable tree because you'd need to allocate the entire document on every mutation?"

**Correct!** That's why:
- **DOM is mutable** (DomNode with mutable fields)
- **Layout output is immutable** (MLayoutBox records)
- **But we CACHE the immutable results** by NodeId
- **Only dirty nodes get new MLayoutBox allocated**

We're not rebuilding the entire tree. We're:
1. Mutating the DOM in-place (flip dirty bits)
2. Re-computing layout only for dirty nodes
3. Returning cached layout for clean nodes

The immutable Element tree path (Element → Layout.layout → LayoutBox) is still in the code but **not used** by the mutable browser. It's the old prototype code.
