# HTML/CSS Spec-Compliance Tracker

Audit date: 2026-06-23. Read-only comparison of the engine against downloaded W3C/WHATWG
specs (HTML parsing/rendering/semantics; CSS Syntax-3, Selectors-4, Cascade-5, CSS2.1,
Display-3, Flexbox-1, Box-3, Sizing-3, Backgrounds-3, Text-3, Color-4, Values-4,
Position-3, Fonts-4, Tables-3, Overflow-3, Writing-Modes-4, Inline-3).

No code was changed by the audit. All `file:line` refs are under `engine/` unless noted.
Severity: **High** = breaks common real pages · **Med** = breaks some pages / wrong but
bounded · **Low** = edge cases / cosmetic.

Status key: `[ ]` open · `[~]` partial · `[x]` done.

## Experimental branch (`spec-compliance-experimental`)

Risky refactors are developed on `spec-compliance-experimental` (branched off
`spec-compliance-fixes`) so master/the clean branch stay safe. Landed & screenshot-verified:
- **Multiple background image layers** — `BackgroundImages` list; Paint draws layers bottom-up
  (first-listed on top). **Per-layer `background-position`/`-size`/`-repeat`** (parallel lists,
  indexed/cycled per layer) — position verified in-browser (blue top-left + red top-right);
  size/repeat fsi-verified through the same indexing path. Multi-background feature is now
  functionally complete (raster layers; gradient layers already worked).
- **`position: sticky` (basic top inset)** — scroll-context stack; sticky box pins to the
  scrollport edge as its scrolling ancestor scrolls. Top/bottom/left/right insets are now covered
  for element scroll containers; remaining work is the full containing-block clamp in that path.
- **Table `<caption>`** — finds the caption, lets caption width participate in auto table width,
  re-lays it out at the table width, positions it above (default) or below (`caption-side`) the grid,
  and includes it in the table height. Verified: sim 172/172 + in-browser (top & bottom captions,
  text centered).
- **Flexbox §9.7 flexible-length resolution** — replaced the single-pass grow/shrink+clamp with
  the iterative freeze loop: items clamped to min/max are frozen and their freed/absorbed space
  is redistributed to the remaining flexible items. Verified: 137/137 sim regression gate +
  in-browser (a `max-width`-clamped flex item's freed space redistributes to its siblings,
  filling the container instead of leaving a gap).
- **Intrinsic-size keywords** — `width: max-content/min-content/fit-content` now shrink-to-fit
  the content (`WidthKeyword`), instead of being treated as auto/full-width. Verified: 137/137
  sim regression gate + in-browser (max/fit-content hug their text; auto fills). Exact for
  non-wrapping content; min-content approximated as max-content (no unconstrained relayout yet).
- **Elliptical `border-radius`** — the `<h> / <v>` syntax now sets per-corner vertical radii
  (`Border*RadiusY`); the overflow clip and background fill render elliptical corners via a
  new `roundedRectPathDataXY` + `FillPath` (no backend change). Borders and outlines now use
  `StrokePath` rounded-rect arcs for per-corner/elliptical radii instead of collapsing to circular
  `StrokeRoundRect`. Verified in-browser (`150px/60px` ellipse, `90px/25px` wide corners,
  `40px` circular control) and by sim coverage for elliptical border/outline stroke paths.

Still on the risky list / incomplete: table layout, RTL/bidi, `@layer` ordering, and deeper
quirks-mode layout/paint edge cases. WHATWG HTML tree construction itself has landed, and the
detected quirks mode is now consumed by root/body percentage-height layout.

**Regression gate found.** `--test` runs the **sim/layout tests first** (249/249 passing on this
branch — current layout/spec changes cause no sim regressions) and storage (all passing) before the
JS-runtime tests. The JS-runtime / chrome / dom-fixture failures are currently in-progress
thin-DOM / baseline-await / microtask issues, unrelated to CSS/layout changes here. The latest
verification run was stopped after the sim gate while entering chrome/runtime tests.

## Progress (2026-06-23, branch `spec-compliance-fixes`)

~30 fixes committed, resolving every safely-addressable item (see the `[x]`/`[~]` entries
below). Landed: UA stylesheet defaults; length units (pc/Q/vi/vb/dynamic viewport); color
channel rounding + `none` + grad/rad/turn angles (colors, gradients, transforms); **the full
modern color-function suite — `hwb()`, `oklab()`, `oklch()`, `lab()`, `lch()`, `color()`
(srgb/srgb-linear/xyz/display-p3), `color-mix()` — all verified against CSS Color 4 reference
primaries**; system colors; `[attr~=]`; border styles (groove/ridge/inset/outset/hidden) +
thin/medium/thick widths; `text-align:start/end`; full case-sensitive HTML entity table +
C1/U+FFFD numeric fixups + literal NULL replacement + attribute `&copy=` guard; CSS-wide keywords
inherit/initial/unset/revert + `all` (longhand + shorthand); `display:flow-root` + two-value syntax +
inline-grid; tolerant unknown pseudo parsing; corrected inherited-property set; min/max clamp
order; scientific-notation + leading-sign numbers; `An+B` signs; type/pseudo/close-tag
case-insensitivity; HTML attribute-name case-insensitivity in selectors; SVG foreign attribute-name
case adjustment; title/textarea RCDATA + textarea leading-newline; duplicate-attribute drop;
calc `pi/e/infinity`; `flex` 2-value basis + `flex-flow` + `align-content:space-evenly`.

**Build unblocked + visual verification (later in the session).** The app build was restored
by adapting two lagging test files to the current APIs (`SimTests.fs` → `createStyleCache`/
`styleCacheGetOrAdd`; `JsRuntimeTests.fs` → the CPS refactor's `LIfJsBool/LIfRawBool` and
`CaseJsBool/CaseRawBool` splits). `app/App.fsproj` now builds with 0 errors. (`--test` still
aborts on a separate, pre-existing crash in the in-progress CPS linearity pass,
`Linearity.fs:5657` "already consumed" — unrelated to these edits.) The **headed browser runs
for static pages** (no async JS → avoids that crash), so layout/render fixes are now
**visually verified** via `browser-ctl screenshot`.

Additional render/layout fixes landed with in-browser screenshots: multi-value `border-radius`;
full box-shadow colors (named/hsl/oklab/currentColor); negative-margin collapse;
`background-position` keyword/single-value forms; `vertical-align: sub/super`.

**Verification.** Engine changes built clean (`engine/Engine.fsproj`, 0 errors) and verified
with targeted `dotnet fsi` probes against `Engine.dll`; render/layout changes additionally
screenshot-verified in the headed browser. The remaining open items are predominantly heavy
layout/paint geometry (`position:sticky` clamp/insets, advanced float interactions, table layout,
anonymous table boxes), render changes needing storage/type + Paint work (full background shorthand
layer parsing beyond box keywords, elliptical border strokes), or larger semantic
work (per-line/cross-inline bidi, `@layer` nesting/details, deeper quirks-mode edge cases).

---

## Cross-cutting root causes (fixing these resolves many items below)

- [~] **R1 — `Style.Display` enum expanded; key box generation now follows computed display.**
  Added `TableRowGroup`/`TableColumn`/`TableColumnGroup`/`TableCaption`/`ListItem`;
  `flow-root`/`inline-grid` already mapped.
  Box generation now keys off computed display for: table row groups (`isTableRowGroup`),
  table columns/column groups (`colWidthHints`), table caption (`relaidCaption`), list markers
  (`display:list-item`), and the table/flex/grid
  dispatch (already display-driven). So `display:table` div trees, `display:list-item`, and
  `display:table-caption`, and CSS `display:table-column/-column-group` column width hints work
  regardless of tag (visual/sim-verified, sim 154/154). `display:inline-table` is now preserved as
  `InlineTable`, lays out through the table algorithm, and participates in inline formatting
  instead of block-stacking. The table internal-object collector and list marker painting now treat
  computed display as authoritative instead of forcing table/list behavior from semantic tag names
  (sim 166/166). `display:run-in` now has a distinct `RunIn` computed value, serializes through
  computed style, and participates in `@supports`; a run-in immediately followed by an eligible
  block/list/flow-root with inline contents is merged into that block's first line instead of
  stacking as a separate block (sim 176/176). Flex/grid-item blockification now happens before
  child layout and is included in the layout-cache key, so inline/inline-flex/inline-grid/
  inline-table items get the block-level outer display required by Display §2.7. `display:contents`
  now has a distinct `Contents` computed value, serializes through computed style, and returns a
  transparent zero-sized layout wrapper whose children are flattened into the parent's generated box
  list; inline descendants keep flowing by absolute position, and the contents element's own
  width/padding/border/background do not paint or constrain descendants. Verified: sim 249/249.
  Remaining: any non-display semantic hooks that still need spec review and deeper run-in edge
  cases.
