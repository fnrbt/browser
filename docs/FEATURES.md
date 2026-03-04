# Browser Engine Feature Index

This document tracks the completion status of HTML/CSS features in the browser engine.

**Legend:**
- ✅ Implemented and working
- 🔶 Partially implemented
- 📝 Parsed but not functional
- ❌ Not supported

---

## HTML Elements

### Block Elements
| Element | Status | Notes |
|---------|--------|-------|
| `<div>` | ✅ | Container element |
| `<p>` | ✅ | Paragraph |
| `<h1>`-`<h6>` | ✅ | Headings |
| `<ul>` | ✅ | Unordered list with bullet markers |
| `<ol>` | ✅ | Ordered list with number markers |
| `<li>` | ✅ | List item |
| `<header>` | ✅ | Semantic header |
| `<footer>` | ✅ | Semantic footer |
| `<article>` | ✅ | Semantic article |
| `<section>` | ✅ | Semantic section |
| `<table>` | 🔶 | Basic table layout |
| `<thead>`, `<tbody>`, `<tfoot>` | 🔶 | Table sections |
| `<tr>` | 🔶 | Table row |
| `<td>`, `<th>` | 🔶 | Table cells |
| `<caption>` | 📝 | Parsed, basic support |
| `<colgroup>`, `<col>` | 📝 | Parsed, not styled |

### Inline Elements
| Element | Status | Notes |
|---------|--------|-------|
| `<span>` | ✅ | Inline container |
| `<a>` | ✅ | Anchor (no navigation) |
| `<img>` | ✅ | Images with loading |
| `<br>` | ✅ | Line break |
| `<hr>` | ✅ | Horizontal rule with border styling |
| `<input>` | ✅ | Text, checkbox, radio, submit, button, search, email, url, tel, number |
| `<button>` | ✅ | Button element with click handling |
| `<select>` | ✅ | Dropdown cycling through options |
| `<textarea>` | ✅ | Multi-line text input |
| `<label>` | ✅ | Click forwarding via `for` attribute |
| `<form>` | ✅ | Submit and reset with FormData |

### Void Elements
| Element | Status | Notes |
|---------|--------|-------|
| `<img>` | ✅ | Self-closing |
| `<br>` | ✅ | Self-closing |
| `<hr>` | ✅ | Self-closing, renders border |
| `<input>` | ✅ | Self-closing, interactive |
| `<meta>` | 📝 | Parsed, ignored |
| `<link>` | 📝 | Parsed, ignored |

---

## CSS Selectors

