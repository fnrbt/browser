# Next CSS/HTML Features Implementation Plan

## Already Implemented ✓

Great news! Many advanced features are already implemented in the codebase:

- **Box Shadows** - `box-shadow` with blur, spread, offset, inset, multiple shadows
- **Text Shadows** - `text-shadow` with blur, offset
- **Opacity** - `opacity` property for transparency
- **CSS Transforms** - `transform: rotate() scale() translate() skew()`
- **Background Properties** - `background-size: cover/contain`, `background-position`, `background-repeat`
- **Overflow Clipping** - `overflow: hidden/scroll/auto` with clipping regions
- **Text Decoration** - `text-decoration: underline` (partial)
- **Border Radius** - Rounded corners on boxes
- **Flexbox** - Complete flexbox layout (direction, wrap, justify, align)
- **Tables** - Full table support with colspan, rowspan, border-collapse, spacing, column groups

## Not Yet Implemented - Prioritized List

### Tier 1: Typography & Text Layout (Easy, High Impact)

**Effort: 3-4 hours | Impact: Very High**

1. **Text Alignment** - `text-align: left | center | right | justify`
   - Already parsed in Cascade.fs
   - Need to implement in Paint.fs for text positioning
   - Affects horizontal positioning of text within boxes

2. **Font Weight & Style** - `font-weight: bold | normal | 100-900`, `font-style: italic | oblique`
   - Already parsed in Cascade.fs
   - Need to pass to SkiaBackend font creation
   - SKTypeface.FromFamilyName accepts SKFontStyle parameter

3. **Line Height** - `line-height: 1.5 | 20px`
   - Already parsed in Cascade.fs
   - Need to use in text layout vertical spacing
   - Affects multi-line text and inline element alignment

4. **Text Transform** - `text-transform: uppercase | lowercase | capitalize`
   - Already parsed in Cascade.fs
   - Simple string transformation before drawing text
   - Apply in Paint.fs before FillText

5. **Letter Spacing & Word Spacing** - `letter-spacing`, `word-spacing`
   - Already parsed in Cascade.fs
   - SkiaSharp supports this via SKPaint.TextScaleX and custom glyph positioning
   - Moderate complexity for proper implementation

**Implementation Plan:**
- Start with text-align (simplest - just adjust X position)
- Add font-weight/font-style (SKFontStyle in backend)
- Implement line-height (affects text box height calculation)
- Add text-transform (string manipulation)
- Polish with letter/word spacing if time permits

---

### Tier 2: CSS Positioning & Stacking (Medium, High Impact)

**Effort: 6-8 hours | Impact: High**

1. **CSS Positioning** - `position: relative | absolute | fixed | sticky`
   - Types defined, parsed in Cascade.fs
   - Need separate positioning pass in Layout.fs
   - Relative: offset from normal position
   - Absolute: positioned relative to nearest positioned ancestor
   - Fixed: positioned relative to viewport
   - Sticky: hybrid relative/fixed (complex)

2. **Z-Index & Stacking Context** - `z-index: 0 | 100 | -1`
   - Already parsed in Cascade.fs
   - Need to sort elements by z-index before painting
   - Create stacking contexts for positioned elements
   - Paint order: background → negative z-index → normal flow → positive z-index

**Implementation Plan:**
- Phase 1: Implement relative positioning (simplest - just offset)
- Phase 2: Implement absolute positioning (find containing block, position from edges)
- Phase 3: Implement fixed positioning (position relative to viewport)
- Phase 4: Implement z-index sorting in Paint.fs (sort boxes before painting)
- Skip sticky for now (most complex)