- [~] **R2 — CSS values now parse into a real CSS Syntax-3 component-value tree.** `ComponentValue`
  (ident / number / `<dimension>` / `<percentage>` / string / hash / comma / delim / whitespace /
  **function** / simple block) + `parseComponentValues` (CSS Syntax §5.4: combines sign+number+unit
  into a dimension by token *adjacency*, number+`%` into a percentage, ident+`(` into a function,
  recursing into blocks) + `serializeComponentValues` (faithful, preserves the author's whitespace).
  Number, dimension, and percentage component values now carry both numeric value and original
  source spelling, so faithful serialization no longer normalizes forms such as
  `+001.2300e+2px`, `.500%`, or `-0.0` inside custom-property/fallback component trees.
  `parseDeclaration` now builds the tree and serializes it, **replacing the lossy heuristic
  restringify** (`parseValueTokens` + the unit whitelist are deleted). This kills the spurious
  spacing — `translate(-5px,-5px)` no longer becomes `translate(-5px,  -5px)`, `rgb(255,0,0)` keeps
  its form, and the font shorthand `14px/1.5` stays glued (was broken to `14px /  1.5`). Verified on
  a 30-value diff (21 now serialize more faithfully, 0 regressions), 137/137 sim, and a
  transforms/gradients/shadow/font/calc render. Custom properties still preserved verbatim.
  Simple typed declaration values now route directly from the component-value tree for single
  dimensions, numbers, percentages, hashes, named colors, `currentColor`, and simple
  `calc()` expressions. Simple `linear-gradient()` / `repeating-linear-gradient()` values now
  also route directly for named/hex color stops with percentage or px/em/rem positions, falling
  back to faithful serialization for richer composite values. Common `rgb()` / `rgba()` /
  `hsl()` / `hsla()` color functions also route over the component tree for modern space/slash
  and legacy comma forms.
  Radial and conic gradients now also route over the component-value tree, including radial
  position/size clauses and conic `from`/`at` clauses with typed stops.
  Verified against FCS-CPS on
  `htmlLayoutCssFirstDeclarationValue0Bench 10000` (`34314292086`, matching .NET) and the focused
  direct component-value benches (`198290000` for `360px`, `710000` for simple `calc()`,
  `590000` for simple `linear-gradient()`, and `1784480000` for common color functions,
  matching .NET). Focused radial/conic component-value coverage also matches .NET:
  `htmlLayoutCssDirectParsedComponentValueRadialGradientBench 10000`
  (`522332825290000`), `htmlLayoutCssDirectParsedComponentValueConicGradientBench 10000`
  (`774870027850000`), and combined radial+conic (`5441348615120000`).
  Raw number spelling is covered by
  `htmlLayoutCssDirectRawNumberPreservationBench 10000` (`24910000`, matching .NET and FCS-CPS).
  Remaining (smaller): route transforms, richer color-family parsers (`hwb`, Lab/LCH/OKLab/OKLCH,
  `color()`, `color-mix()`), and the remaining value grammars directly over the tree;
  `@media`/`@supports` prelude trees.
- [x] **R3 — Cascade origin / layer / explicit-defaulting model.** `inherit/initial/unset/revert`
  resolved; `MatchedDecl.LayerOrder` + §6.1 layer precedence; and the §6.4 sort now applies the
  **origin+importance tiers** (`MatchedDecl.Origin`: normal UA < user < author; for `!important`
  it inverts to author < user < UA) above layers → specificity → order. **Shorthand longhand reset
  added** (CSS Cascade §7.3): the leaf shorthands that omit components — `font`,
  `outline`, `list-style` — now emit `initial` for every longhand the value didn't name
  (`expandShorthandWithReset`), so e.g. `font: 14px serif` clears an earlier `font-weight: bold`.
  The `border`/`border-<side>` shorthand also resets omitted width/style/color to `initial`
  (medium / none / currentcolor), so `border: 1px solid` clears a prior border-color. `animation`
  now resets its omitted longhands to their special initial values, and `all` resets every known
  resettable longhand while excluding `direction`, `unicode-bidi`, and custom properties. `flex`
  already emits all three longhands. Verified: cascade unit/probe coverage for font/outline/
  list-style + border reset, animation reset, `all:initial`, explicit-kept, specificity-still-wins,
  origin tiers, importance inversion; 154/154 sim and font/outline + border-color reset renders.
  Remaining edge case: the user origin tier (UA/user/author — user stylesheets aren't surfaced).
- [x] **R4 — HTML parser is now a from-scratch WHATWG insertion-mode state machine.** The
  recursive-descent builder is gone, replaced (HTML §13.2.6) by a stack of open elements, a list of
  active formatting elements with reconstruction, the full **adoption agency** algorithm, **foster
  parenting** (flag-gated, during construction), generate-implied-end-tags, reset-insertion-mode,
  and the insertion-mode dispatch (initial → before/in head → after head → in body → text → table
  family: in-table/table-text/caption/column-group/table-body/row/cell → select/+in-table →
  template → after body → frameset → after-after; plus simplified foreign content for SVG/MathML).
  Builds an internal mutable tree then freezes to the immutable `Dom.Node`. A `TDoctype` token was
  added and **DOCTYPE quirks detection** implemented (`parseDocumentWithQuirks` returns 0/1/2;
  detection verified on 5 cases). Verified more spec-correct than the old builder on a 25-snippet
  A/B diff (adoption agency clones formatting across blocks, implicit `tbody`, `<h2>` closes `<h1>`,
  button scope, head always present), the `<b>a<i>b<u>c</b>d</i>e</u>f` adoption torture test
  matches html5lib, and a table/adoption/list page renders correctly. The detected quirks mode is
  now carried through the browser layout context; full quirks mode lets body percentage heights
  resolve from the viewport when `html` is auto-height, while no-quirks and limited-quirks stay on
  the standards path. Verified by sim (`quirks mode lets body percentage height use viewport`,
  232/232 sim). Follow-up: full template-content document fragment + full foreign attribute
  adjustment, plus deeper quirks layout/paint edge cases.
- [x] **R5 — Duplicated subsystems (text line-breaking).** UA-default scaling FIXED (headings use
  `em` in the UA sheet). The two parallel line engines are **unified**: there is now ONE greedy
  line-breaker, `TextLayout.breakIntoLines`, parameterized over an opaque payload and two float
  callbacks (`widthAt` / `dropBelow`). Both callers route their break DECISION through it —
  the on-screen inline FC (`buildLineBoxesWithFloats`, passing float-aware width + drop-below) and
  the measurement/paint wrapper (`layoutSegmentsWithBreak`, passing a constant width). Each keeps
  only its own concerns layered on top: the inline FC its box prep + text-align; the wrapper its
  forced-newline/blank-line handling, CJK spacing, over-wide word pre-splitting, and finalizeLine
  positioning (justify / text-align-last). The float-vs-position coupling that blocked this is
  handled inside the shared loop (it asks `widthAt currentY lineHeight` per line). Char-break and
  UAX-14 hyphen/solidus splitting were already shared primitives. Both hand-written greedy
  `buildLines` loops are deleted. Net: the inline FC, layout sizing, and paint glyph wrapping break
  identically by construction. (137/137 sim; render pixel-identical pre/post — stash A/B verified.)
  Note: pre-existing Paint-path quirks remain as separate items. **`text-align-last`** is parsed,
  inherited, computed (`Style.TextAlignLast`) and now applied by both text layout paths:
  `layoutSegmentsWithBreak`/`finalizeLine` and the on-screen inline FC
  (`buildLineBoxesWithFloatsAndLast`). Verified with an `Engine.dll` FSI layout probe:
  final-line `right`/`end` shifts only the last line to the right, `center` centers it, and prior
  lines remain under `text-align:left`. Blank `pre-wrap` lines now survive empty-line finalization
  in the shared breaker, so `a\n\nb` preserves the middle line.
- [x] **Gradient backgrounds clip to `border-radius`** — the gradient paint read the raw uniform
  `style.BorderRadius` (None once `border-radius` expands to per-corner longhands) and the headless
  `RendererBackend` filled gradients with a plain rect; now uses `getCornerRadii` + a rounded path, so
  conic/linear/radial backgrounds clip to the corners (a conic with a radius renders a circle).
- [x] **Background image/gradient layers honor `background-clip`; shorthand box keywords parsed.**
  Non-color background layers are clipped to the resolved border/padding/content box, and
  `background` now carries one box keyword to both origin+clip or two keywords to origin then clip
  while preserving typed gradient values; basic multi-layer shorthand expansion feeds the
  renderer-facing image/position/size/repeat lists. Verified with sim regressions: `background:
  linear-gradient(red, red) content-box` paints only the content area, not padding, and
  `background: url(top) ... , url(back) ...` produces two positioned/sized/repeated layers.

## Current Highest-Impact Residuals

1. [ ] Finish R1 residual display work: remaining non-display semantic hooks and deeper run-in edge cases.
2. [~] Route typed value parsers over the Syntax-3 component-value tree instead of serialized strings.
   Simple numeric/color values, common rgb/hsl functions, simple `calc(...)`, and simple
   linear/radial/conic gradients now route directly; transforms, richer color-family parsers,
   and media/supports preludes remain.
3. [ ] Finish table layout residuals: fuller anonymous table-object fixup.
4. [ ] Finish RTL/bidi beyond the current per-text-node single-line reorder: wrapped-line reorder,
   cross-inline runs, and full `unicode-bidi` isolate/embed/plaintext controls.
5. [ ] Finish text spacing: fuller UAX #14 line breaking and hyphenation.

---

## 1. HTML parser (`HtmlParser.fs`) vs WHATWG parsing

### High
- [~] Adoption agency / active formatting elements. **(experimental branch)** **Implemented for the
  common mis-nest: `parseElementNs`/`parseChildrenNs` thread the open-ancestor list down; a mis-nested
  end tag matching an open ancestor bubbles up (uncconsumed) until the matching element closes, and
  the formatting elements (`a b big code em font i nobr s small strike strong tt u`) it cut short are
  reconstructed (re-opened) for the following siblings. So `<b><i>x</b>y</i>` now yields
  `<b><i>x</i></b><i>y</i>` (x bold+italic, y italic-only). Verified fsi (the canonical case +
  `<em>a<strong>b</em>c</strong>` reconstructs strong for c; well-formed nesting unchanged) + sim
  137/137, storage 44/44, all HTML-parser tests pass (`HtmlParser.fs`).** Not the full WHATWG
  algorithm (no furthest-block/bookmark steps, no per-occurrence count limit), but covers the typical
  formatting mis-nest. Truly stray close tags are still discarded.
- [x] Implied `html/head/body`. **(experimental branch)** **`parse` now normalizes the top-level
  nodes into the implied document tree via `ensureDocumentStructure`: a well-formed single `<html>`
  root is preserved; otherwise an `html > (head, body)` is built — head-content tags
  (title/base/link/meta/style) go into `<head>`, everything else into `<body>`, and explicit
  top-level `<head>`/`<body>` (and an `<html>` among several roots) are reused — instead of the old
  synthetic `<span>`/bogus `<div>` wrapper. So `document.body`/`head` exist and content gets the UA
  body margin. Verified fsi (full doc preserved; `<div>`/two-divs/loose-title+p/`<body>`-without-html
  all produce correct `html>head,body`) + sim 137/137, storage 44/44, chrome render tests unchanged
  (`HtmlParser.fs`).**
- [x] Named-entity table ~40 entries, case-insensitive. **Replaced `lookupEntity` with
  `WebUtility.HtmlDecode` — full case-sensitive HTML5 named set (`&aacute;`≠`&Aacute;`,
  `&hearts;`, etc.).**

### Med
- [x] Foster parenting for misnested table content. **(experimental branch)** **A post-parse
  transform (`fosterParent`) moves any direct `<table>` child that isn't table content
  (a row/section/caption/col, or whitespace/comment) to just BEFORE the table in its parent, per
  WHATWG tree construction. No-op for well-formed tables. Verified fsi (`<table>foo<tr>…` → `foo`
  fostered before the table; a `<div>` directly in a table fostered out; well-formed table
  unchanged) + sim 137/137, storage 44/44 (`HtmlParser.fs`).**
- [x] Case-sensitive open/close matching — `<DIV>…</div>` drops `</div>`. **Close-tag match is
  now `OrdinalIgnoreCase`; verified `<DIV><span>x</span></div>` keeps the span.**
- [x] `<textarea>`/`<title>` not RCDATA; `<xmp>/<iframe>/<noembed>/<noframes>` not
  RAWTEXT. **`rcdataElements` decodes title/textarea text without nested-tag parsing;
  `rawTextElements` now includes xmp/iframe/noembed/noframes and preserves literal text
  without parsing apparent child tags. Verified by parser regression + sim 154/154.**
- [x] Numeric refs: no C1 (0x80-0x9F)→Win-1252 remap; no 0/surrogate/>0x10FFFF→U+FFFD.
  **`numericRefToString` applies the C1 table (`&#151;`→— , `&#146;`→’) and maps
  0/surrogate/out-of-range to U+FFFD.**
- [x] In-attribute legacy-entity rule — `?a=1&copy=2` → `©`. **Semicolon-less reference
  followed by `=` is now kept literal, so query strings survive.**
- [x] Comments now become real Comment DOM nodes (`<!-- … -->` → `TComment` → `Dom.Comment`),
  so JS/frameworks that read binding comments (knockout-style `<!-- ko -->`) see them. They
  generate no box and are skipped in inline grouping/flatten, so layout/whitespace is unchanged
  (visual-verified: inline text with interspersed comments stays on one line). DOCTYPE tokens are
  parsed into `TDoctype`, and `parseDocumentWithQuirks` exposes the detected no-quirks/quirks/
  limited-quirks flag. The browser load/render paths now pass that flag into layout context. Sim
  covers preserved comment nodes plus standards/quirks/limited doctypes and root/body quirks
  percentage-height consumption (sim 232/232).
- [x] Self-closing `/` on non-void HTML elements. **(experimental branch)** **`<div/>…</div>` no
  longer drops its children: the `/` is now honored only for foreign (SVG/MathML) elements and void
  HTML elements; on a non-void HTML element it is ignored (HTML has no self-closing syntax), so the
  element stays open and parses children. Verified fsi (`<div/>hello</div>` keeps its text child;
  `<br/>` stays void; `<rect/>` self-closes in SVG) + sim 137/137 (`HtmlParser.fs:586`).**
- [x] CDATA no longer truncates the document. **(experimental branch)** **`<![CDATA[…]]>` is now
  recognized in the lexer and skipped to `]]>` instead of the first `>`, so a CDATA body containing
  `>` (common in SVG) no longer corrupts the rest of the parse. Verified fsi (a `<rect>` after a
  `>`-containing CDATA survives; doctype still parses) + sim 137/137 (`HtmlParser.fs:263`).**
  SVG foreign-content attribute names now adjust common camel-case names (`viewbox` → `viewBox`,
  `preserveaspectratio` → `preserveAspectRatio`, gradient/filter/pattern/mask/marker attrs).
  Verified by parser regression + sim 154/154. CDATA bodies are now emitted as text tokens rather
  than skipped, preserving literal text such as `a > b &amp; c` inside SVG `<text>` while keeping
  following elements parseable; sim covers this path (sim 185/185).
- [x] A throw mid-parse no longer collapses the whole document to `<span>`: top-level nodes
  accumulate outside the inner try, so on error the already-parsed content is returned wrapped
  in a valid html/head/body (and tokenize failure yields an empty-but-valid document).

### Low
- [x] `implicitlyCloses` whitelist incomplete. **Literal NULL now maps to U+FFFD in text/attributes,
  `<textarea>`/`<pre>`/`<listing>` leading-newline is stripped, duplicate attribute names drop to the
  first occurrence case-insensitively, and `<?...?>` skips through the closing `?>` even when the
  body contains `>`.** The tree builder's implied-end set now covers
  `dd/dt/li/optgroup/option/p/rb/rp/rt/rtc`, with handlers for list, definition-list, select, and
  ruby start tags. Parser regression covers those closure shapes plus the earlier tokenizer fixes
  (sim 190/190).

## 2. UA default stylesheet (`UserAgentCss.fs`) vs HTML Rendering

### High
- [x] `[hidden]` attribute → `display:none` entirely absent. **Added `[hidden] { display:none }`.**
- [x] `<template>` not hidden (`:81`). **Added `template, base, datalist, noframes, rp` to
  the hidden list.** (`[popover]`/closed `<dialog>` still need pseudo-class support.)

### Med
- [x] `<noscript>` set to `display:inline` (`:85`) despite scripting on → fallback leaks.
  **Changed to `display:none`.**
- [x] Headings and block margins now scale. **(experimental branch)** **`h1`–`h6` font-size switched from fixed px to
  `em` (2em/1.5em/1.1875em/1em/0.8125em/0.6875em — exact at the 16px default, so default rendering is
  unchanged) so headings scale with the inherited base font-size. Now functional thanks to the
  em-propagation fix. Verified headlessly (headings in a 28px-base container render ~75% larger than
  in a 16px container). Heading/p/list/dl/pre/blockquote block margins now use `em` where the UA
  defaults require font-relative spacing; sim covers `p`/`ul`/`h1` margins under a 20px parent font
  (sim 186/186, `UserAgentCss.fs`).** Nested-list `margin-block:0` done separately below.
- [x] Nested-list `margin-block:0` + marker progression disc→circle→square. **Added
  `ul ul,…{margin:0}` and `ul ul{circle}`/`ul ul ul{square}`. `ol[type]`/`li[type]`
  now map through the presentational-attribute cascade hook, so author CSS can still override them;
  ordered-list marker paint now honors `start`, `reversed`, and `li[value]` sequence resets.
  Verified by paint-op regression + sim 154/154.**
- [x] `fieldset`/`legend`: **added block display + spec padding/margins + groove border**
  and verified that the UA sheet resolves `fieldset` margins/padding plus a 2px `groove` border
  and `legend` horizontal padding. Groove/ridge/inset/outset borders render through the 3D bevel
  border path. `caption` added to sheet (renders through table-caption display, see §9);
  table `border-spacing:2px` see §9.
- [x] `:link` now requires an `href` (an `a`/`area`/`link` with href), so it no longer matches
  bare `<a name>` anchors. The UA sheet now scopes link styling to `a:link` instead of broad
  `a`, the duplicate hardcoded anchor defaults are removed from `applyElementDefaults`, and the
  non-indexed cascade path honors `documentUaRuleCount` so normal author `a { ... }` still beats
  the more-specific UA `a:link` rule. `:visited` stays never-match (privacy); `cursor`/`:active`
  not rendered headless. Sim 188/188.
- [x] Form-control UA defaults. **(experimental branch)** **Added to the UA sheet:
  `input, textarea, select, button { box-sizing: border-box }` (already-implemented box-sizing now
  applies, so a fixed-width control includes its padding+border), `button { text-align: center }`,
  and `textarea { white-space: pre-wrap }` (pairs with the new pre-wrap soft-wrapping). Verified
  headlessly (a 200px input with padding+border aligns to a 200px reference bar instead of
  overflowing; a 200px button centers its label) and sim 137/137, storage 44/44 (`UserAgentCss.fs`).**

### Low
- [x] **`mark { background-color:#ff0; color:#000 }` added (experimental) — verified headlessly
  (highlighted text renders with a yellow background); sim 137/137, storage 44/44.**
  `font-size:larger/smaller` now resolves relative to the parent and UA `big`/`small` use those
  keywords. UA `q` now emits generated open/close quotes, `nobr` uses `white-space:nowrap`, and
  `pre[wrap]` uses `white-space:pre-wrap`. `abbr[title]` now gets a dotted underline via
  `text-decoration` shorthand expansion. UA `hr` now uses an inset border, and non-spec `dt{bold}`
  was removed. `summary` now uses `display:list-item` with closed/open disclosure markers.

## 3. CSS Syntax (`CssParser.fs`) vs Syntax-3

### High
- [x] Custom properties (`--*`) now preserved verbatim — names are case-sensitive (not
  lowercased) and values are stored as a raw token-stream `Keyword`, parsed only at `var()`
  substitution time in the using property's context (`resolveVar` re-parses the string). So
  `--MyColor` ≠ `--mycolor`, and `var()` of a custom-prop length/color/gradient/nested-var
  resolves to the right typed value. Visual-verified (case-sensitive lookup, length, gradient
  via `background-image`, nested var, fallback); sim 137/137. (The `background` *shorthand* +
  var→gradient gap is a separate pre-existing shorthand-expansion issue.)

### Med
- [x] No scientific notation (`1e3`) and no leading `+` on numbers. **`readNumber` consumes an
  `e[+-]?digits` exponent and a leading `+`/`-`; the `+` tokenizer case starts a number when
  followed by a digit/dot; parse uses invariant culture. Verified `1e3px`→1000px, `+5px`→5px,
  `2e-1`→0.2 end-to-end.**
- [x] Value reconstruction no longer mis-glues: declaration values now parse through a Syntax-3
  component-value tree and serialize faithfully enough for existing typed parsers. Numeric-unit
  adjacency is token-based (`30px` stays a dimension; `30 fill` keeps the space), functions keep
  their argument spacing (`translate(-5px,-5px)` no longer grows spaces), and font shorthand
  slash syntax stays glued. Direct typed parser routing remains an R2 follow-up rather than
  reconstruction correctness; simple `calc(...)` direct routing is now green in the FCS-CPS
  component parser path.
- [x] `url()` bad-url + unquoted escapes. **Unquoted URL content is now scanned to the unescaped
  close-paren, CSS escapes are decoded (`url(foo\\(bar\\).png)` keeps the literal parens), and an
  unescaped quote/open-paren/newline yields an empty invalid URL while consuming through the outer
  close.** Whitespace is tolerated for lenient data URIs; unterminated unquoted URL consumes to EOF.
- [x] Unknown-but-valid pseudo-classes/elements. **`parsePseudoClass`/`parsePseudoElement` return
  `UnknownPseudo`/`UnknownPseudoElement` for unrecognized names (never matches) instead of throwing,
  so a rule using e.g. `:focus-visible` or `::marker` is kept (and its neighbours survive). A
  genuinely malformed functional pseudo (`:nth-child` with no `(`) is an *invalid* selector and is
  still dropped per spec via the per-rule error recovery. Verified fsi (3 rules incl.
  `:focus-visible`/`::marker` all parse; `div:nth-child{…}` drops only that rule) (`CssParser.fs`).**
- [x] `skipUntil` now balances `{}`/`()`/`[]` so a `;`/`}` inside a nested group no longer
  ends an at-rule early. `@import` conditions honored (wrapped in `@media`); `@layer a,b,c;`
  statement form retains all names (`LayerStatement`). Unknown statement/block at-rules now skip
  only their own body/prelude, preserving following rules, and `@namespace` is skipped without
  swallowing the next rule. R2 still tracks structured `@media`/`@supports` preludes; namespaced
  selectors remain separate selector work.
- [x] `Double.TryParse`/`ToLower` use ambient culture → now all invariant-culture float parses + `ToLowerInvariant` throughout CssParser.

### Low
- [x] `<bad-string>` now handled — a raw newline inside a string ends it (CSS Syntax §4.3.5)
  and is left for the tokenizer, so an unterminated string no longer swallows the rest of the
  sheet (the following rule survives). **Top-level `<CDO>`/`<CDC>` legacy HTML
  comment guards are now tokenized and ignored, so rules before, inside, and after the guards
  survive.** Otherwise-unclassified delimiter tokens are preserved in component values, and hash
  tokens now carry the CSS Syntax id flag so `#123` is not accepted as an ID selector. Sim 193/193.

## 4. CSS Color / Values / Units (`CssParser.fs`, `Units.fs`)

### High
- [x] Modern color functions. **`hwb()`, `oklab()`, `oklch()`, `lab()`, `lch()`, `color()`
  (srgb/srgb-linear/xyz/display-p3), and `color-mix()` all implemented and verified against
  CSS Color 4 reference values (primaries, mixing, alpha, nested functional colors).**
  Caveats: `color-mix()` interpolates in sRGB regardless of the requested `in <space>` (exact
  for `in srgb`); rarer `color()` spaces (rec2020/a98/prophoto/xyz-d50) still fall through.
- [x] `rem` root font-size. **(experimental branch)** **`layoutRootOptimized` now cascades the root
  element's own font-size and sets `ctx.RootFontSize` from it before laying out, so `rem` resolves
  against the root (`html`) font-size instead of a hardcoded 16. Verified headlessly (`html{font-size:20px}`
  → a `5rem` box is 100px, matching a 100px reference, not 80px) + sim 137/137, storage 44/44
  (`IncrementalLayout.fs`).**
- [x] `em` propagation. **(experimental branch)** **Fixed: `layoutIncremental` passed the same
  `ctx` (root `FontSize`) to children, so `font-size: em` and child `em` units resolved against the
  root, never the parent. Now each element lays out its children with `childCtx = { ctx with
  FontSize = style.FontSize }`, threaded through all six child-layout call sites. `valueToStyle` was
  already correct (an element's `font-size: em` resolves against the incoming `ctx.FontSize` = the
  parent's, its other `em` props against its own size), so this child-propagation change makes the
  whole chain compound correctly. Verified headlessly (2em in a 20px parent → 40px; nested 1.5em→2em
  → 60px) and sim 137/137, storage 44/44.**

### Med
- [x] System colors missing. **Added the CSS Color 4 §7 system colors (Canvas, CanvasText,
  ButtonFace/Text/Border, Field/Text, Highlight(Text), GrayText, Mark(Text), LinkText,
  AccentColor…) as light-scheme defaults in `namedColors`.**
- [~] Missing length units. **Added `pc`, `Q`, logical `vi`/`vb`, small/large/dynamic
  viewport units (`svw/lvw/dvw/svh/…/dvmax`), `cq*` container query units with per-axis
  nearest eligible query-container context and small-viewport fallback, plus `cap`, `ic`,
  `lh`, and `rlh` through `Units.Context` font-metric ratios/current-root line-height.**
  Still TODO: `ch`/`ex`/`cap`/`ic` use fallback ratios until real font metrics are threaded
  into unit resolution.
- [~] `calc()` now type-checks (`evalCalcTyped`, CSS Values §10): `+`/`-` require matching
  types, `*` needs ≥1 number (length·length invalid), `/` needs a number divisor. `calc(10px+5)`,
  `calc(2px*3px)`, `calc(100px/2px)` now evaluate to invalid (`None`) instead of a nonsense
  number; valid forms unchanged. Top-level `min()`/`max()`/`clamp()` now route through the shared
  recursive math parser, so nested arguments like `min(max(...), calc(...))` parse correctly and
  malformed unclosed nested math does not become `Calc`. `calc()` percentage resolution now carries
  an explicit property-axis basis: width/left/right use containing width, while height/top/bottom
  use containing height and stay unresolved when no height basis exists. fsi/sim-verified. Still:
  broader typed percentage bases outside the current length-percentage style paths.
- [x] `grad`/`rad` angles unsupported; `turn` only in conic. **Added `parseAngleDegrees`
  (deg/grad/rad/turn) and routed HSL hue, linear-gradient direction (+ its detection gate),
  conic `from`, and transforms/filters (`rotate`/`rotateZ`/`skew`/`hue-rotate`) through it.**
- [~] Gradient length-positioned stops now carried (`GradientStop.PositionPx`) and resolved
  against the gradient line at paint (linear), or against the radius (radial, already);
  double-position stops (`red 0% 50%`) expand to two stops. Visual-verified. Conic angular stops
  (`90deg`) now map to a fraction of 360°. Bare-percentage interpolation hints now attach to the
  preceding color stop and paint as an inserted midpoint color stop (for example
  `red 0%, 25%, blue 100%` emits a purple stop at 25%). Sim verifies cascade preservation and paint
  command emission. Still TODO: richer color-interpolation-space handling for hinted segments.

### Low
- [~] 8-bit channels truncate not round (`byte 127.5`→127) **fixed (round-half-away +
  invariant-culture parse)**; `none` keyword **now resolves to 0**; **calc constants
  `pi`/`e`/`infinity`/signed `infinity`/`nan` added**. `ch`/`ex` now resolve through
  `Units.Context` fallback ratios and are regression-covered with non-default ratios. **CSS
  Values-4 math increment:** `abs()` now preserves the input type, `sign()` returns a number,
  `sin()`/`cos()`/`tan()` evaluate numeric arguments, `round()` supports
  `nearest`/`up`/`down`/`to-zero` with a same-type explicit step (or default `1` for numbers),
  and numeric `sqrt()`/`exp()`/`log()`/`pow()` plus typed `hypot()`/`mod()`/`rem()` parse and
  evaluate with dimensional consistency checks. Sim covers top-level and nested use plus invalid
  dimensional trig, missing dimensional round step, dimensional `pow()`, and mixed-type `hypot()`.
  **Angle-kind calc values now keep angles distinct from lengths: `sin()`/`cos()`/`tan()` accept
  angles, `asin()`/`acos()`/`atan()` return angles, and `atan2()` accepts same-kind numeric/length/angle
  pairs and returns an angle without letting direct angles resolve as lengths.** Sim covers inverse
  trig nesting, angle-returning `atan2()`, and inverse-trig domain rejection. Still TODO: real font
  metrics for these units and some edge-domain details; corner gradients fixed 45°.
- [x] **Compliant**: 148 named colors + `transparent`, hex 3/4/6/8, `currentColor`,
  HSL→RGB math, absolute-unit constants.

## 5. Selectors & specificity (`Cascade.fs`, `CssParser.fs`) vs Selectors-4

### High
- [x] `:has()`. **(experimental branch)** **All four relative forms work: `:has(.x)` (descendant),
  `:has(> .x)` (child), `:has(+ .x)` (next-sibling), `:has(~ .x)` (subsequent-sibling). `Has` carries
  a per-arg `Combinator option` set from the leading combinator token; descendant scans the subtree,
  `>` checks direct children, and `+`/`~` read `MatchContext.FollowingSiblings`. Following siblings
  were added to `MatchContext` and threaded through `layoutIncremental` (computed once per parent as
  O(n) shared-tail suffix lists) and StyleTree. Verified fsi (descendant/child cases + 7 sibling
  cases: `+` matches only the adjacent sibling, `~` any following) plus sim 137/137, storage 44/44
  (`Cascade.fs`, `IncrementalLayout.fs`, `StyleTree.fs`).**
- [x] Unknown pseudo-elements `failwith` during parse — could drop the rule/stylesheet.
  **Added `UnknownPseudo`/`UnknownPseudoElement`; parsers return them instead of throwing, so
  `::first-line`/`:somefuture` keep the rest of the rules intact (they never match).**
  (Rendering of those pseudo-elements still TODO.)
- [x] Structural pseudos on the left of descendant/child combinators now match —
  `MatchContext.AncestorSiblingCtxs` carries each ancestor's sibling position
  (threaded through layout), so `tr:nth-child(even) td` and `div:first-child > p`
  resolve against the ancestor's real position. Visual-verified (zebra rows; first-div
  `>` p). Sibling combinators now synthesize the left sibling's own structural context,
  counting CSS element siblings separately from raw text/comment nodes, so
  `div:nth-child(2) + div` and `div:nth-child(3) ~ div` match. Sim 212/212.
- [x] `:not/:is/:where/:has` accept only a single *simple* selector per item.
  **`:not()` accepts a selector list — `:not(.a, .b)` matches when none match, specificity =
  most-specific arg.** **Structural pseudos inside `:is()/:where()/:not()` now resolve against
  the subject's context (`matchesSimpleSelectorCtx`) — `:not(:first-child)`, `:is(:nth-child(2))`
  visual-verified.** **Function arguments now carry real `Selector` ASTs rather than a separate
  simple-selector subset: `:is()`/`:where()`/`:not()` match full selector arguments with full
  specificity, and `:has()` descendant scans get real match contexts. Incremental layout now passes
  cascade a descendant-preserving DOM view so indexed `:has()` can see children. Verified by sim:
  `:is(.featured.primary)`, `:not(.featured.primary)`, `:has(.inner.deep)`,
  `:has(.inner .leaf)`, and `:is(.parent > .child)`. `:has()` now also anchors complex relative
  arguments after `>`, `+`, and `~` on the required child/sibling before walking later combinators
  (`:has(> .branch .leaf)`, `:has(+ .sibling .leaf)`, `:has(~ .later .leaf)`), with a negative
  direct-child case preventing overbroad descendant scanning; sim 214/214.**

### Med
- [x] `~=` mis-implemented as substring `*=`. **Added `TTildeEquals` token + `AttrIncludes`
  op; `matchesAttribute` now does whitespace-list membership ([rel~=no] no longer matches
  "nofollow").**
- [x] HTML case-insensitivity for type/attribute/pseudo names. **Type selectors match via
  exact-or-`OrdinalIgnoreCase` (`DIV`↔`<div>`, allocation-free fast path); pseudo-class/element
  names are lowercased at parse (`:HOVER`, `::Before`); HTML attribute names are matched
  case-insensitively across selector matching, indexed rule lookup, inline style, pseudo-classes,
  dirty style keys, and presentational attributes.** SVG/foreign attributes keep their adjusted
  names rather than participating in HTML selector case-folding.
- [x] `[attr=v i]`/`[s]` case-flags. **(experimental branch)** **The attribute-selector value now
  carries a case-insensitivity flag (`value: (string*bool) option`); the parser reads the trailing
  `i`/`s` modifier and `matchesAttribute` folds both operands to lower-case (invariant) when `i`.
  Works for all operators (`=`, `^=`, `$=`, `*=`, `|=`, `~=`); default and `s` stay case-sensitive.
  Sim coverage verifies positive `i` matches and negative `s`/whole-token cases across the operator
  family (`CssParser.fs` parseAttributeSelector, `Cascade.fs` `matchesAttribute`).** Namespaces + `||`
  column combinator remain separate selector work.
- [x] `An+B` sign tokens dropped — `2n + 1`, `2n - 1` corrupted. **Token rejoin now keeps
  `TPlus`/`TMinus`; verified `2n+1`→(2,1), `2n - 1`→(2,-1), `-n+3`→(-1,3), odd/even/n/3.**
- [x] `:lang()` **now inherits the language from the nearest ancestor with a `lang` attribute
  (via `MatchContext.Ancestors`), not just the element's own `lang`, and supports comma-separated
  language ranges plus wildcard components (`:lang(en, *-Latn)`).** Verified through computed style.

### Low
- [x] `:empty` now ignores whitespace-only text and comments (Selectors-4); visual-verified.
  `:target`/`:visited` always false,
  `:focus-visible`=`:focus`; `:link` matches hrefless `<a>`; specificity 4-tuple folds inline.
- [x] **Correct**: descendant/child/+/~, `^=/$=/*=/|=`, nth math, `:where()`=0 /
  `:not/:is` specificity shape, pseudo-element=type / attr=class / universal=0.

## 6. Cascade / inheritance (`Cascade.fs`, `Style.fs`) vs Cascade-5

### High
- [x] CSS-wide keywords. **`inherit/initial/unset/revert/revert-layer` now resolved in
  `computeStyle` (inherit→parent, initial→initial value, unset→inherit-or-initial by property,
  revert→keep pre-author value); `expandShorthand` propagates the keyword to each longhand
  (font/margin/border/flex/background/…). `all` resets every known resettable longhand to the
  requested CSS-wide value while excluding `direction`, `unicode-bidi`, and custom properties.**
- [x] Shorthands don't reset omitted longhands. **(experimental branch)** `background` resets all
  its longhands; `font`, `outline`, and `list-style` use `expandShorthandWithReset`; and
  `border`/`border-<side>` now resets omitted width/style/color to initial, so `border:1px solid`
  clears a previous border color and `font:14px serif` clears a previous weight/style. `animation`
  now resets omitted longhands to their initial values (`fill-mode:none`, `timing-function:ease`,
  etc.). `background` shorthand now expands comma-separated image layers into the existing
  per-layer `background-image`/`position`/`size`/`repeat`/`attachment` lists, while preserving the
  per-layer origin/clip box keywords. Mixed `url()` + gradient background-image layers now preserve
  source order through `Style.BackgroundLayers`, and paint emits them bottom-up so the first listed
  layer stays on top. Verified via cascade checks/probes + sim/render probes, including per-layer
  origin/clip storage.
- [~] `@layer` cascade ordering. **(experimental branch)** **`@layer` now carries precedence:
  `MatchedDecl.LayerOrder` (-1 = unlayered) is assigned by source-ordered stylesheet walkers
  (first-appearance order of layer name; re-opened named layers reuse their index) and the
  `cascade` sort applies CSS Cascade §6.1 — layers outrank specificity; for normal decls a later
  layer wins and unlayered beats every layer; for `!important` the order inverts (earlier layer
  wins, unlayered important loses to layered). All-`-1` (non-layered) sort is byte-identical to
  before, so non-layered pages are unaffected. Statement-form `@layer a, b, c;` is now parsed
  (new `LayerStatement` AST node) and pre-registers names in declared order, so blocks reopening
  them out of source order use the declared slot (the Tailwind `@layer reset, base, utilities;`
  pattern). Verified: 13-case fsi probe — 9 precedence/regression cases + statement-form S1
  (stmt fixes order → green) vs S2 (no stmt, first-appearance → red) vs S3 (utilities-wins) + S4
  (block-only regression) all pass; sim coverage also verifies nested `@media`, indexed nested
  `@supports`, explicit qualified names such as `theme.utilities`, and implicit sublayer
  composition from nested layer blocks (`@layer theme { @layer base { ... } }` maps to
  `theme.base`). Imported layer plumbing now preserves `@import ... layer` metadata as typed
  `ImportLayer` AST state, inlines URL and string-form imports with `@layer`/`@media` wrappers, and
  replaces AST `ImportRule`s in source position so imported rules participate in the declared layer
  order instead of being prepended unlayered. Sim coverage verifies parser metadata for
  `@import url("theme.css") layer(theme.base) screen` and an inlined imported `base` layer losing to
  a later `utilities` layer.** Cascade origins now use an explicit `CascadeOrigin` (`UserAgent`/`User`/`Author`)
  instead of a UA boolean; both direct and indexed matching honor normal order UA < user < author and
  `!important` inversion author < user < UA. Verified by sim coverage for normal and important
  user-origin tiers. Remaining edge cases are lower-level integration details such as per-origin layer
  maps once user stylesheet plumbing exists.

### Med
- [~] `@supports` now value-tests common supported properties instead of accepting every known
  property name. `display` checks the exact display values we support, and keyword-only properties
  (`position`, `overflow`, flex alignment/direction, table/layout visibility, object-fit, etc.),
  colors, lengths, numbers, and integers reject unsupported values. Sim verifies true/false cases
  for `position`, `overflow`, `width`, modern color values, image-valued `background-image` /
  single-image properties, supported background longhands (`position`/`size`/`repeat`/box keywords/
  `attachment`), and custom properties. Common shorthand value lists
  (`margin`/`padding`, `border` sides, `border-width/style/color`, `border-radius`, `outline`) now
  decompose through top-level-aware token validation instead of being rejected as scalar values.
  `selector(...)` runs through the real selector-list parser, so supported selectors (including
  `:has(...)`) match and malformed selector text fails. Remaining: full property value grammar
  coverage (R2).
- [x] `@media` — most of the audited "gaps" are correct for a light screen UA: `print`/`speech`
  never match (we are `screen`), `prefers-color-scheme` follows `MediaEnvironment`, and
  `em`/`rem` resolving against 16px is per-spec (media-query font-size is the initial value).
  Range syntax (`width >= 64rem`, reversed forms) IS supported (`evaluateMediaQuery`). Sim coverage
  verifies print/screen, comma OR, em units, and light/dark color-scheme preference.
- [x] Inherited-property set wrong. **Added `border-collapse`, `border-spacing`, `empty-cells`,
  `caption-side`, `cursor`, `quotes`, `list-style-image`, `font-variant`, `font-stretch`,
  `tab-size`, `hyphens`, `text-shadow`, `caret-color` to the inherited set; `text-align`
  initial is now `start`.** Sim coverage verifies those auxiliary inherited properties through a
  parent/child cascade. `text-overflow` remains force-inherited deliberately because text nodes in
  anonymous boxes need it for ellipsis.
- [~] `var()` defects — fallback **already preserves commas** (`Substring(commaIdx+1)`;
  verified `var(--missing, rgb(1,2,3))`→rgb). Cyclic custom-property references now resolve as
  invalid internally so an outer `var(--a, fallback)` uses its fallback instead of recursing
  indefinitely; sim covers `--a:var(--a); color:var(--a, green)` resolving green (sim 184/184).
  `@property` now parses registration blocks, extracts registrations into normal and indexed
  stylesheets, honors `inherits:` plus `initial-value`, and validates common descriptor syntaxes
  (`<color>`, `<length>`, `<percentage>`, `<length-percentage>`, `<number>`, `<integer>`) so invalid
  registered custom-property assignments fall back before `var()` substitution. Still TODO:
  broader IACVT handling for unresolved `var()`/full syntax grammar and animation typing.
- [x] `@import` media condition now honored — imported sheet is wrapped in `@media <query> {…}` so existing media-rule evaluation gates it (print/dark/width).
  (`BrowserApp.fs:808,823`).

### Low
- [x] Origin tier now in the cascade sort (CSS Cascade §6.4): `MatchedDecl.Origin` carries
  `UserAgent`/`User`/`Author`, using leading UA/user rule counts in both full-scan and indexed
  matching. Normal order is UA < user < author; `!important` inverts to author < user < UA. This is
  covered on both indexed and non-indexed paths, including user-origin normal and important tiers,
  author-vs-UA, UA-important-vs-author-important, and the `a:link` UA regression. Sim 238/238.

## 7. Block/inline box model, positioning, overflow (`IncrementalLayout.fs`, `BoxModel.fs`)

### High
- [~] `position:sticky` does nothing. **(experimental branch)** **Basic top-inset sticky now
  works: scroll containers push a (scrollY, scrollportTop) context; a sticky box translates by
  `max(0, scrollportTop + top − naturalTop + scrollY)` so it pins to the top edge as its
  scrolling ancestor scrolls. Verified in-browser (header pinned at top while content scrolls;
  no offset at scroll 0). Element scroll containers now carry the full scrollport rect into paint,
  so sticky `top`/`bottom`/`left`/`right` insets translate against the corresponding scrollport
  edge; sim verifies all four emitted sticky translations. Element-scroll sticky paint also keeps a
  containing-block stack and clamps `top`/horizontal sticky translation so the visual move cannot
  pass the containing-block far/near edge; sim verifies the top-edge clamp while preserving the
  four-inset behavior.** TODO: bottom-edge containing-block clamp once layout exposes enough
  collapsed-margin constraint data for a correct paint-time bound.
- [x] Abspos auto-margin centering (both axes). **(experimental branch)** **CSS 2.1 §10.3.7: when an
  absolutely positioned box has both `left`+`right` (or `top`+`bottom`) plus an explicit width (or
  height), the slack goes to auto margins — both auto centers, one auto absorbs (aligns to the other
  edge), otherwise it stays over-constrained. Added `MarginTopAuto`/`MarginBottomAuto` to the box
  model (set in the cascade) to enable the vertical axis. Verified headlessly (`left:0;right:0;
  width:200px;margin:auto` centers horizontally at x=150; `margin-left:auto` right-aligns; `top:0;
  bottom:0;height:100px;margin:auto` centers vertically at y=150) + sim 137/137, storage 44/44
  (`IncrementalLayout.fs`, `BoxModel.fs`, `Cascade.fs`).**
- [~] Negative-margin collapse unsupported — plain `max`. **Fixed adjacent-sibling collapse via
  `collapseMargins` = max(positives) + min(negatives); verified in-browser (a −25 top margin
  after a +20 bottom now pulls the box up to overlap instead of leaving a gap). Parent/child
  bottom collapse now transfers the last child's bottom margin out regardless of sign, so a
  negative child bottom margin shortens the following sibling offset without shortening the
  parent's content height. Empty zero-height blocks with no border/padding/min-height/BFC now
  self-collapse their top/bottom margins and pass the collapsed result through adjacent sibling
  collapse; sim verifies a `5/30/20/10` sibling chain collapses to a single 30px gap. Nested
  self-collapsing empty block descendants now count as empty for parent-through collapse; sim
  verifies a nested `5/30/40/15/20/10` chain collapses to a single 40px gap.** Clearance,
  out-of-flow, and other edge interactions still need review.
- [x] Percentage height no longer leaks viewport height through auto-height ancestors — childCtx carries a definite ContainingHeight only when this box has a definite (or aspect-ratio) height; auto → None so `%` height computes to auto (CSS 2.1 §10.5). Visual-verified (leak hugs text; explicit `height:100%` chain still fills; abspos unaffected).

### Med
- [x] min/max clamp order inverted — `min` loses when `min>max`. **Reordered to
  `max(minW, min(maxW, w))` in `BoxModel.constrainWidth`/`constrainHeight` and the two
  IncrementalLayout clamp sites; min now wins. Verified via fsi.**
- [~] Parent/child margin collapse now transfers OUT (CSS 2.1 §8.3.1): when a block collapses
  its top/bottom margin with its first/last in-flow child, the collapsed `max(own, child)`
  margin is carried on the block's own outer box (`outerMarginTop/Bottom`) so the parent
  positions it correctly, instead of discarding the child's margin. Recurses through nested
  collapses. Visual-verified (child `margin-top:60` transfers out past parent `margin-top:10`;
  padded parent correctly does NOT collapse). Negative child bottom margins now transfer out
  correctly. Empty zero-height blocks now self-collapse top/bottom margins and collapse through
  adjacent siblings; nested self-collapsing descendants now also collapse through their parent.
  Clearance, out-of-flow, and other edge interactions still need review.
- [x] `overflow-x`/`overflow-y` "not independent" — **on review this is effectively correct**:
  CSS Overflow 3 makes `visible` compute to `auto` when the other axis is a scrolling value, so
  clipping both is right; there is no case where exactly one axis should clip. `overflow:clip`
  now parses/computes as a distinct non-scrollable clipping value and clips paint/damage without
  scrollbars. `overflow-clip-margin:<length>` now expands the `clip` edge for paint/damage.
  Overflow clipping now uses the padding box, so overflowing children no longer paint over borders.
  `overflow-clip-margin` now accepts visual-box keywords (`content-box`/`padding-box`/`border-box`)
  in either order with the length. `scrollbar-gutter:auto|stable|stable both-edges` now parses and
  stable vertical gutters reserve inline content space in horizontal writing mode. Still open:
  exact classic-vs-overlay scrollbar metrics and vertical writing-mode gutter placement.
- [~] Intrinsic-size keywords `min-content/max-content/fit-content` unimplemented. **(experimental)
  `width: max/min/fit-content` now shrink-to-fit the content via `WidthKeyword`; `height:
  max/min/fit-content` now preserves `HeightKeyword` and resolves to measured content height for
  normal non-replaced boxes. Verified by sim.** Remaining: true unconstrained min-content relayout
  (current min-content approximation matches max-content for both axes).
- [~] `vertical-align`: **`sub`/`super` implemented (subscripts lower ~0.2em, superscripts
  raise ~0.33em; `%` offsets parsed) — verified in-browser (H₂O, mc², footnotes, explicit
  super/sub spans).** `text-top`/`text-bottom` now align inline boxes against the line text
  metrics. `middle` uses 0.5em x-height (`:536-547`); inline-block baseline = bottom edge
  (`:530`); `line-height:normal`=1.15 fixed.
- [~] A block formatting context next to a float now shortens/shifts into the band beside it
  (CSS 2.1 §9.5) instead of overlapping — the classic float + `overflow:hidden` column / media
  object. Auto-width BFCs shrink to the band and re-flow their inline content there; explicit
  widths are respected. Visual-verified (overflow:hidden column sits right of a left float);
  sim 137/137. (BFC children with block descendants — needing full re-layout — and `clear`
  cross-loop / float-width-sentinel / aspect-ratio-clamp remain.)
- [~] Block-in-inline DOES split now: a block inside an inline element is laid out on its own
  line with the inline content before/after on separate lines (anonymous-block grouping in the
  block stacker) — visual-verified. Consecutive bare `display:table-cell` children in block flow
  now form one anonymous row instead of stacking vertically, and consecutive bare
  `display:table-row` boxes share anonymous column widths (sim 175/175). Still missing: fuller
  anonymous table-object generation for mixed malformed table trees; the split inline's background
  covers the anonymous block width rather than just the text run.

### Low
- [~] Border-box content width is now floored at 0 (a `border-box` width smaller than
  padding+border no longer flows negative available width to children). Still open: z-index
  ignores opacity/transform stacking contexts; abspos static-position fallback approximate.

## 8. Flexbox (`IncrementalLayout.fs:1302-1669`) vs Flexbox-1

### High
- [x] `row-reverse`/`column-reverse`. **(experimental branch)** **`isReverse` is now wired in:
  each flex line is laid out in reversed item order and justify-content's flex-start/flex-end are
  swapped (space-* are symmetric), so packing is correct in both resolved and shrink-to-fit modes.
  Verified visually (row-reverse → C B A with A at the right edge; +flex-end → group packed left;
  +space-between → C…B…A across full width; column-reverse → C top, A bottom) and sim 137/137 /
  storage 44/44 (no flex regression) (`:1635-1690`).**
- [x] §9.7 resolve-flexible-lengths not implemented. **(experimental) Replaced the single pass
  with the iterative freeze loop: min/max-clamped items freeze and their freed/absorbed space
  redistributes to the remaining flexible items. Verified: 137/137 sim + in-browser
  (max-width-clamped item's space redistributes, filling the container).**
- [x] `flex-basis: %`. **(experimental branch)** **Fixed: previously `%` resolved via `Units.resolve`
  at cascade time against the intrinsic-measure placeholder width (`25% → 25000px`), so items
  overflowed and `flex-shrink` collapsed them to roughly equal fractions (`50%+50%` looked right by
  coincidence, but `25%+25%+grow` starved the grow item). Now a `%` flex-basis is kept unresolved
  in a new `Style.FlexBasisPercent` field and resolved in the flex layout (`resolveFlexBasis`)
  against the real container main size — falling back to content size in shrink-to-fit/indefinite
  containers. Verified visually (`50%+50%` → 200px each; `25%+25%+grow:1` → 100/100/200) and sim
  137/137 / storage 44/44 (`Style.fs`, `Cascade.fs:3237`, `IncrementalLayout.fs` resolveFlexBasis +
  3 read sites, `Transition.fs:572`).** `content`/`auto` flex-basis still → `None`; `flex:1` keeps
  content size not basis 0.
- [x] Auto margins absorb free space (flex main axis). **(experimental branch)** **CSS Flexbox
  §8.1: positive line free space is now distributed equally to row main-axis auto margins
  (`MarginLeftAuto`/`MarginRightAuto`) before justify-content, and justify-content is ignored when
  any auto margin takes space. Verified visually (`margin-left:auto` → A B left + C flush right;
  single `margin:0 auto` → centered; auto both sides on the middle item → A left/B center/C right)
  and sim 137/137 (`:1617-1695`). **Now also handles the COLUMN main axis (top/bottom auto), using
  the new MarginTop/BottomAuto box-model flags — verified headlessly (`margin-top:auto` in a
  fixed-height column flex pushes the item to the bottom); sim 137/137, storage 44/44.****
- [x] Flexbox automatic minimum size (Flexbox §4.5) — row flex items with `min-width:auto`
  and `overflow:visible` floor shrink at main-axis min-content (`minContentInlineSize`: longest
  word / replaced width / recursive child max). Column flex items with `min-height:auto` now use
  the laid-out content block size as the column-axis content minimum. Scroll/hidden overflow still
  keeps the automatic minimum at 0. Sim-covered.

### Med
- [~] `align-items:baseline` now aligns row flex items on their first text baseline instead of
  using the flex-start stub; verified by a layout regression with mixed font sizes. `flex: 1 200px`
  now puts the length in flex-basis (not shrink); `flex-flow: <dir> || <wrap>` is expanded
  (order-independent); `align-content: space-evenly` added (type + parse + cross-axis distribution).
  Still: column-axis baseline, justify-content disabled in shrink-to-fit, wrap uses raw basis.
- [x] **Correct**: row/column axis swap, wrap line-breaking, justify-content values, align
  stretch/start/end/center, `order`.

## 9. Tables (`IncrementalLayout.fs:2091-2599`) vs Tables-3 / CSS2.1 §17

### High
- [x] `<caption>` never renders. **(experimental) The table layout now finds the `<caption>`,
  lets caption width contribute to `width:auto` table sizing, re-lays it out at the resolved table
  width (via `relayoutCellContent`, so its centered text is placed correctly), offsets the grid
  down for a top caption, and honors `caption-side` (read from the caption's own style). Verified:
  sim 172/172 + in-browser (caption renders above the grid by default, below with
  `caption-side:bottom`, text centered).**

### Med-High
- [x] Default `border-spacing` now 0 (CSS 2.1 §17.6.1 initial value), was 2px.
- [x] CSS table display values now drive layout (R1 increment): `Display` enum gained
  `TableRowGroup`/`TableColumn`/`TableColumnGroup`/`TableCaption`/`ListItem`; the cascade maps
  `table-row-group`/`-header-group`/`-footer-group` → TableRowGroup, `table-column`/
  `table-column-group`, `inline-table` → InlineTable, `table-caption`/`list-item`. Row groups are
  recognized by computed display (not just tag), so a `display:table` div tree with a
  `display:table-row-group` wrapper renders as a real table (visual-verified, was blank).
  `display:table-column`/`table-column-group` now contribute column width hints even without
  `<col>` tags, `display:table-caption` is found by display and positioned above/below the grid,
  and `display:list-item` generates a marker. `display:inline-table` now keeps table layout while
  participating inline, and percentage `<col>`/computed table-column width hints resolve against
  the table column area. Sim 172/172.

### Med
- [~] No full anonymous table fixup (`:2117-2129`). **Border-conflict resolution in collapsed mode now
  implemented (experimental): at each shared edge CSS 2.1 §17.6.2.1 is applied — `hidden` suppresses,
  else the wider border wins, ties broken by style priority
  (double>solid>dashed>dotted>ridge>outset>groove>inset) then the earlier (top/left) cell. Each cell
  resolves its top/left against the neighbour above/left. Verified headlessly (a 6px cell border wins
  every shared edge against 1px neighbours) + sim 137/137, storage 44/44 (`IncrementalLayout.fs`
  Table cell placement).** Consecutive bare `display:table-cell` children in block flow now form one
  anonymous row, consecutive bare `display:table-row` boxes share column widths (sim 175/175), and
  bare `display:table-row-group` wrappers feed their rows into the same anonymous row-run so columns
  are shared across groups. Verified by focused Engine.dll FSI geometry probe; app build passes.
  Direct table-cell runs inside an explicit `display:table` now also form anonymous rows instead of
  being dropped when a sibling table-row exists; the table grid shares columns across those anonymous
  and explicit rows. Direct `display:table-cell` children inside a `display:table-row-group` now
  synthesize anonymous rows in both the explicit-table collector and the block-flow anonymous wrapper
  path, so they share column widths with sibling explicit rows. Ordinary visible non-cell children of
  a `display:table-row` now synthesize anonymous table-cell layout boxes instead of being filtered out
  by the explicit table collector; they share the same column grid as sibling explicit cells. Ordinary
  visible children directly under `display:table` now synthesize anonymous table-cell layout boxes and
  feed the existing direct-cell anonymous row path, so they share columns with sibling explicit rows.
  Ordinary visible children directly under `display:table-row-group` now do the same in both the
  explicit-table collector and block-flow anonymous-wrapper path, while semantic table tags with
  overridden computed display are not re-forced by tag name. Ordinary non-semantic wrappers that
  contain table-internal row content now synthesize the missing wrapper level instead of being
  treated as a single anonymous cell; this is covered for explicit `display:table` collectors and
  block-flow row-group anonymous fixup, and the wrapped rows share column widths with sibling rows.
  Block-flow ordinary wrappers around table-row descendants now also feed the anonymous row run, so
  sibling bare rows share columns instead of forming separate anonymous tables.
  Sim coverage now also verifies a non-semantic wrapper containing direct `display:table-cell`
  children forms an anonymous row that shares columns with a sibling explicit row. Adjacent
  cell-only wrappers separated by whitespace now keep contributing to the same anonymous row instead
  of forcing one row per wrapper; sim verifies same-row green placement plus shared columns with the
  explicit row below. Anonymous missing-table wrappers now also carry adjacent
  `display:table-column`/`table-column-group` width hints into the generated row grid instead of
  dropping them outside explicit tables. Non-semantic wrappers whose significant children are only
  table-column/table-column-group descendants are transparent to column-hint collection instead of
  synthesizing a phantom anonymous cell; wrapped column hints now size sibling rows correctly.
  Mixed non-semantic wrappers containing both table-column descendants and table-row descendants
  now expose the column hints while still contributing the rows.
  Non-semantic wrappers whose significant children are only `display:table-caption` descendants now
  expose the caption to table layout instead of synthesizing a phantom row cell; a wrapped
  bottom-side caption now contributes to auto table width and paints below the grid. Mixed
  non-semantic wrappers containing both a table-caption descendant and table-row descendants now
  expose the caption while still contributing the rows. Verified by focused sim coverage (262/262);
  app and FCS layout compiler builds pass. The broad FCS-CPS shallow layout source bundle still
  compiles and matches the managed checksum (`154099800001092`) after the row-wrapper follow-up,
  SSA compile-speed fix, and codegen live-in cache; latest FCS row is `35.19/s` versus managed
  .NET `258.73/s` for
  `htmlLayoutShallowPartsBench` / `html-layout-shallow-parts` at one iteration. A subsequent
  timing-only FCS lowering pass showed parse is not the iteration bottleneck (`2.265s` parse);
  cached top-level alias maps cut HighLang entry construction from `277.230s` to `213.712s`
  without changing the source boundary. Still missing:
  fuller wrapper synthesis for malformed table trees and other full anonymous table-object cases.
- [~] Cell `vertical-align:baseline` now aligns same-row, non-rowspan cell content on the first text
  baseline, growing the row if the shared baseline/descent needs more height; verified by mixed-font
  table-cell regression. **`empty-cells` now honored (experimental): in separate-border mode an empty
  cell (no text/replaced descendant) draws neither border nor background when `empty-cells:hide`.
  No-op for `show`/collapse/non-empty cells. Verified visually (hide blanks the empty cells, keeps
  filled ones; control shows all) + sim 137/137 (`IncrementalLayout.fs` Table cell placement).**
  Still: rowspan baseline participation and full Tables-3 baseline-source edge cases.
- [x] Rowspan height distribution. The existing second pass distributes a tall row-spanning cell's
  extra height across the rows it covers, and non-spanning cells in later rows are positioned after
  the distributed row height. Added a sim regression with a two-row span that would fail if the
  spanned rows stayed at their independent 10px heights; sim 173/173.
- [x] `<col>`/`<colgroup>` widths. **(experimental branch)** **`<col>`/`<colgroup>` now contribute
  per-column width hints (`colWidthHints`/`colWidthAt`, honoring `span` and `<colgroup>` with/without
  `<col>` children): used as the column width in `table-layout:fixed`, as an extra preferred/minimum
  width in `table-layout:auto`, and they mark the column as explicit-width for space distribution.
  Empty when the table has no column elements, so tables without `<col>` are byte-identical.
  Verified visually (a `<col>` table renders a wide 240px column + narrow 60px column; a control
  table without `<col>` sizes both to content) and sim 137/137 (`IncrementalLayout.fs` Table case).**
  **Spanning cells now contribute to column widths (experimental): a colspan>1 cell whose width
  exceeds the sum of its spanned columns (plus inter-column spacing) widens those columns, excess
  distributed equally — no-op when the table has no spanning cells. Verified visually (a wide
  colspan=2 header widens its two narrow columns so the content fits inside the border; control
  table unaffected) + sim 137/137, storage 44/44.** Percentage cell and column widths now keep
  their raw computed percentage through layout boxes/hints and resolve against the table column
  area instead of the outer containing block; zero-width auto columns receive remaining fixed table
  width rather than scaling the explicit percentage column. Spanning cells now contribute to both
  preferred/max and min-content column width passes, so constrained-width auto tables do not collapse
  below a spanning cell's required width (sim 174/174).

## 10. Text / fonts (`TextLayout.fs`, `FontCache.fs`, `IncrementalLayout.fs`) vs Text-3 / Fonts-4

### High
- [~] RTL / bidi. **(experimental branch)** **The Unicode Bidirectional Algorithm (UAX #9) is now
  hooked in via the existing `text/bidi` library (`Bidi.Algorithm`): text nodes are reordered to
  visual (display) order before layout/paint, so RTL scripts and mixed LTR/RTL runs render
  correctly when painted left-to-right. `TextLayout.toVisualOrder` calls `resolveWith` (ForceRTL
  when `direction:rtl`, else AutoLTR) + `reorderString`, gated by a cheap RTL-codepoint scan so
  LTR-only pages pay nothing. Engine now references `Bidi.fsproj`. Verified fsi (Hebrew reverses,
  LTR unchanged) and headlessly with DejaVu Sans (plain Hebrew renders aleph-rightmost; mixed
  `AB עברית CD` keeps AB/CD in place and reorders the Hebrew run) + sim 137/137, storage 44/44
  (`TextLayout.fs`, `IncrementalLayout.fs` TextNode).** Basic `unicode-bidi:bidi-override` /
  `isolate-override` now propagates as an explicit layout context to descendant text nodes; RTL
  override reverses text elements for `bdo`-style content, UA CSS assigns `bdo`/`bdi` defaults, and
  sim covers `direction:rtl; unicode-bidi:bidi-override` producing `cba` from `abc` (sim 183/183).
  Limitations: paragraph-level reorder is per-text-node and pre-line-break (correct for a single
  visual line, not yet per-line for wrapped RTL or across inline-element boundaries); full
  `unicode-bidi` isolate/embed/plaintext behavior is not yet implemented.
  **`direction:rtl` now right-aligns block text: `text-align` resolves the logical `start`/`end` (and
  the unset default) against `direction` in `valueToStyle`, and the `dir` attribute maps to
  `direction` via UA `[dir=ltr/rtl i]` rules. Verified headlessly (CSS `direction:rtl` and `dir=rtl`
  both right-align; LTR stays left) + sim 137/137.**
- [x] `pre-wrap`/`pre-line` soft-wrap. **(experimental branch)** **The combined Pre|PreWrap|PreLine
  flattening branch was split into three: `pre` stays one non-breaking box per inter-newline run
  (overflows, no wrap); `pre-wrap` is tokenized into maximal space/non-space runs as separate boxes
  so the inline line-builder breaks between them on overflow while spaces stay rendered (indentation
  and multi-space runs preserved); `pre-line` emits word boxes separated by a single real space box,
  collapsing runs but preserving newlines (as synthetic `<br>`) and soft-wrapping. Space width is
  derived as width("x x")−width("xx") since `measureText` strips whitespace-only tokens under
  pre-wrap. Verified visually (pre overflows; pre-wrap wraps + keeps 4-space indent + multi-space
  runs; pre-line collapses spaces, keeps newlines, wraps) and sim 137/137 (`IncrementalLayout.fs`
  white-space branches). Blank `pre-wrap` lines now survive shared-breaker empty-line finalization
  (`a\n\nb` reserves the middle line); verified by layout regression, sim 154/154.**
- [x] `overflow-wrap`/`word-break:break-all` now break long words on screen — the inline
  line builder pre-splits a too-wide breakable text word into character-chunk boxes
  (`charBreakTextBox`) so it wraps within the box instead of overflowing. Visual-verified
  (a 54-char word wraps to 4 lines in a 200px box; `normal` still overflows). Sim 137/137.

### Med
- [x] font-weight `bolder`/`lighter`. **(experimental branch)** **`bolder`/`lighter` now resolve in
  `computeStyle` against the parent's computed weight via the CSS Fonts §2.2.1 bucketed mapping
  (bolder: <400→400, <600→700, else→900; lighter: <600→100, <800→400, else→700) and store the
  absolute number so it propagates down the inheritance chain. Sim coverage verifies bolder/lighter
  buckets through parent/child computed style.** Rendering is still binary `<700` vs `≥700` at the
  font layer (`FontCache.fs:81`), so the computed value is correct (e.g. getComputedStyle) but
  synthetic-bold still only crosses the 700 line.
- [x] Inline-FC text spacing / justify basics.
  **`text-align:start/end` now normalizes against direction and `text-align-last` is honored by
  the inline FC for ordinary block text. `word-spacing` now feeds the on-screen inline formatting
  context's collapsed and preserved space widths, matching the measurement/paint wrapper path.
  Verified by layout regression (`A B` gap increases under `word-spacing:40px`) + sim 154/154.
  `tab-size` now expands tab characters to computed tab stops in preserved whitespace before
  layout/paint, so `white-space:pre` width changes with `tab-size`; verified by layout regression.
  `break-spaces` is now a distinct whitespace mode with explicit per-space boxes, so preserved
  spaces create wrap opportunities instead of falling back to normal whitespace. `text-align:
  justify` now expands natural word gaps on non-final inline-formatting-context lines, sharing the
  existing text-align-last behavior so default final lines remain unexpanded. Verified by layout
  regression (`Alpha Beta Gamma` first-line gap grows under `justify`) + sim 182/182.**
- [~] UAX #14: beyond ASCII spaces and CJK (already per-char), an over-wide normal-`white-space`
  word now also breaks after a hyphen-minus or solidus (`breakAtOpportunities`), so long
  hyphenated words and URLs wrap at sensible points instead of overflowing. Visual-verified
  (a 180px box wraps `https://…/very/long/path` at slashes and `anti-disestablishmentarian`
  at the hyphen); sim 137/137. `tab-size` is now consumed in preserved whitespace layout/paint,
  and `break-spaces` preserves spaces with per-space wrap opportunities. Manual soft hyphens now
  participate when `hyphens:manual`/`auto` allows them: the control character is hidden in normal
  flow, emits a visible `-` only when the chosen break is taken, and `hyphens:none` suppresses that
  break opportunity. `word-break:keep-all` now suppresses the engine's current CJK per-character
  break segmentation in measurement, inline flattening, and paint wrapping, so normal CJK text can
  wrap at CJK breakpoints while keep-all stays unbroken. The CJK splitter is now Unicode-scalar
  aware, so supplementary CJK ideographs (Extensions B-H / compatibility supplement) are not trapped
  in ordinary word chunks or split into surrogate halves. Verified by sim coverage (257/257), and
  the broad FCS-CPS shallow layout source bundle still compiles and matches the managed checksum.
  Still: full UAX #14 class table and dictionary-based `hyphens:auto`.
- [~] `@font-face` `font-weight` RANGE now parsed (`<min> <max>` → `Weight`/`WeightMax`), and a
  variable-font face is registered at the range bounds + the 400/700 stops inside it so
  exact-weight requests hit and the nearest-weight fallback covers the rest. `unicode-range` is now
  parsed for single codepoints, ranges, and wildcard ranges, and the webfont load queue deduplicates
  split subset faces by declared range instead of URL markers when metadata exists. Still:
  `font-style` ranges (oblique angle), `font-stretch`/`font-width`.
- [~] `line-height:<length>`/`%` now compute to an absolute px at the specifying element and
  inherit as that absolute (`canonicalizeLineHeight`, CSS2.1 §10.8.1); unitless stays a factor.
  Visual-verified (wide-spaced small-font child under a `%` parent). Still: `normal`=1.15 fixed.
- [x] `text-overflow:ellipsis` gated on `overflow:hidden`/`nowrap`. **Now uses the proper
  `…` (U+2026) glyph instead of ASCII `...`, and only emits ellipsis when an overflow clip is
  active and `white-space:nowrap` prevents wrapping.** Verified by paint-op regression.

### Low
- [~] `capitalize` now breaks on any whitespace, titlecases the first *letter* (skipping
  leading punctuation/digits), and leaves the rest of each word unchanged (CSS Text §2.1):
  `iPhone`→`IPhone`, `(quick)`→`(Quick)` (fsi-verified). Still locale-insensitive (no Turkish
  casing). Letter spacing is now regression-covered as inter-letter gaps only (single glyph has no
  trailing gap, two glyphs get one gap). Separately: CJK breaking codepoint-range; `oblique <angle>`.
- [x] **OK**: family fallback iteration, generic→fontconfig, half-leading model.

## 11. `display` & formatting contexts (Display-3)

### High
- [x] `display:contents`. **(experimental branch)** **Now elides the principal box without raw DOM
  hoisting: `display:contents` parses through `Style`/`Cascade`, serializes as computed style,
  preserves inherited style while laying out descendants, and returns a transparent zero-sized
  wrapper that is flattened into the parent's generated child boxes. The contents element's own
  width/padding/border/background do not constrain or paint descendants; inline descendants still
  participate in the parent inline flow when absolute positions are accumulated. Direct
  `layoutIncremental` root callers initialize the same stylesheet gate as `layoutRoot`, so tests and
  render paths agree. Verified headlessly: wrapper background/padding is dropped, the child paints at
  the parent's origin, and nested inline contents flow between sibling text. Sim 249/249.**
  Limitations: semantic hooks that depend on the element's non-box identity need more review; this
  is a layout/paint slice, not full accessibility/event retargeting coverage.
- [x] `display:flow-root` no BFC guarantee. **Added `FlowRoot` Display case; lays out via the
  block-flow default arm and `createsBFC` returns true for it — modern clearfix now works.**
- [x] `inline-grid` becomes block. **Added an `InlineGrid` display case: it keeps grid inner
  layout, participates as an inline-level atomic box, blockifies to `Grid` for float/abspos, and
  parses single typed grid track lengths (`40px`, `%`) so shrink-to-fit inline grids size from
  their explicit tracks. Sim-covered.**

### Med
- [x] Two-value syntax (`inline flex`, `block flow-root`, …). **Mapped in the display parser
  (block/inline flow|flow-root|flex|grid|table → the right inner display).**
- [x] Floated / absolutely-positioned / flex-item / grid-item boxes blockify (CSS Display §2.7):
  `inline`/`inline-block` → `block`, `inline-flex` → `flex`, `inline-grid` → `grid`, and
  `inline-table` → `table`. Float/abspos blockification happens during cascade; flex/grid-item
  blockification happens at layout entry using parent display context and is part of the cache key.
  Sim-covered.

### Low
- [x] `visibility:collapse` table-track collapse. **(experimental branch)** **A `<tr>` (or row group)
  with `visibility:collapse` is now removed from the table grid — it occupies no height and its cells
  don't render (CSS 2.1 §17.5.5) — instead of being treated like `hidden` (which kept the row's
  space). Verified headlessly (a 3-row table with the middle row collapsed renders A directly above
  C, no gap) + sim 137/137, storage 44/44 (`IncrementalLayout.fs` Table row collection).** (For
  non-table elements `collapse` still behaves as `hidden`, which is correct.)
- [x] **Correct**: `none` suppresses subtree; `visibility:hidden` paints children; block-level
  `grid` works.

## 12. Backgrounds / borders (`Paint.fs`, `Cascade.fs`, `Style.fs`) vs Backgrounds-3

### High
- [x] No multiple background layers. **(experimental branch)** **Raster image layers now render:
  `BackgroundImages` holds all `url()` layers (from the longhand and the `background` shorthand);
  Paint draws them bottom-up so the first-listed paints on top, with per-layer position/size/repeat
  lists cycling by layer — verified in-browser (red-on-blue two-layer test) and by sim coverage.
  Mixed url+gradient layer order is now preserved by `BackgroundLayers` and regression-covered.
  Per-layer origin/clip storage is also preserved and paint clips each layer against its own box.**
- [x] `border-image` now renders — a new `DrawImageRegion` draw op (dst+src rects, already
  supported by the renderer backend) drives a 9-slice paint over the border box from a raster
  `border-image-source`. `border-image-slice` (1-4 numbers/% + `fill`) and the `border-image`
  shorthand are parsed (shorthand expands to longhands; url stripped before the slice/`/` split).
  Visual-verified (corners/edges placed correctly; `fill` paints the center). `repeat`/`round`/`space`
  edge tiling now emits tiled `DrawImageRegion` ops, including two-keyword horizontal/vertical repeat.
  `border-image-width` and `border-image-outset` now adjust the destination 9-slice area, including
  shorthand extraction and unitless border-width multipliers. CSS gradient sources are now preserved
  as typed `Style.Gradient` data from longhand and shorthand, and Paint emits clipped path-gradient
  ops through the same 9-slice geometry. SVG sources now load through the existing SVG image
  pipeline, using the same border-image geometry with clipped destination slices. Repeating generated
  gradient sources now carry through to renderer `Repeat` spread for clipped path-gradient ops. These
  paths are verified by sim coverage.**
- [x] `groove/ridge/inset/outset` render as nothing. **Added `Groove/Ridge/Inset/Outset/
  Hidden` to `BorderStyle`; parse them in `parseBorderStyle`; Paint renders 3D bevels via
  per-side light/dark shading (`bevelColor`).** (groove≈inset / ridge≈outset single-tone.)
- [x] Multi-value `border-radius` dropped — shorthand assigned the whole string to all 4
  corners. **Fixed: splits 1-4 values per corner (`30px 30px 0 0` rounds top only, `0 30px 0
  30px` the diagonal, `50%` a circle); elliptical `<h> / <v>` now renders real elliptical
  corners (clip + background fill) — see the experimental branch. Background image layers now
  clip to the resolved border radius. Elliptical/per-corner border strokes now emit `StrokePath`
  rounded-rect arcs instead of collapsing to a circular `StrokeRoundRect`.**

### Med-High
- [x] `thin/medium/thick`→0px; initial `border-width` 0 not `medium`. **`parseBorderWidth`
  maps thin/medium/thick→1/3/5px; border-width now defaults to medium (3px) when a style is
  set; used width forced to 0 for `none`/`hidden`. Shorthand recognizes the keywords.**
- [x] `background-origin`. **(experimental branch)** **Added `Style.BackgroundOrigin` (reuses the
  BackgroundClip box values), parsed from the longhand, defaulting to padding-box. Paint resolves
  background-position/size against this origin box (`getBackgroundOriginBounds`) instead of the
  border box, so a positioned/sized background image on a bordered element now starts at the padding
  edge. Verified visually (border-box→outer corner, padding-box default→inside border,
  content-box→inside border+padding) and sim 137/137, storage 44/44 (`Paint.fs`, `Cascade.fs:3069`,
  `Style.fs`).** **Background image/gradient layers now also honor `background-clip`, and the
  `background` shorthand splits origin/clip box keywords while preserving typed gradient values
  and expands basic comma-separated image layers into the renderer-facing image/position/size/repeat
  lists. Verified by sim: a shorthand `linear-gradient(...) content-box` paints only the content
  box, and `background: url(top) ... , url(back) ...` produces two positioned/sized/repeated layers.**
  Per-layer `background-origin`/`background-clip` storage now survives shorthand and longhand
  parsing, and paint clips each image/gradient layer against its own resolved box. Verified by
  sim: a top `content-box` gradient layer over a lower `padding-box` gradient layer keeps the
  content red and padding blue.

### Med
- [x] box-shadow named/`currentColor`/`hsl()`/etc. colors rendered black. **Shadow color now
  goes through the full `parseColorValue` (named/hsl/hwb/oklab/…); default + `currentcolor`
  resolve to the element color; length-vs-color token detection fixed. Verified in-browser
  (gray, rebeccapurple, currentColor ring, hsl green all render correctly).**
- [x] `background-position`: **1-value and keyword forms now work (center / right / top / `25%`
  / `left top` / `top right` reordered / `center bottom`), verified via fsi across 9 cases.**
  Lengths/edge-offsets now have typed per-axis storage (`BackgroundPositionValue`) and paint resolves
  offsets against the background-origin positioning area; verified by `right 10px bottom 20px`
  regression.
  `background-size:%` now has typed px/percent/auto storage (`BackgroundSizeValue`) and paint resolves
  percentages against the background-origin positioning area while preserving intrinsic aspect for
  auto dimensions. `background-repeat:space/round` is parsed and planned/emitted for raster image
  layers, including spaced gaps and rounded tile scaling. `background-attachment:fixed` now resolves
  image positioning against the viewport paint area and repaints fixed-background pages when document
  scroll changes. Uniform dashed/dotted rounded borders now emit rounded stroked outlines with dash
  patterns instead of straight per-side lines.

### Low
- [x] Outline follows border-radius. **(experimental branch)** **When the box has a border-radius the
  outline is now stroked as a rounded rect (radius = border-radius + outline-offset + half the outline
  width) instead of four straight lines; square boxes keep the straight-line path. Verified headlessly
  (a `border-radius:24px` box with `outline` + `outline-offset` shows a rounded outline) + sim 137/137,
  storage 44/44 (`Paint.fs:1265`). Per-corner/elliptical outline radii now also emit `StrokePath`
  rounded-rect arcs.**
- [x] **Correct**: multiple box-shadows, paint order, gradient layer stacking, per-side border
  colors + `currentColor`, overflow clip to rounded corners for color/gradient.