| Selector | Status | Example |
|----------|--------|---------|
| Element | ✅ | `div`, `p`, `span` |
| Class | ✅ | `.classname` |
| ID | ✅ | `#idname` |
| Universal | ✅ | `*` |
| `:hover` | ✅ | `.button:hover` |
| `:focus` | ✅ | `input:focus` |
| `:active` | ✅ | `.button:active` |
| `:first-child` | ✅ | First child of parent |
| `:last-child` | ✅ | Last child of parent |
| `:nth-child()` | ✅ | `nth-child(n)`, `odd`, `even`, `2n+1` |
| `:not()` | ✅ | Negation pseudo-class: `:not(.class)`, `:not(#id)`, `:not(element)` |
| `:empty` | ✅ | Matches elements with no children |
| `:nth-last-child()` | ✅ | `nth-last-child(n)`, `odd`, `even`, `2n+1` - from end |
| `:nth-of-type()` | ✅ | `nth-of-type(n)` - among same-tag siblings |
| `:nth-last-of-type()` | ✅ | `nth-last-of-type(n)` - same-tag from end |
| `:first-of-type` | ✅ | First element of its tag type |
| `:last-of-type` | ✅ | Last element of its tag type |
| `:only-child` | ✅ | Element is the only child of parent |
| `:only-of-type` | ✅ | Element is the only sibling of its tag type |
| `:root` | ✅ | Matches the root element (html) |
| `:focus-within` | ✅ | Matches element when it or any descendant has focus |
| `:link` | ✅ | Matches unvisited anchor elements |
| `:visited` | ✅ | Matches visited links (always false - no history tracking) |
| `:is()` | ✅ | Selector list matching: `:is(h1, h2, h3)` |
| `:where()` | ✅ | Like `:is()` but with zero specificity |
| `:lang()` | ✅ | Matches elements with specific language: `:lang(en)`, `:lang(en-US)` |
| `:enabled` | ✅ | Matches enabled form elements |
| `:disabled` | ✅ | Matches disabled form elements |
| `:placeholder-shown` | ✅ | Matches inputs with visible placeholder |
| `:read-only` | ✅ | Matches read-only or disabled inputs |
| `:read-write` | ✅ | Matches editable inputs |
| `:required` | ✅ | Matches inputs with required attribute |
| `:optional` | ✅ | Matches inputs without required attribute |
| `:scope` | ✅ | Matches the scoping root element |
| `:any-link` | ✅ | Matches any anchor with href attribute |
| `:checked` | ✅ | Matches checked checkboxes and radio buttons |
| `:target` | ✅ | Matches element with ID matching URL fragment (always false) |
| `:indeterminate` | ✅ | Matches indeterminate checkboxes/radios/progress elements |
| `:focus-visible` | ✅ | Matches focused elements when focus indicator should be visible |
| `::before` | ✅ | Generates layout boxes with string content, attr(), open/close quotes |
| `::after` | ✅ | Generates layout boxes with string content, attr(), open/close quotes |
| Descendant (` `) | ✅ | `div p` matches nested elements |
| Child (`>`) | ✅ | `div > p` matches direct children |
| Adjacent (`+`) | ✅ | `h1 + p` matches next sibling |
| Sibling (`~`) | ✅ | `h1 ~ p` matches following siblings |
| Attribute `[attr]` | ✅ | Has attribute |
| Attribute `[attr=val]` | ✅ | Exact match |
| Attribute `[attr^=val]` | ✅ | Starts with |
| Attribute `[attr$=val]` | ✅ | Ends with |
| Attribute `[attr*=val]` | ✅ | Contains |
| Attribute `[attr\|=val]` | ✅ | Dash match (lang attribute) |

---

## CSS Properties

### Display & Layout

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `display` | ✅ | `block`, `inline`, `inline-block`, `flex`, `grid`, `table`, `table-row`, `table-cell`, `none` |
| `position` | ✅ | `static`, `relative`, `absolute`, `fixed`, `sticky` (sticks to viewport edge during scroll) |
| `top`, `right`, `bottom`, `left` | ✅ | Length values |
| `inset` | ✅ | Shorthand for top/right/bottom/left |
| `z-index` | ✅ | Integer values |
| `float` | ✅ | `none`, `left`, `right` |
| `clear` | ✅ | `none`, `left`, `right`, `both` |
| `visibility` | ✅ | `visible`, `hidden`, `collapse` |

### Box Model

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `width`, `height` | ✅ | `px`, `em`, `%`, `auto` |
| `min-width`, `max-width` | ✅ | Length values |
| `min-height`, `max-height` | ✅ | Length values |
| `padding` | ✅ | 1-4 values shorthand |
| `padding-*` | ✅ | Per-side padding |
| `margin` | ✅ | 1-4 values shorthand |
| `margin-*` | ✅ | Per-side margin |
| `box-sizing` | ✅ | `content-box`, `border-box` |
| `overflow` | ✅ | `visible`, `hidden`, `scroll`, `auto` |
| `overflow-x`, `overflow-y` | ✅ | Same as overflow |

### Borders

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `border` | ✅ | Shorthand: width style color |
| `border-width` | ✅ | Length values |
| `border-*-width` | ✅ | Per-side widths |
| `border-style` | ✅ | `solid`, `dashed`, `dotted`, `double`, `none` |
| `border-*-style` | ✅ | Per-side styles |
| `border-color` | ✅ | Color values |
| `border-*-color` | ✅ | Per-side colors |
| `border-radius` | ✅ | Single value for all corners |
| `border-top-left-radius` | ✅ | Per-corner radius |
| `border-top-right-radius` | ✅ | Per-corner radius |
| `border-bottom-left-radius` | ✅ | Per-corner radius |
| `border-bottom-right-radius` | ✅ | Per-corner radius |

