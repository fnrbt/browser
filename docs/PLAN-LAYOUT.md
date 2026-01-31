# Layout Engine Gap-Fill Plan

## Priority Order (by impact × feasibility)

### Phase 1: Core Fixes (High Impact, Medium Effort) - COMPLETE

#### 1.1 Min/Max Width/Height Constraints
**Status:** COMPLETE
**Impact:** High - many layouts depend on this

- [x] In `layoutIncremental`, after computing content size:
  - Apply `min-width`/`max-width` constraints
  - Apply `min-height`/`max-height` constraints
- [ ] Handle `min-content`, `max-content`, `fit-content` keywords (not yet)
- [x] Test with flex items that have min/max constraints

#### 1.2 Margin Collapse
**Status:** COMPLETE (siblings only)
**Impact:** Medium - affects spacing between elements

- [x] Track previous sibling's bottom margin
- [x] Collapse adjacent vertical margins (take larger, not sum)
- [ ] Handle nested margin collapse (parent with no padding/border) - not yet
- [x] Don't collapse with floats, flex items, grid items

#### 1.3 Absolute/Fixed Positioning
**Status:** COMPLETE
**Impact:** High - modals, tooltips, sticky headers

- [x] Track containing block through layout recursion
- [x] For `position: absolute`: find nearest positioned ancestor
- [x] For `position: fixed`: use viewport as containing block
- [x] Handle `top`/`right`/`bottom`/`left` relative to containing block
- [ ] Remove absolutely positioned elements from normal flow (partial - positions correct but still affects siblings)

```fsharp
type ContainingBlock = {
    X: float
    Y: float
    Width: float
    Height: float
}
```

---

### Phase 2: Inline Model (Medium Impact, Higher Effort)

#### 2.1 Inline Formatting Context
**Status:** COMPLETE
**Impact:** Medium - mixed content, links, spans
**Effort:** ~100 lines

- [x] Create `InlineBox` type for inline elements
- [x] Line box construction with mixed inline content
- [x] Baseline alignment within line boxes
- [x] Handle `vertical-align` for inline elements
- [ ] Wrap inline content around floats (not yet implemented)

```fsharp
type InlineBox =
    | TextRun of text: string * style: Style * width: float * height: float * baseline: float
    | InlineElement of box: MLayoutBox * baseline: float
    | LineBreak

type LineBox = {
    Boxes: (InlineBox * float) list  // (box, xOffset) pairs
    Width: float
    Height: float
    Baseline: float
}
```

#### 2.2 Inline-Block
**Status:** COMPLETE
**Impact:** Medium - buttons, inline layouts

- [x] Layout as block internally
- [x] Participate in inline formatting context externally
- [x] Proper baseline alignment (vertical-align: top/middle/bottom/baseline)

---

### Phase 3: Table Layout (Lower Priority) - COMPLETE

#### 3.1 Table Layout Algorithm
**Status:** COMPLETE
**Impact:** Low-Medium - tables less common now

- [x] Calculate column widths based on content (auto layout)
- [x] Handle `table-layout: fixed` vs `auto`
- [x] Implement `border-collapse` (separate vs collapse)
- [x] Handle `colspan` (rowspan not yet implemented)
- [x] Distribute remaining width proportionally
- [x] Added table element support to `toShallowElement` (table, tr, td, th, thead, tbody, tfoot, etc.)

#### 3.2 Table Sections
**Status:** Partial
**Impact:** Low

- [x] Support `<thead>`, `<tbody>`, `<tfoot>` element types
- [ ] Handle ordering (tfoot at bottom even if placed early)
- [ ] Sticky table headers (with `position: sticky`)

---

### Phase 4: Remaining Gaps

#### 4.1 Table Rowspan
**Status:** COMPLETE
**Impact:** Medium - needed for complex tables
**Effort:** ~80 lines

**Current state:** Colspan works, rowspan is ignored.

**Implementation:**
1. Track cell occupancy grid (which cells are "taken" by rowspan)
2. When laying out rows, skip cells that are occupied by rowspan from above
3. Extend cell height across spanned rows

```fsharp
// In Table display case:
// 1. Build occupancy grid: Array2D<bool> for (row, col) -> occupied
let occupancy = Array2D.create maxRows maxCols false

// 2. First pass: mark occupied cells
for rowIdx, row in rows |> List.indexed do
    for colIdx, cell in row |> List.indexed do
        let rowspan = cell.attrs |> Map.tryFind "rowspan" |> Option.bind tryParseInt |> Option.defaultValue 1
        for r in rowIdx .. rowIdx + rowspan - 1 do
            for c in colIdx .. colIdx + colspan - 1 do
                occupancy.[r, c] <- true

// 3. Second pass: position cells, skip occupied slots
// 4. Calculate row heights considering rowspan contributions
```

**Files:** `IncrementalLayout.fs` (Table case ~line 815)

---

#### 4.2 Inline Float Wrapping
**Status:** COMPLETE (basic)
**Impact:** Medium - text around images

**Implemented:**
- [x] `FloatExclusion` type to track float regions
- [x] `activeFloatsAt` helper to find floats at a given Y position
- [x] `availableWidthWithFloats` to calculate available width and left offset
- [x] `buildLineBoxesWithFloats` for float-aware line building
- [x] `layoutInlineFormattingContextWithFloats` for float-aware inline layout
- [x] Mixed content branch: floats + inline text wraps correctly
- [x] Text re-measurement with float-adjusted width

