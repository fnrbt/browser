# Cleanup Plan: Remove Old Immutable Path

## Current State: Two Paths Exist

### OLD PATH (Element-based, fully immutable)
```
Element → Layout.layout → LayoutBox → Paint.paint → DrawOps
```

**Used by:**
- `test-simple-layout.fsx` (3 uses)
- `test-borders.fsx` (via layoutStyled)
- `test-simple-layout2.fsx` (via layoutStyled)
- `Program.fs` (via layoutStyled)

### NEW PATH (MutableDom-based, cached)
```
MutableDom → IncrementalLayout → MLayoutBox → DamageTracker.paintClipped → DrawOps
```

**Used by:**
- `test-mutable-browser.fsx` ✓
- `test-simple-render.fsx` ✓
- `BrowserApp.fs` (web demo) ✓

## What to Remove

### 1. Layout.layout function (line 279)
- Old entry point: `Element → LayoutBox`
- Only used by `test-simple-layout.fsx`
- **Action**: Delete function, delete test file

### 2. Paint.paint and Paint.paintBox
- Old paint: `LayoutBox → DrawOps`
- Used by old test files
- **Action**: Keep for now (still used by some tests) OR delete and update tests

### 3. LayoutBox type
- Old layout result type
- **Action**: Keep (still used by layoutStyled, which is used internally)

### 4. Program.fs
- Uses old path (Element → layoutStyled → paint)
- **Action**: Keep as legacy demo OR convert to mutable path

## What to Keep

✓ **Dom.Element type** - Still needed:
  - IncrementalLayout converts MutableDom → Element for cascade
  - `toShallowElement` function in IncrementalLayout.fs

✓ **Layout.layoutStyled** - Still needed:
  - Used by IncrementalLayout internally
  - Takes StyledNode, returns LayoutBox

✓ **Layout.layoutText** - Still needed:
  - Used by IncrementalLayout for text nodes

✓ **DamageTracker** - New paint path
  - `paintClipped` - primary paint function
  - `diffLayouts` - damage tracking

## Recommended Action

### Option A: Aggressive Cleanup
```bash
# Remove old layout function
- Delete Layout.layout (line 279+)
- Delete test-simple-layout.fsx

# Remove old paint
- Delete Paint.paintBox
- Delete Paint.paint
- Update test-simple-layout2.fsx, test-borders.fsx to use DamageTracker

# Update Program.fs
- Convert to use MutableDom path
```

### Option B: Conservative (Mark Legacy)
```bash
# Rename old tests
mv test-simple-layout.fsx test-simple-layout.LEGACY.fsx
mv test-borders.fsx test-borders.LEGACY.fsx

# Add comment to Layout.layout
// LEGACY: Use IncrementalLayout.layoutIncremental instead

# Keep Program.fs as-is (works as legacy demo)
```

## What Actually Matters

The **new mutable browser** path is:
1. MutableDom.fs ✓
2. IncrementalLayout.fs ✓
3. DamageTracker.fs ✓
4. CanvasBackend.fs ✓ / SkiaBackend.fs ✓

Everything else is legacy scaffolding from the prototype phase.

## My Recommendation

**Option B (Conservative)**: Keep the old code but mark it clearly as legacy. This preserves the development history and lets people see the evolution. The new path is clearly superior and that's what all new code uses.

Add to README:
```markdown
## Architecture Evolution

### Legacy Path (Prototype)
- `Element` (immutable tree)
- `Layout.layout` (full tree layout)
- `Paint.paint` (full tree paint)
Used by: Program.fs, old test scripts

### Current Path (Production)
- `MutableDom` (mutable with dirty tracking)
- `IncrementalLayout` (cached layout by NodeId)
- `DamageTracker` (clipped painting)
Used by: test-mutable-browser.fsx, BrowserApp.fs, test-simple-render.fsx
```