### Flexbox (Container)

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `flex-direction` | ✅ | `row`, `column`, `row-reverse`, `column-reverse` |
| `flex-wrap` | ✅ | `nowrap`, `wrap`, `wrap-reverse` |
| `justify-content` | ✅ | `flex-start`, `flex-end`, `center`, `space-between`, `space-around`, `space-evenly` |
| `align-items` | ✅ | `flex-start`, `flex-end`, `center`, `stretch`, `baseline` |
| `align-content` | ✅ | `flex-start`, `flex-end`, `center`, `space-between`, `space-around`, `stretch` |
| `gap` | ✅ | Length values (shorthand for row-gap/column-gap) |
| `row-gap` | ✅ | Length values |
| `column-gap` | ✅ | Length values |
| `place-items` | ✅ | Shorthand for align-items and justify-items |
| `place-content` | ✅ | Shorthand for align-content and justify-content |

### Flexbox (Item)

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `flex` | ✅ | Shorthand for flex-grow/shrink/basis |
| `flex-grow` | ✅ | Number |
| `flex-shrink` | ✅ | Shrinks items when overflow |
| `flex-basis` | ✅ | Initial main size before grow/shrink |
| `align-self` | ✅ | Same as align-items |
| `order` | ✅ | Visual ordering of flex items |

### CSS Grid (Container)

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `grid-template-columns` | ✅ | `px`, `fr`, `%`, `auto`, `min-content`, `max-content`, `subgrid` |
| `grid-template-rows` | ✅ | Same as columns, `subgrid` (inherits parent row heights) |
| `grid-auto-flow` | ✅ | `row`, `column`, `row dense`, `column dense` |
| `grid-auto-rows` | ✅ | `auto`, `px` |
| `grid-auto-columns` | ✅ | `auto`, `px` |
| `gap` | ✅ | Length values (shorthand for row-gap/column-gap) |
| `row-gap` | ✅ | Length values |
| `column-gap` | ✅ | Length values |
| `place-items` | ✅ | Shorthand for align-items and justify-items |
| `place-content` | ✅ | Shorthand for align-content and justify-content |
| `grid-template-areas` | ✅ | Named grid areas with quoted row strings |

### CSS Grid (Item)

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `grid-column` | ✅ | `N`, `N / M`, `span N` |
| `grid-row` | ✅ | `N`, `N / M`, `span N` |
| `grid-area` | ✅ | Named area placement |

### Multi-Column Layout

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `column-count` | ✅ | Integer values |
| `column-width` | ✅ | Length values (`px`) |
| `column-gap` | ✅ | Length values |
| `columns` | ✅ | Shorthand for column-count and column-width |
| `column-rule-width` | ✅ | Length values |
| `column-rule-style` | ✅ | `solid`, `dashed`, `dotted`, `double`, `none` |
| `column-rule-color` | ✅ | Color values |
| `column-rule` | ✅ | Shorthand for rule width/style/color |

### Container Queries

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `container-type` | ✅ | `inline-size`, `size`, `normal` |
| `container-name` | ✅ | Custom identifier |
| `container` | ✅ | Shorthand: `<name> / <type>` |