**Limitations:**
- [ ] Text past float bottom doesn't expand to full width (would need line-by-line layout)
- [ ] Inline elements like `<span>` don't flow around floats (pre-measured as blocks)
- [ ] Multiple floats on same side not stacked (takes max width)

**Files:** `IncrementalLayout.fs` (lines 75-100 types, 167-283 functions, 1146-1200 mixed branch)

---

#### 4.3 Nested Margin Collapse
**Status:** COMPLETE
**Impact:** Low-Medium - affects spacing edge cases

**Implemented:**
- [x] `createsBFC` helper to check if element creates Block Formatting Context
- [x] `canCollapseTopMargin` / `canCollapseBottomMargin` helpers
- [x] First child's top margin collapses with parent when no padding/border/BFC
- [x] Last child's bottom margin collapses with parent when no padding/border/BFC
- [x] BFC detection: float, absolute/fixed, inline-block, table-cell, flex, grid, overflow != visible

**Files:** `IncrementalLayout.fs` (lines 162-188 helpers, ~line 1290 usage)

---

#### 4.4 Multi-Column Layout
**Status:** COMPLETE
**Impact:** Low - rarely used

**Implemented:**
- [x] `ColumnCount` and `ColumnWidth` properties in Style.fs
- [x] Parsing for `column-count`, `column-width` in Cascade.fs
- [x] Multi-column layout in block layout branch
- [x] Height-balanced column distribution
- [x] Respects `column-gap` (reuses existing ColumnGap property)

**Files:**
- `Style.fs` - lines 297-298 (ColumnCount, ColumnWidth)
- `Cascade.fs` - lines 1774-1787 (parsing)
- `IncrementalLayout.fs` - lines 1167-1232 (layout logic)

---

#### 4.5 Writing Modes
**Status:** COMPLETE (layout only)
**Impact:** Low - i18n only

**Implemented:**
- [x] `isVerticalWritingMode` helper function
- [x] `getLogicalDimensions` / `toPhysicalDimensions` helpers
- [x] Text dimension swap for vertical modes (width ↔ height)
- [x] `writing-mode`, `direction`, `text-orientation` inherit from parent

**Limitations:**
- [ ] Text rendering not rotated (would need Paint.fs changes)
- [ ] Block stacking not changed (blocks still stack vertically)
- [ ] Inline formatting context not fully adapted

**Files:**
- `IncrementalLayout.fs` - lines 186-204 (helpers), line 537 (text swap)
- `Cascade.fs` - lines 1093-1095 (inheritance)

---

### Performance Optimizations

#### Style Optimization Infrastructure
**Status:** COMPLETE (fully wired)
**Impact:** Medium - faster style computation for large stylesheets

- [x] IndexedStylesheet - O(1) selector lookup by tag/class/id
- [x] StyleCache - Deduplicate identical Style records
- [x] computeElementStyleIndexedCached - Indexed matching with caching
- [x] layoutRootOptimized - Entry point using optimizations
- [x] layoutIncremental accepts optional indexed/cache params
- [x] Ancestor tracking for descendant/child selectors

---

## Recommended Priority

| Feature | Impact | Status |
|---------|--------|--------|
| 4.1 Table Rowspan | Medium | ✅ COMPLETE |
| 4.2 Inline Float Wrapping | Medium | ✅ COMPLETE (basic) |
| 4.3 Nested Margin Collapse | Low | ✅ COMPLETE |
| 4.4 Multi-Column Layout | Low | ✅ COMPLETE |
| 4.5 Writing Modes | Low | ✅ COMPLETE (layout only) |

**All Phase 4 features implemented!**

---

## Implementation Order

```
Week 1: Phase 1 (Core Fixes)
  1.1 Min/Max constraints     [2 hours]
  1.2 Margin collapse         [3 hours]
  1.3 Absolute/Fixed          [4 hours]

Week 2: Phase 2 (Inline Model)
  2.1 Inline formatting       [6 hours]
  2.2 Inline-block            [2 hours]

Week 3: Phase 3 (Tables)
  3.1 Table algorithm         [8 hours]
  3.2 Table sections          [2 hours]

Future: Phase 4 as needed
```

## Testing Strategy

Each phase should have:
1. Unit test for the specific feature
2. Visual test rendering to PNG
3. Comparison with browser DevTools

Example test structure:
```
test-minmax.fsx       - Min/max constraints
test-margin-collapse.fsx - Margin collapse cases
test-absolute.fsx     - Absolute positioning
test-inline-flow.fsx  - Inline formatting
test-table-layout.fsx - Table algorithm
```

## Dependencies

```
1.1 Min/Max       → (none)
1.2 Margin        → (none)
1.3 Absolute      → (none)
2.1 Inline        → (none, but benefits from 1.1)
2.2 Inline-block  → 2.1
3.1 Table         → (none)
3.2 Table sections→ 3.1
4.1 Multi-column  → 2.1
4.2 Writing modes → 2.1
```

## Files to Modify

- `IncrementalLayout.fs` - Main layout logic (all phases)
- `TextLayout.fs` - May need updates for inline model
- `Style.fs` - Already has types, may need additions
- `BoxModel.fs` - Margin collapse helpers
