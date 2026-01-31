# Toy Browser Architecture (After Cleanup)

## Single Path: Mutable DOM + Cached Layout

### The Stack

```
┌─────────────────────────────────────────────┐
│ 1. DOM Layer (Mutable)                      │
│    MutableDom.fs                             │
│    • DomNode with stable IDs                │
│    • Mutable children, dirty flags          │
│    • API: createElement, appendChild, etc.  │
└─────────────┬───────────────────────────────┘
              │ mutation → flip dirty bits
              ↓
┌─────────────────────────────────────────────┐
│ 2. Layout Layer (Incremental + Cached)      │
│    IncrementalLayout.fs                     │
│    • Cache: Map<NodeId, MLayoutBox>         │
│    • Dirty nodes → recompute                │
│    • Clean nodes → cached result            │
└─────────────┬───────────────────────────────┘
              │ layout tree
              ↓
┌─────────────────────────────────────────────┐
│ 3. Damage Layer (Diff + Clip)               │
│    DamageTracker.fs                          │
│    • Diff old vs new layout by NodeId       │
│    • Generate dirty rectangles              │
│    • Clipped paint (skip clean regions)    │
└─────────────┬───────────────────────────────┘
              │ DrawOp list (clipped)
              ↓
┌─────────────────────────────────────────────┐
│ 4. Backend Layer (Pluggable)                │
│    SkiaBackend.fs (native → PNG)            │
│    CanvasBackend.fs (web → Canvas)          │
│    • Execute DrawOps                        │
│    • Backend-agnostic operations            │
└─────────────────────────────────────────────┘
```

## Key Files

### Core Engine (shared by both backends)
- **DrawOp.fs** - Backend-agnostic drawing operations
- **Dom.fs** - Element type (used for cascade only)
- **MutableDom.fs** - Mutable DOM with dirty tracking
- **HtmlParser.fs** - HTML → MutableDom
- **CssParser.fs** - CSS → StyleSheet
- **Cascade.fs** - Selector matching, specificity, inheritance
- **Style.fs** - Computed styles
- **Units.fs** - Unit resolution (px, em, rem, vw, etc.)
- **Layout.fs** - Layout helpers (layoutText, layoutStyled)
- **IncrementalLayout.fs** - Cached incremental layout
- **DamageTracker.fs** - Damage tracking + clipped paint

### Native Backend
- **SkiaBackend.fs** - Execute DrawOps with SkiaSharp → PNG
- **Program.fs** - Demo using old immutable path (kept for reference)

### Web Backend
- **CanvasBackend.fs** - Execute DrawOps with HTML Canvas
- **BrowserApp.fs** - Web demo entry point

## Test Files

### Current (Mutable Path)
- **test-mutable-browser.fsx** - 6-frame mutation demo with cache hits
- **test-simple-render.fsx** - Simple render for backend comparison

### Legacy (Immutable Path - archived)
- **test-simple-layout.LEGACY.fsx** - Old Element path
- **test-simple-layout2.LEGACY.fsx** - Old StyledNode path
- **test-borders.LEGACY.fsx** - Border rendering test

### Other Tests
- **test-parsers.fsx** - HTML/CSS parser tests
- **test-cascade.fsx** - Cascade algorithm tests
- **test-units.fsx** - Unit resolution tests
- **test-text-layout.fsx** - Text layout tests

## What Was Removed

### Layout.layout function
- Old entry point: `Element → LayoutBox`
- Used immutable Element tree (full rebuild on every mutation)
- Replaced by: `IncrementalLayout.layoutIncremental`

### Why?
The old immutable Element path required rebuilding the entire tree on every mutation. The new mutable path:
- Mutates DOM in-place (flip dirty bits)
- Caches layout results by NodeId
- Only recomputes dirty subtrees
- Much more efficient for incremental updates

## Performance

Example from test-mutable-browser.fsx (10-node tree):

**Frame 0** (initial):
```
10 computed, 0 cache hits
```

**Frame 1** (change header text):
```
3 computed, 3 cache hits (70% cached)
```

**Frame 5** (no changes):
```
0 computed, 1 cache hit (100% cached - zero work!)
```

## Running

**Native backend:**
```bash
dotnet build
dotnet fsi test-mutable-browser.fsx  # Generates frame-*.png
```

**Web backend:**
```bash
dotnet fable Browser.fsproj -o build
python3 -m http.server 8080
open http://localhost:8080/index.html
```

**Backend comparison test:**
```bash
cd ../../tests
node test-browser-backends.mjs
```

## Design Principles

1. **Mutable DOM, immutable results** - DOM is mutable (dirty flags), layout results are cached immutable records
2. **Incremental everything** - Only recompute what changed
3. **Backend abstraction** - DrawOp list works with any backend
4. **No premature optimization** - Simple, correct first; then optimize
5. **Real browser architecture** - Dirty bits, damage tracking, clipped paint (same as Chrome/Firefox)