### Typography

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `font-size` | ✅ | `px`, `em`, `%` |
| `font-family` | ✅ | Comma-separated fallback list |
| `font-weight` | ✅ | `normal`, `bold`, 100-900 |
| `font-style` | ✅ | `normal`, `italic`, `oblique` |
| `font` | ✅ | Shorthand: `[style] [weight] size[/line-height] family` |
| `line-height` | ✅ | Number or length |
| `letter-spacing` | ✅ | Length values |
| `word-spacing` | ✅ | Length values |
| `color` | ✅ | Hex, named, rgb |
| `text-align` | ✅ | `left`, `center`, `right`, `justify` |
| `text-align-last` | ✅ | `auto`, `left`, `center`, `right`, `justify` - alignment of last line |
| `text-decoration` | ✅ | `none`, `underline`, `line-through`, `overline` |
| `text-decoration-style` | ✅ | `solid`, `dashed`, `dotted`, `double`, `wavy` |
| `text-decoration-color` | ✅ | Color values, `currentColor` |
| `text-decoration-thickness` | ✅ | Length values |
| `text-transform` | ✅ | `none`, `uppercase`, `lowercase`, `capitalize` |
| `white-space` | ✅ | `normal`, `nowrap`, `pre`, `pre-wrap`, `pre-line` |
| `text-indent` | ✅ | First line indentation |
| `text-overflow` | ✅ | `clip`, `ellipsis` |
| `word-break` | ✅ | `normal`, `break-all`, `keep-all`, `break-word` |
| `overflow-wrap` | ✅ | `normal`, `break-word`, `anywhere` |
| `word-wrap` | ✅ | Legacy alias for `overflow-wrap` |
| `tab-size` | ✅ | Number of spaces for tab character |
| `hyphens` | ✅ | `none`, `manual`, `auto` |
| `orphans` | ✅ | Minimum lines at bottom of page |
| `widows` | ✅ | Minimum lines at top of page |
| `quotes` | ✅ | Custom quote characters |

### Background

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `background-color` | ✅ | Color values |
| `background-image` | ✅ | `url()`, gradients |
| `background-size` | ✅ | `cover`, `contain`, `auto`, `WxH` |
| `background-position` | ✅ | `X% Y%`, keywords |
| `background-repeat` | ✅ | `repeat`, `repeat-x`, `repeat-y`, `no-repeat` |
| `background` | ✅ | Shorthand (color or gradient) |
| `background-attachment` | ✅ | `scroll`, `fixed`, `local` |
| `background-clip` | ✅ | `border-box`, `padding-box`, `content-box` |

### Gradients

| Type | Status | Notes |
|------|--------|-------|
| `linear-gradient()` | ✅ | Directions, color stops with positions |
| `radial-gradient()` | ✅ | Color stops (centered, circular) |
| `conic-gradient()` | ✅ | `from <angle>`, `at <position>`, color stops |
| `repeating-linear-gradient()` | ✅ | Repeating linear gradients |
| `repeating-radial-gradient()` | ✅ | Repeating radial gradients |
| `repeating-conic-gradient()` | ✅ | Repeating conic gradients |

### Visual Effects

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `opacity` | ✅ | 0.0-1.0 |
| `box-shadow` | ✅ | offset-x, offset-y, blur, spread, color, inset, multiple shadows |
| `text-shadow` | ✅ | offset-x, offset-y, blur, color, multiple shadows |
| `outline` | ✅ | Shorthand: width style color |
| `outline-width` | ✅ | Length values |
| `outline-style` | ✅ | `none`, `solid`, `dashed`, `dotted`, `double` |
| `outline-color` | ✅ | Color values, `currentColor` |
| `outline-offset` | ✅ | Distance from border edge |
| `filter` | ✅ | `grayscale()`, `sepia()`, `brightness()`, `contrast()`, `saturate()`, `invert()`, `opacity()`, `blur()`, `hue-rotate()` |
| `backdrop-filter` | 📝 | Parsed, no rendering effect |
| `mix-blend-mode` | 📝 | Parsed, no rendering effect |

### Transforms

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `transform` | ✅ | `translate()`, `rotate()`, `scale()`, `skew()`, `matrix()`, `translate3d()`, `scale3d()`, `translateX/Y()`, `scaleX/Y()`, `rotateX/Y/Z()`, `perspective()` |
| `transform-origin` | ✅ | `X% Y%` |
| `backface-visibility` | ✅ | `visible`, `hidden` |
| `will-change` | ✅ | Performance optimization hint |
| `transform-style` | ❌ | Not supported |
| `perspective` | 📝 | Parsed as transform function, 2D fallback (no-op) |

### Transitions & Animations

