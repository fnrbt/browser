# Rendering parity corpus

Goal: **measure what fraction of small, mostly-JS-free real pages we render
visually equivalent to Chromium**. Pixel-% has proven misleading
(a 100%-diff lobsters page rendered the whole content fine after a single fix;
a 8%-diff page can be entirely broken), so the real measure is **MATCH / NEAR /
FAIL by sight on `tools/combine.py` images**.

## Goal candidates

| Goal | Why |
| --- | --- |
| 80% of 512kb.club sample render MATCH | Curated for low page weight → low JS dependency. Stable denominator. |
| 90% of "static blog" subset render MATCH | Smaller, easier subset; easier to hit. |
| Tracked monthly: bug count down, MATCH count up | Doesn't punish us when we add hard new sites. |

Current working target: **80% of the 35-site 512kb.club sample
classify MATCH** (= primary content visible, layout substantially correct).

## Sources

| Source | URL | Why |
| --- | --- | --- |
| 512kb.club | https://512kb.club/ | ~960 curated personal sites, all < 512 KB. High likelihood of JS-free. |
| 1mb.club | https://1mb.club/ | Larger superset, < 1 MB pages. |
| 10kb.club | https://10kbclub.com/ | Tiny subset, almost guaranteed JS-free. |
| HN top story external URLs | https://news.ycombinator.com/ | Noisier; reflects real reading. |
| Lobsters top stories | https://lobste.rs/ | As above. |
| WHATWG/W3C specs | https://html.spec.whatwg.org/ etc. | Pure static HTML. |
| Wikipedia simple-skin via `?useskin=minerva` | | Server-rendered, lower JS. |

## How to score

A page is one of:

- **MATCH** — primary content present, layout substantially correct
  (small font/spacing differences are fine).
- **NEAR** — content present but layout deviates visibly (something is shifted,
  missing border, broken nav).
- **FAIL** — primary content missing, unreadable, or layout collapsed.

Triage tool:

```
python3 tests/parity/tools/combine.py --pair <id>      # one side-by-side
python3 tests/parity/tools/gallery.py 400-499 --out /tmp/gallery.png   # batch
```

## Candidate sites (case ids 400+)

Sampled from `https://raw.githubusercontent.com/kevquirk/512kb.club/main/_data/sites.yml`
filtered to 30–200 KB, random seed 42, first 35.

See `cases.json` for the wired entries.

## After fixes (2026-05-27)

Eight fixes landed against this corpus:

1. Flex-column shrink-to-fit when no positioned items
2. Out-of-flow children excluded from flex layout (no more 100k-tall fixed nav-wrapper)
3. Canvas-background propagation (CSS 2.1 §14.2: body bg → canvas)
4. Skip `<link rel="stylesheet" disabled>` (matthew.science was loading opt-in dark.css)
5. Follow short-delay `<meta http-equiv="refresh">` (hunicke.com 0s domain-moved redirect)
6. CSS Color 5 `light-dark()` returns light branch
7. `--browse` jumps animations to forwards-fill terminal state
8. CSS lexer resolves backslash escapes in class identifiers (`.h-\[5rem\]`, `.max-w-\(--w\)`)
9. CSS lexer routes leading-hyphen identifiers through readIdent so escapes in `.-translate-y-\[1px\]`-style selectors are honored (fixes niffnay body bg propagation)
10. @media Level 4 range syntax `(width >= 64rem)` recognized; lexer emits `<`, `<=`, `>=` so they survive into the query string
11. CSS Nesting Module Level 1 for the common Tailwind v4 pattern `.lg\:flex-row { @media (...) { decls } }` — surfaced as a top-level MediaRule with the outer selector applied to the inner decls. #417 niffnay's nav now flows inline at lg breakpoint, title centers, content matches chromium structurally

Sites that flipped meaningfully:

- #401 hunicke.com — meta-refresh now followed → content visible
- #417 niffnay.org — body now visible (flex/out-of-flow fix)
- #421 strat.moe — dark canvas now propagates
- #431 getimiskon.xyz — purple canvas now propagates
- #419 matthew.science — both dark.css (disabled fix) AND `.content` fade-in (anim fix) now correct
- #426 cocoweb.fr — flipped from fully blank to full content
- #405 scaledteam.ru — partial content visible

Visual triage of the 30 reachable sites after all fixes:

- **MATCH:** 12/30 (40%, was 7/23%) — gained #429 (SVG viewport), #401 (UA body bg + print-media)
- **NEAR:**  14/30 — gained #413 mikebabb (SVG non-rendering-container), #432 benjamin partial
- **FAIL:**   4/30 (was 13) — only #416 ethan.link, #423 bmoat (React), #433 isabel (SVG), #434 janilowski

