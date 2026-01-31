# Browser Engine - Next Feature Batch Plan (Batch 3)

## Overview

Based on FEATURES.md, here are the next features to implement, prioritized by impact and effort.

---

## Planned Features (in priority order)

### 1. `order` Property for Flexbox (Easy)
**Files:** `CssParser.fs`, `Cascade.fs`, `Style.fs`, `IncrementalLayout.fs`
**Status:** ❌ Not supported

Controls the visual order of flex items without changing DOM order.

**Approach:**
- Add `Order: int option` to Style type
- Parse `order` property (integer value)
- In flex layout, sort items by order before positioning

### 2. `flex-basis` Implementation (Easy)
**Files:** `IncrementalLayout.fs`
**Status:** 📝 Parsed, not used

Set initial main size of flex items before grow/shrink.

**Approach:**
- Already parsed in Style.fs as `FlexBasis`
- Use flex-basis instead of item's natural width/height as the starting size
- Handle `auto` (use content size) and length values

### 3. `white-space` Full Implementation (Easy)
**Files:** `TextLayout.fs`, `Paint.fs`
**Status:** 📝 Parsed as keyword

Fully implement white-space handling modes.

**Approach:**
- `normal`: Collapse whitespace, wrap lines (current default)
- `nowrap`: Collapse whitespace, no wrapping
- `pre`: Preserve whitespace, no wrapping
- `pre-wrap`: Preserve whitespace, wrap lines
- `pre-line`: Collapse whitespace except newlines, wrap lines

### 4. `text-overflow: ellipsis` (Medium)
**Files:** `CssParser.fs`, `Cascade.fs`, `Style.fs`, `Paint.fs`
**Status:** ❌ Not supported

Truncate overflowing text with "..." ellipsis.

**Approach:**
- Add `TextOverflow: TextOverflow option` to Style type
- Parse `text-overflow: clip | ellipsis`
- In text rendering, when overflow:hidden, measure and truncate with "..."
- Requires white-space: nowrap to be useful

### 5. `::before` / `::after` Content Improvement (Medium)
**Files:** `Cascade.fs`, `IncrementalLayout.fs`, `Paint.fs`
**Status:** 🔶 Parsed, limited content

Better pseudo-element content generation.

**Approach:**
- Support `content: "string"` properly
- Support `content: attr(data-foo)` to pull attribute values
- Support `content: counter(name)` for basic counters
- Generate pseudo-element boxes in layout

### 6. `position: sticky` (Medium)
**Files:** `IncrementalLayout.fs`, `Paint.fs`
**Status:** 🔶 Acts as static

Sticky positioning relative to scroll container.

**Approach:**
- Track scroll position in layout context
- When element reaches sticky threshold (top/bottom), switch behavior
- Keep element within its containing block bounds
- Note: Full implementation requires scroll tracking

---

## Implementation Order

```
1. order             [Easy]   - Quick flexbox enhancement
2. flex-basis        [Easy]   - Already parsed, just apply
3. white-space       [Easy]   - Complete text handling
4. text-overflow     [Medium] - Common truncation need
5. ::before/::after  [Medium] - Pseudo-element content
6. position: sticky  [Medium] - Complete positioning
```

---

## Files to Modify

| File | Changes |
|------|---------|
| `CssParser.fs` | text-overflow parsing |
| `Cascade.fs` | order, text-overflow, pseudo-element content |
| `Style.fs` | Order field, TextOverflow type |
| `IncrementalLayout.fs` | order sorting, flex-basis, sticky |
| `TextLayout.fs` | white-space modes |
| `Paint.fs` | text-overflow ellipsis, pseudo-element rendering |
| `FEATURES.md` | Update completion status |

---

## Testing

Each feature tested with `.fsx` script:
- `test-flex-order.fsx` - Order property
- `test-flex-basis.fsx` - Flex-basis sizing
- `test-white-space.fsx` - White-space modes
- `test-text-overflow.fsx` - Ellipsis truncation
- `test-pseudo-content.fsx` - Before/after content
- `test-sticky.fsx` - Sticky positioning

---

## Alternative Features (Lower Priority)

If time permits or for future batches:

- **`ch`/`ex` units** - Character/x-height based units
- **`conic-gradient()`** - Conical gradients
- **`repeating-linear-gradient()`** - Repeating gradients
- **Table improvements** - border-collapse, border-spacing
- **`filter`** - blur, grayscale, etc (complex, needs shader support)
- **Multi-column layout** - columns, column-count, column-gap

---

## Verification

1. Run each test script and verify PNG output
2. Build: `dotnet build Browser.fsproj`
3. Run existing tests for regressions
4. Update FEATURES.md