| Property | Status | Notes |
|----------|--------|-------|
| `transition` | ✅ | Parsed and executed; interpolation for opacity, color, background-color, width, height, min/max-width/height, margin, padding, font-size, border-radius (all corners), border-color, border-width, top/right/bottom/left, transform, letter-spacing, word-spacing, line-height, outline-width/offset/color, flex-grow/shrink, gap/row-gap/column-gap; triggered by hover and JS DOM mutations |
| `transition-*` | ✅ | Parsed and executed with per-property duration, delay, timing |
| `animation` | ✅ | Shorthand parsed and executed with keyframe interpolation; supports infinite/finite iteration, direction, fill-mode |
| `animation-*` | ✅ | All longhands (name, duration, timing, delay, iteration-count, direction, fill-mode, play-state) parsed and active |
| `@keyframes` | ✅ | Parsed and executed; keyframe styles resolved via cascade |

### Table

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `border-collapse` | ✅ | `separate`, `collapse` - collapses adjacent borders visually |
| `border-spacing` | 📝 | Parsed |
| `table-layout` | 📝 | Parsed |
| `vertical-align` | ✅ | `top`, `middle`, `bottom` in grid cells |
| `caption-side` | 📝 | Parsed |

### List Styles

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `list-style-type` | ✅ | `disc`, `circle`, `square`, `decimal`, `decimal-leading-zero`, `lower-alpha`, `upper-alpha`, `lower-roman`, `upper-roman`, `none` |
| `list-style-position` | ✅ | `inside`, `outside` |
| `list-style` | ✅ | Shorthand: `type position` (e.g., `square inside`) |

### User Interface

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `cursor` | ✅ | `auto`, `default`, `pointer`, `text`, `move`, `crosshair`, `wait`, `help`, etc. |
| `resize` | ✅ | `none`, `both`, `horizontal`, `vertical` |
| `user-select` | ✅ | `auto`, `text`, `none`, `all` |
| `caret-color` | ✅ | Color values for text input cursor |
| `accent-color` | ✅ | Color for form control accents |
| `touch-action` | ✅ | `auto`, `none`, `pan-x`, `pan-y`, `manipulation` |
| `scroll-behavior` | ✅ | `auto`, `smooth` |
| `overscroll-behavior` | ✅ | `auto`, `contain`, `none` |
| `content-visibility` | ✅ | `visible`, `auto`, `hidden` |
| `pointer-events` | ✅ | `auto`, `none` |
| `appearance` | ✅ | `none`, `auto` (form control styling reset) |
| `color-scheme` | ✅ | `light`, `dark`, `normal` |

### Writing & Direction

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `direction` | ✅ | `ltr`, `rtl` |
| `writing-mode` | ✅ | `horizontal-tb`, `vertical-rl`, `vertical-lr` |
| `text-orientation` | ✅ | `mixed`, `upright`, `sideways` |
| `unicode-bidi` | ✅ | `normal`, `embed`, `isolate`, `bidi-override`, `isolate-override`, `plaintext` |
| `isolation` | ✅ | `auto`, `isolate` |

### Images & Replaced Elements

| Property | Status | Supported Values |
|----------|--------|-----------------|
| `object-fit` | ✅ | `fill`, `contain`, `cover`, `none`, `scale-down` |
| `object-position` | ✅ | `center`, `top`, `bottom`, `left`, `right`, percentages |
| `aspect-ratio` | ✅ | `auto`, ratio (`16/9`), single number (`1.5`) |

---

## CSS At-Rules

| Rule | Status | Notes |
|------|--------|-------|
| `@media` | ✅ | min/max-width/height, orientation, prefers-*, hover/pointer, `not` operator, `print`/`screen`/`all` types, comma-separated OR, em/rem units |
| `@keyframes` | ✅ | Parsed and executed; keyframe styles resolved via cascade |
| `@font-face` | ✅ | Parsed, web fonts fetched and registered via fontconfig |
| `@import` | ✅ | Fetches external CSS, resolves relative URLs, prepends rules |
| `@supports` | ✅ | Parsed and evaluated; checks known properties, `not`, `and`, `or` combinators |
| `@page` | 📝 | Parsed, not used |
| `@layer` | ✅ | Parsed, rules included at source position |
| `@container` | ✅ | Evaluated against ancestor containers; inline-size + size types; named containers; min/max width/height |
| `@property` | 📝 | Parsed, not used |
| `@scope` | 📝 | Parsed, not evaluated |

---

## CSS Values & Units

### Length Units