MATCH set (post-nesting fixes): #406 esafev, #407 vnn.io, #417 niffnay (new),
#418 cleberg, #419 matthew.science (new), #420 ersei.net, #421 strat.moe (new),
#430 secluded, #431 getimiskon (new).

Remaining FAIL (each has a deeper root cause):
- #413 mikebabb.com — SVG icons render at intrinsic size (Tailwind v4
  `h-5` = `calc(var(--spacing) * 5)` not honored on the parent)
- #423 bmoat.com — React SPA, body rendered by JS we don't run
- #433 isabelroses.com — large SVG silhouette (same SVG-sizing family)
- #434 janilowski.pl — right column collapsed

## Baseline (2026-05-26 first triage of cases 400-434) — for reference

- **MATCH:** 7/30
- **NEAR:**  10/30
- **FAIL:**  13/30

Sites that flipped FAIL → NEAR/MATCH:
- #417 niffnay.org — body content now visible (fixed nav-wrapper inflation)
- #421 strat.moe — dark canvas now propagates correctly
- #431 getimiskon.xyz — purple canvas now propagates
- #405 scaledteam.ru — character visible (partial content)
- #419 matthew.science — dark.css no longer applied (now blocked by `.content` opacity animation, different bug)
- #433 isabelroses.com — improved

Sites still FAIL (each has a deeper root cause):
- #401 hunicke.com — meta-refresh redirect, we don't follow
- #413 mikebabb.com — SVG icons render at intrinsic 560x272 because Tailwind v4 `calc(var(--spacing)*N)` h-5 utility unsupported
- #419 matthew.science — `.content` has `animation: intro 0.3s both` with `animation-delay: 0.15s`; the backwards-fill leaves opacity:0 until we run the animation
- #423 bmoat.com — React SPA, body rendered by JS
- #426 cocoweb.fr — Astro custom elements, `bg-adaptive` custom utility uses CSS variables
- #433 isabelroses.com — large SVG silhouette overlapping content (same SVG-sizing family)
- #434 janilowski.pl — right column collapsed

To hit 80% MATCH we'd need to flip 16 more sites. Bug families still standing:
- **SVG intrinsic sizing** (Tailwind v4 `h-5` / `calc(var(--spacing)*5)` CSS-var-with-calc)
- **CSS animation backwards fill** (`animation-fill-mode: both`/`backwards` with delay)
- **Background-image propagation** to canvas (only color is propagated today)
- **Meta-refresh redirects** (not followed)

Realistic mid-term goal: getting NEARs to MATCH likely requires CSS-variable+calc parsing
and image-loading reliability — both larger features. Stretch goal: 50% MATCH (15/30)
after one more pass on those two.

## Original baseline (2026-05-26 first triage of cases 400-434)