**Key Challenges:**
- Absolute elements removed from normal flow (don't affect parent size)
- Need to track positioned ancestors for containment
- Z-index creates stacking contexts (nested stacking)

---

### Tier 3: List Styling (Easy, Medium Impact)

**Effort: 2-3 hours | Impact: Medium**

1. **List Style Type** - `list-style-type: disc | circle | square | decimal | none`
   - Need to add to Style.fs
   - Parse in Cascade.fs
   - Render bullets/numbers in Paint.fs before `<li>` content
   - Position bullets in left margin

2. **List Style Position** - `list-style-position: inside | outside`
   - Controls whether bullet is inside or outside content box
   - Default is outside (in margin)

**Implementation Plan:**
- Add ListStyleType and ListStylePosition to Style.fs
- Parse in Cascade.fs
- In Paint.fs, detect `<li>` elements and draw markers
- Use FillCircle for disc, StrokeCircle for circle, FillRect for square
- Use FillText for numbers (track counter in list context)

---

### Tier 4: Form Elements (Medium, High Impact for Demos)

**Effort: 8-10 hours | Impact: High for interactivity**

1. **Basic Form Elements** - `<input>`, `<button>`, `<textarea>`, `<select>`
   - Add to Dom.fs
   - Parse in HtmlParser.fs
   - Render with basic styling in Paint.fs
   - Input: text box with border, padding, background
   - Button: styled box with text, :hover/:active states
   - Textarea: multi-line input box
   - Select: dropdown (complex, may defer)

2. **Input Types** - `type="text | password | email | number | checkbox | radio"`
   - Different rendering for each type
   - Checkbox: small box with checkmark when checked
   - Radio: circle with dot when selected
   - Password: render text as dots

3. **Form States** - `:focus`, `:disabled`, `:checked`
   - Already have :focus pseudo-class support
   - Need to add :disabled and :checked
   - Different styling for each state

**Implementation Plan:**
- Phase 1: Add `<input type="text">` and `<button>` elements
- Phase 2: Basic rendering with borders and backgrounds
- Phase 3: Add :focus state styling
- Phase 4: Add checkbox and radio inputs
- Phase 5: Add textarea (multi-line)
- Defer: Select dropdown (complex UI)

**Note:** This is rendering-only. Actual interactivity (typing, clicking) requires event handling integration.

---

### Tier 5: CSS Transitions (Hard, Very High Visual Impact)

**Effort: 10-15 hours | Impact: Very High (wow factor)**

1. **Transition Property** - `transition: property duration timing-function delay`
   - Already parsed in Cascade.fs (Transition type exists)
   - Need animation frame loop
   - Interpolate property values over time
   - Support timing functions: linear, ease, ease-in, ease-out, cubic-bezier

2. **Transitionable Properties**
   - Start with: opacity, background-color, transform, width, height
   - Each property needs interpolation logic
   - Color interpolation: RGB space
   - Transform interpolation: matrix decomposition
   - Numeric interpolation: simple lerp

3. **Animation Engine**
   - Track active transitions per element
   - Update on requestAnimationFrame
   - Calculate progress (0.0 to 1.0)
   - Apply easing function
   - Interpolate values
   - Trigger re-layout/re-paint

**Implementation Plan:**
- Phase 1: Create Animation.fs module with timing/easing
- Phase 2: Track transition declarations on elements
- Phase 3: Detect property changes that trigger transitions
- Phase 4: Start transition (store start/end values, start time)
- Phase 5: Animation loop (update values, invalidate layout)
- Phase 6: Render transitioning values

**Key Challenges:**
- Requires integration with event system (property changes trigger transitions)
- Needs frame loop for continuous updates
- Some properties require re-layout (width, height), others just re-paint (opacity, color)
- Matrix interpolation for transforms is complex

---

### Tier 6: Advanced Features (For Later)

These are lower priority but still valuable:

1. **Float & Clear** - `float: left | right`, `clear: both | left | right`
   - Classic layout for text wrapping around images
   - Complex to implement correctly (requires special flow)

2. **Pseudo-elements** - `::before`, `::after`
   - Insert generated content
   - Useful for icons, decorations
   - Requires extending DOM with synthetic nodes

3. **More Text Decorations** - `line-through`, `overline`, double underline
   - Already have underline, add others
   - Simple line drawing in Paint.fs

4. **Vertical Align** - `vertical-align: top | middle | bottom | baseline`
   - For table cells and inline elements
   - Table cells: already have type defined, need to implement
   - Inline: affects baseline alignment (complex)

5. **Cursor** - `cursor: pointer | default | text | help`
   - Visual feedback for interactivity
   - Requires backend cursor change support

6. **Border Styles** - `border-style: dashed | dotted | double | groove | ridge`
   - Already have solid, add decorative styles
   - DrawLine supports dashed/dotted, need to wire up

---

## Recommended Implementation Order

### Sprint 1: Typography Fundamentals (3-4 hours)
1. Text alignment (1h)
2. Font weight & style (1h)
3. Line height (1h)
4. Text transform (0.5h)

**Output:** Much better text rendering, professional-looking typography

---

### Sprint 2: Positioning & Stacking (6-8 hours)
1. Relative positioning (2h)
2. Absolute positioning (3h)
3. Fixed positioning (1h)
4. Z-index sorting (2h)

**Output:** Enable modals, overlays, tooltips, fixed headers

---

### Sprint 3: Lists & Polish (2-3 hours)
1. List markers (disc, circle, square) (1.5h)
2. Numbered lists (1h)
3. List style position (0.5h)

**Output:** Proper list rendering, better document structure

---

### Sprint 4: Form Elements (8-10 hours)
1. Input text & button DOM/parsing (2h)
2. Basic rendering (2h)
3. Focus states (1h)
4. Checkbox & radio (3h)
5. Textarea (2h)

**Output:** Interactive-looking forms, better demos

---

### Sprint 5: Animations (10-15 hours) [OPTIONAL - High Complexity]
1. Animation engine (3h)
2. Transition tracking (2h)
3. Property interpolation (4h)
4. Frame loop integration (3h)
5. Testing & polish (3h)

**Output:** Smooth animations, professional feel

---

## Testing Strategy

For each feature:
1. Create `test-[feature].fsx` script with visual examples
2. Generate PNG output to verify rendering
3. Test edge cases (e.g., nested positioning, conflicting styles)
4. Create comprehensive demo combining multiple features

---

## Priority Recommendation

**Start with Sprint 1 (Typography)** - Low hanging fruit, high impact, builds on existing infrastructure.

Then **Sprint 2 (Positioning)** - Unlocks many UI patterns (modals, sticky headers, overlays).

Then **Sprint 3 (Lists)** - Quick polish for document rendering.

**Sprint 4 (Forms)** if you want interactivity, **Sprint 5 (Animations)** for wow factor.

---

## Notes

- Many visual effects are already implemented (shadows, opacity, transforms, backgrounds)
- The toy browser has a solid foundation for advanced CSS
- Focus on features that make demos look professional
- Forms + positioning + animations = very impressive demo capability