| Unit | Status | Notes |
|------|--------|-------|
| `px` | ✅ | Pixels |
| `em` | ✅ | Relative to font-size |
| `%` | ✅ | Percentage |
| `fr` | ✅ | Grid fractional unit |
| `rem` | ✅ | Relative to root font-size |
| `vw`, `vh` | ✅ | Viewport width/height |
| `vmin`, `vmax` | ✅ | Min/max of vw/vh |
| `ch`, `ex` | ✅ | Character and x-height units (approximated) |

### CSS Functions

| Function | Status | Notes |
|----------|--------|-------|
| `calc()` | ✅ | Supports `+`, `-`, `*`, `/` with mixed units |
| `min()` | ✅ | Returns minimum of multiple values |
| `max()` | ✅ | Returns maximum of multiple values |
| `clamp()` | ✅ | Clamps value between min and max: `clamp(min, val, max)` |
| `var()` | ✅ | Custom properties with fallbacks, inheritance, recursive resolution |

### Color Formats

| Format | Status | Example |
|--------|--------|---------|
| 3-digit hex | ✅ | `#RGB` |
| 6-digit hex | ✅ | `#RRGGBB` |
| 8-digit hex | ✅ | `#RRGGBBAA` |
| Named colors | ✅ | All 147 CSS named colors |
| `rgb()` | ✅ | Both comma and space syntax |
| `rgba()` | ✅ | Both comma and space syntax, `/ alpha` |
| `hsl()` | ✅ | Both comma and space syntax |
| `hsla()` | ✅ | Both comma and space syntax, `/ alpha` |
| `currentColor` | ✅ | Uses element's computed `color` value |