Visual triage via `tools/combine.py`. 35 sampled; 4 sites unreachable from
Chromium (dead/timeouts: #400 blog.darylsun.page, #408 brainbaking.com,
#422 barbierinotes.com, #425 abf.li; #414 matthews.studio is a parked domain).
Useful denominator: **30**.

### MATCH (looks substantially right) — ~7

- #401 hunicke.com — small page; close
- #406 esafev.com — close
- #407 vnn.io — close, ~0.3% diff
- #418 cleberg.net — close, minor type weight diffs
- #420 ersei.net — content present, mild layout deviation
- #430 secluded.site — close; missing top gradient bar
- #428 jacob.earth — mostly OK; widths off

### NEAR / PARTIAL (substantial bugs but content visible) — 10 picks

| id | site | symptom | likely root cause |
| ---: | --- | --- | --- |
| **411** | paola.work | background image missing → SVG shapes leak through | `background-image: url(...)` not applied; SVG path positioning |
| **412** | vanten-s.com | `<pre>` ASCII art renders as solid dark block | white-space/font in `<pre>`, or `<code>` block bg defaulting to dark |
| **413** | mikebabb.com | tiny social SVG icons render as huge overlapping black shapes | SVG default sizing — no `width`/`height`/`viewBox` shrink applied |
| **419** | matthew.science | entire site rendered dark-mode despite light pref | `@media (prefers-color-scheme: dark)` applied unconditionally |
| **423** | bmoat.com | header renders, body content (movie list) gone | centered-container layout: probably `display:flex; justify-content:center` on body collapses |
| **427** | yinji.org | only the middle column renders | 3-col layout: outer columns missing (grid or float-based) |
| **429** | willhackett.uk | tiny "W/" logo renders enormous | SVG / `<h1>` font-size — block-level SVG without constrained width |
| **431** | getimiskon.xyz | body purple background not applied | likely `body { background: url(noise.png), purple }` shorthand parse |
| **432** | benjaminrancourt.ca | hero background image missing | `background-image` on section not loading/sizing |
| **433** | isabelroses.com | huge cat SVG silhouette overlapping content | same family as #429/#413: SVG default intrinsic sizing |

### FAIL (mostly missing) — ~13

- #402 lukerissacher.com/blog — body content missing
- #403 val.packett.cool — image gone, layout collapsed
- #404 priyanshoon.me — image + nav icons missing (probably custom font / SVG icons)
- #405 scaledteam.ru — blank
- #409 ejv2.cc — mostly missing
- #410 jamesmead.org — most content gone, just headings
- #415 matthewgraybosch.com — image gone, layout collapsed
- #416 ethan.link — body content gone entirely
- #417 niffnay.org — body content gone entirely
- #421 strat.moe — almost nothing rendered
- #424 hostingtrack.stackgui.de — JS-driven table doesn't populate
- #426 cocoweb.fr — blank
- #434 janilowski.pl — right column collapsed

### Bug families surfaced (8-10 partial picks above)

These are the **fix targets** — partial renders where bugs are isolatable:

- **SVG intrinsic sizing**: #413, #429, #433 — SVG with no width/height
  renders at intrinsic size (or 100% of containing block), instead of being
  constrained by the parent (e.g. `.logo svg { height: 32px }` should clip an
  SVG to 32px tall; we render full-size).
- **Background images / shorthand**: #411, #431, #432 — `background-image`,
  `background` shorthand with multiple layers, gradient stops.
- **Media query `prefers-color-scheme`**: #419 — query likely always matches
  (or doesn't match correctly).
- **Centered/flex body container collapse**: #423, #427 — body content gone
  when wrapped in centering layout.
- **`<pre>` ASCII art / `<code>` block styling**: #412 — `pre` with default
  font / bg renders entire block as dark.

## Quantified goal

> **80% of the 30 reachable 512kb.club sample pages render MATCH.**

Current state (2026-05-27 after svg/img/color-scheme/parser fixes):
**9/30 MATCH (30%)**, **17/30 NEAR (57%)**, **4/30 FAIL (13%)**.

Original baseline was 7/30/13. Five landed fixes flipped the corpus heavily
toward NEAR (most FAILs now have visible content but layout/image gaps):

1. `<use>`-of-`<symbol>` viewBox scaling — flipped #433 isabel from FAIL
   (giant cat overlay) to MATCH; un-broke #413 mikebabb, #429 willhackett
   icons.
2. Synchronous HTTP image fetch under `--browse` — #415 matthewgraybosch's
   profile photo now appears in the capture instead of a placeholder.
3. `color-scheme: dark` honoured in `light-dark()` substitution — #426
   cocoweb went from 81% diff (white body where Chromium shows flexoki
   black) to MATCH.
4. `Keyword` values containing only `light-dark(` now re-enter substitution
   (not just ones also containing `var(`) — required for cocoweb's
   `--background: light-dark(#fffcf0, #100f0f)`.
5. HTML parser stops bailing on stray close tags — flipped #423 bmoat
   from FAIL ("Best movies of all time" alone) to NEAR (full movie list
   visible). The `<p><h1>…</h1></p>` idiom inside `<main>` had been
   slamming the door on every following sibling.

### MATCH (9): 401, 405, 406, 407, 417, 420, 426, 431, 433
### NEAR (17): 402, 404, 410, 411, 412, 413, 415, 416, 418, 419, 421, 423, 424, 427, 428, 429, 430
### FAIL (4): 403 val.packett, 409 ejv2, 432 benjaminrancourt, 434 janilowski

Remaining FAIL families:
- Picture/srcset with no JS to load (#432) — Chromium honours `data-srcset`
  by running iconify-style JS; without JS we keep the placeholder GIF.
- Grid `minmax(0, .78fr) minmax(420px, 1fr)` — #434 right column drops
  below instead of laying out beside.
- Heavy purple-background single-page (#403) — likely backdrop / overlay.
- Image-heavy bio with floats (#409) — img elements present but unsized.

To reach 80% MATCH (24/30) we'd need to flip ~15 of the 17 NEAR sites,
which mostly come down to: image fetch/decode reliability for non-data
URLs, `<picture>` element handling, and CSS grid track sizing.

