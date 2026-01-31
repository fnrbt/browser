# Layout Engine Bugs Fixed

## Session Summary

This document tracks bugs found and fixed during automated visual testing.

### 1. Flex/Grid Gap Not Applied
**Symptom:** Items in flex and grid containers touching despite `gap: 20px`
**Root Cause:** CSS `gap` shorthand expands to `row-gap` and `column-gap`, but `style.Gap` was reading from `"gap"` which no longer existed after expansion
**Fix:** Read `Gap` from `row-gap` instead (Cascade.fs line ~1652)

### 2. Inline Elements Stacking Vertically
**Symptom:** `<span>` elements displayed as block, stacking vertically instead of flowing horizontally
**Root Cause:** Default `display` value was `block` for all elements - no user-agent stylesheet
**Fix:** Added `getElementDefaultDisplay` function that returns proper defaults (span→inline, div→block, etc.)

### 3. Multi-value Padding/Margin Shorthand Not Working
**Symptom:** `padding: 10px 20px` not applied (stored as `Keyword "10px 20px"`)
**Root Cause:** `expandShorthand` for padding/margin just copied the same value to all sides without parsing multi-value syntax
**Fix:** Parse the keyword value and extract individual lengths for 1/2/3/4 value shorthand

### 4. Flex Items Taking Equal Width
**Symptom:** Flex items divided container equally instead of sizing to content
**Root Cause:** Children laid out with availWidth=100000, then block elements expanded to fill that
**Fix:** Treat availWidth > 50000 as "shrink-to-fit" mode - use content width instead

### 5. Nested Flex Containers Huge Width
**Symptom:** Inner flex containers getting width=100000, pushing siblings off-screen
**Root Cause:** `containerMainSize` used childAvailWidth (100000) for final size calculation
**Fix:** Calculate actual content size from positioned items when in shrink-to-fit mode

### 6. Justify-content Broken in Shrink-to-fit Mode
**Symptom:** Items overlapping or positioned off-screen with justify-content
**Root Cause:** `lineFreeSpace = containerMainSize - lineMainSize` gave huge value when containerMainSize=100000
**Fix:** Set lineFreeSpace=0 in shrink-to-fit mode (container shrinks to content, no free space)

### 7. Flex-wrap Not Working
**Symptom:** Items overflow instead of wrapping to next line
**Root Cause:** `containerMainSize` always used childAvailWidth even when container had explicit width
**Fix:** Use `ownWidth` for containerMainSize when container has explicit width

### 8. Justify-content Not Working on Fixed-width Containers
**Symptom:** Items at flex-start position despite `justify-content: center`
**Root Cause:** Same as #7 - containerMainSize was 100000 instead of actual container width
**Fix:** Same fix as #7

### 9. Absolute Positioning Not Shrinking to Content
**Symptom:** Elements with `position: absolute; right: 10px` taking full container width and positioned incorrectly (negative x)
**Root Cause:** Absolutely positioned elements were treated as regular blocks, expanding to fill available width
**Fix:** Check for `position: absolute/fixed` in width calculation, force shrink-to-fit mode for out-of-flow elements (IncrementalLayout.fs)

### 10. Compound Class Selectors Not Matching
**Symptom:** `.btn.primary { background: blue }` not applied to elements with `class="btn primary"`
**Root Cause:** CSS parser didn't handle compound selectors - after parsing `.btn`, it didn't look for additional `.class` parts
**Fix:** Added `Compound` selector type to CssParser.fs, updated parseSimpleSelector to accumulate multiple classes/IDs, added matching logic in Cascade.fs

### 11. Percentage Widths Not Working
**Symptom:** `width: 50%` elements taking full width instead of 50% of parent
**Root Cause:** Styles computed without `ContainingWidth` set in Units.Context, so percentage resolution failed
**Fix:** Set `ctx.ContainingWidth = Some availWidth` before computing element styles in layoutIncremental

### 12. Flex Column Height Huge (10000+)
**Symptom:** Flex containers with `flex-direction: column` getting height=10020
**Root Cause:** `containerMainSize` defaulted to 10000.0 for columns without explicit height, which didn't trigger shrink-to-fit mode (>50000)
**Fix:** Use 100000.0 for column containers without explicit height, consistent with row behavior

### 13. Align-items Center Not Working
**Symptom:** `align-items: center` not centering items vertically in fixed-height flex container
**Root Cause:** `lineCrossSize` was calculated as max item height, not container cross size. With `align-content: stretch` (default), lines should expand to fill container
**Fix:** Distribute extra cross space to lines when `align-content: stretch`, allowing `align-items` to center within the stretched line

### 14. Margin Auto Centering
**Symptom:** `margin: 0 auto` didn't center block elements
**Root Cause (multi-part):**
1. CSS tokenizer joined "0 auto" into "0auto" (spaces removed after numbers for units)
2. `parseValue` treated "0 auto" as `Length (0.0, "auto")` instead of `Keyword "0 auto"`
3. BoxModel had no way to store whether margins were "auto"
**Fix:**
1. Updated `parseValueTokens` to preserve spaces before keywords like "auto", "none", etc.
2. Added `s.Contains(" ")` check in `parseValue` to keep multi-value strings as keywords
3. Added `MarginLeftAuto` and `MarginRightAuto` fields to BoxModel
4. Added centering logic in block layout when both horizontal margins are auto

## Remaining Known Issues

### Input Elements
- Input, button, textarea elements render as 0x0
- Need default intrinsic sizes

### Margin Collapsing
- Adjacent vertical margins don't collapse as per CSS spec
- First/last child margins should collapse with parent

## Test Files
- `test-debug-visual.fsx` - Main visual test suite (8 tests)
- `test-debug-more.fsx` - Additional tests (8 tests)
- `test-debug-edge-cases.fsx` - Edge case tests (12 tests)
- `test-debug-advanced.fsx` - Advanced feature tests (12 tests)
- `test-comprehensive.fsx` - Comprehensive CSS tests (17 tests)
- `test-acid1.fsx` - Acid1-style box model test
- Output images: `debug-*.png`, `debug-edge-*.png`, `debug-adv-*.png`, `test-comp-*.png`