### Named Colors Supported
All 147 CSS named colors including `aliceblue`, `antiquewhite`, `aqua`, `aquamarine`, ..., `yellowgreen`. Full list at [MDN CSS Named Colors](https://developer.mozilla.org/en-US/docs/Web/CSS/named-color).

---

## Layout Modes

| Mode | Status | Notes |
|------|--------|-------|
| Block | ✅ | Vertical stacking, margins |
| Inline | ✅ | Text wrapping |
| Inline-block | ✅ | Inline with block sizing |
| Flexbox | ✅ | Multi-line with wrap, align-content |
| Grid | ✅ | Explicit tracks, auto-placement |
| Table | 🔶 | Basic layout |
| Multi-column | ✅ | column-count, column-width, column-gap, column-rule, columns shorthand |

---

## Rendering Features

| Feature | Status | Notes |
|---------|--------|-------|
| Background colors | ✅ | |
| Background images | ✅ | With size/position/repeat |
| Linear gradients | ✅ | With color stops |
| Radial gradients | ✅ | Centered, circular |
| Borders (all styles) | ✅ | solid, dashed, dotted, double |
| Border radius | ✅ | Single value |
| Box shadows | ✅ | With inset, blur, spread |
| Text rendering | ✅ | |
| Text shadows | ✅ | |
| Text decorations | ✅ | underline, line-through, overline with custom style/color/thickness |
| Font weights | ✅ | normal, bold, numeric |
| Font styles | ✅ | normal, italic, oblique |
| List markers | ✅ | disc, circle, square, decimal, alpha, roman numerals |
| Opacity | ✅ | |
| Transforms | ✅ | translate, rotate, scale, skew |
| Clipping (overflow) | ✅ | |
| Scrollbars | 🔶 | Visual only, not interactive |
| Images | ✅ | |

---

## Interactive Features

| Feature | Status | Notes |
|---------|--------|-------|
| Hover detection | ✅ | Mouse tracking |
| Focus tracking | ✅ | |
| Active/click state | ✅ | |
| Scrolling | ✅ | Mouse wheel + keyboard scroll |
| Text selection | 🔶 | Caret positioning in form inputs |
| Form inputs | ✅ | Text input, checkbox, radio, select, textarea, button |
| Form disabled/readonly | ✅ | Disabled skips interaction, readonly blocks mutation |
| Tab navigation | ✅ | Tab/Shift+Tab cycles focusable form elements |
| Label click forwarding | ✅ | `<label for="id">` focuses and toggles target |
| Form submission | ✅ | FormData collection and dispatch |
| Form reset | ✅ | Clears form values to defaults |
| Links | ✅ | Click navigation with history |
| CSS-aware form rendering | ✅ | Controls respect background-color, border, border-radius, accent-color, caret-color |
| `window.scrollTo`/`scrollBy` | ✅ | Positional and options-object forms |
| `Element.scrollIntoView` | ✅ | Scrolls to element's layout position |
| `window.location` | ✅ | All fields populated from page URL (href, protocol, host, hostname, port, pathname, search, hash, origin) |
| `history.pushState`/`replaceState` | ✅ | Updates history and URL bar; relative URL resolution |
| `history.back`/`forward`/`go` | ✅ | Full history navigation from JS |
| `location.assign`/`replace`/`reload` | ✅ | JS-triggered navigation and reload |
| `window.innerWidth`/`innerHeight` | ✅ | Dynamic, reflects actual viewport dimensions |
| `requestAnimationFrame` | ✅ | Passes `performance.now()` timestamp to callback |
| `DOMParser` | ✅ | `parseFromString` returns document with querySelector, querySelectorAll, getElementById, getElementsByTagName/ClassName |
| `element.dataset` | ✅ | Proxy-based property access; camelCase ↔ data-kebab-case conversion |
| `matchMedia()` | ✅ | Real media query evaluation (width, height, screen/print, orientation, not, comma OR, em/rem units) |
| `console.log`/`warn`/`error` | ✅ | Routes to stdout/stderr with argument formatting |
| `IntersectionObserver` | ✅ | Fires callback with `isIntersecting: true` on observe (satisfies lazy-loading) |
| `ResizeObserver` | ✅ | Fires callback with initial element dimensions on observe |

---

## Backends

| Backend | Platform | Status |
|---------|----------|--------|
| SkiaBackend | .NET (Windows/macOS/Linux) | ✅ |
| CanvasBackend | Browser (Fable/JS) | ✅ |

---

## Known Limitations

1. **No blend modes rendering** - mix-blend-mode parsed but no compositing
5. **3D transforms are 2D fallback** - translate3d/scale3d parsed, perspective is no-op, rotateX/Y are no-op
6. **Multi-column is element-wise** - column-count distributes whole block children; no mid-element breaking
7. **@container size type** - `container-type: size` uses explicit CSS height for height queries; no intrinsic containment

---

## Architecture

### Layout Engine

| Feature | Status | Notes |
|---------|--------|-------|
| Incremental layout | ✅ | Caches layout by node ID, skips clean subtrees |
| Dirty tracking | ✅ | Per-node dirty flags |
| Min/max constraints | ✅ | min-width/height, max-width/height |
| Margin collapse | ✅ | Adjacent sibling margins collapse |
| Absolute positioning | ✅ | Relative to positioned ancestors |
| Fixed positioning | ✅ | Relative to viewport |
| Inline formatting | ✅ | Line boxes, baseline alignment |
| Table layout | ✅ | Auto/fixed, colspan, border-spacing |

### Style System

| Feature | Status | Notes |
|---------|--------|-------|
| Cascade specificity | ✅ | Proper (a,b,c,d) calculation |
| Inheritance | ✅ | Font, color, text properties |
| Computed values | ✅ | Unit resolution (em, rem, %, vw, vh) |
| Indexed stylesheet | ✅ | O(1) selector lookup by tag/class/id |
| Style caching | ✅ | Deduplicated Style records |
| Ancestor tracking | ✅ | Descendant/child selectors work |
| Media queries | ✅ | min/max-width/height, not, print/screen, comma OR, em/rem |

### Optimization Infrastructure

The engine includes optimization structures for better performance:

- **IndexedStylesheet** - Rules pre-indexed by tag, class, and ID for O(1) lookup
- **StyleCache** - Deduplicates identical Style records across elements (50%+ hit rate typical)
- **LayoutCache** - Reuses layout results for unchanged subtrees
- **layoutRootOptimized** - Entry point using indexed matching and style caching

Use `layoutRootOptimized` instead of `layoutRoot` to enable all optimizations.
