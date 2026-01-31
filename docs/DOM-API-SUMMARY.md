# DOM API Implementation Summary

## Overview

**Status:** ~10% of standard DOM API implemented
**Focus:** Core tree manipulation + dirty tracking
**Missing:** Queries, events, layout access, observers

## What We Have (8 functions)

```
✓ Tree Manipulation
  • createElement(factory, tag, attrs)
  • createText(factory, text)
  • appendChild(parent, child)
  • removeChild(parent, child)

✓ Mutations
  • setText(node, text)
  • setAttribute(node, key, value)

✓ Internal
  • markDirty(node)
  • clearFlags(node)
```

## What's Missing (Grouped by Category)

### Core API (~20 functions)
```
✗ getAttribute, removeAttribute, hasAttribute
✗ insertBefore, replaceChild, cloneNode
✗ textContent, innerHTML
✗ classList (add/remove/toggle)
✗ querySelector, querySelectorAll
✗ matches, closest
✗ firstChild, lastChild, nextSibling, previousSibling
```

### Layout/Style API (~15 functions)
```
✗ style (inline styles)
✗ getComputedStyle
✗ offsetWidth/Height, clientWidth/Height
✗ scrollWidth/Height, scrollLeft/Top
✗ getBoundingClientRect
```

### Events API (~5 core functions)
```
✗ addEventListener
✗ removeEventListener
✗ dispatchEvent
✗ Event bubbling/capturing
```

### Observers API (~3 types)
```
✗ MutationObserver
✗ ResizeObserver
✗ IntersectionObserver
```

### Advanced API (~10+ features)
```
✗ Shadow DOM
✗ Custom Elements
✗ Templates
✗ Focus management
✗ Form validation
```

## Implementation Priority

### P0 (Next - Easy Wins)
These are trivial to add and commonly needed:

```fsharp
✗ getAttribute(node, key)       // 2 lines
✗ removeAttribute(node, key)    // 5 lines
✗ classList helpers             // 10 lines
✗ textContent (recursive)       // 5 lines
✗ firstChild/lastChild          // 2 lines each
```

**Effort:** ~30 minutes
**Impact:** Makes API much more usable

### P1 (Core Queries)
```fsharp
✗ querySelector(root, selector)
✗ querySelectorAll(root, selector)
```

**Effort:** ~2-3 hours (need selector matcher)
**Impact:** Essential for realistic DOM usage

### P2 (Events)
```fsharp
✗ addEventListener(node, type, handler)
✗ Event bubbling/capturing
✗ Event object (target, currentTarget, etc.)
```

**Effort:** ~4-6 hours (event system)
**Impact:** Required for interactive apps

### P3 (Layout Queries)
```fsharp
✗ getBoundingClientRect()
✗ offsetWidth/Height
✗ Synchronous layout access
```

**Effort:** ~2-3 hours (layout sync)
**Impact:** Needed for animations/tooltips

## Current Capabilities

### What You Can Do ✓
```fsharp
// Build a tree
let root = createElement factory "div" [("id", "root")]
let child = createElement factory "p" [("class", "text")]
let text = createText factory "Hello"
appendChild child text
appendChild root child

// Mutate it
setText text "World"
setAttribute child "class" "text highlight"
removeChild root child
appendChild root child

// Scheduler batches it
Scheduler.runTask scheduler (fun () ->
    // All mutations batched into one render
    setText text "Foo"
    setAttribute child "style" "color: red"
)
```

### What You Can't Do ✗
```fsharp
// Query the tree
let elem = querySelector root "#myId"  // ✗ No query

// Access attributes
let id = getAttribute elem "id"  // ✗ No getter

// Manipulate classes
addClass elem "highlight"  // ✗ No classList

// Get all text
let text = textContent root  // ✗ No recursive text

// Events
addEventListener elem "click" handler  // ✗ No events

// Layout
let rect = getBoundingClientRect elem  // ✗ No layout access
```

## Comparison to Real Browsers

### Chrome/Firefox DOM
- **~300+ methods/properties** on Node/Element/Document
- **Events:** Full event system with bubbling/capturing
- **Queries:** Sophisticated CSS selector engine
- **Layout:** Synchronous layout access (forces reflow)
- **Observers:** MutationObserver, ResizeObserver, etc.
- **Advanced:** Shadow DOM, Custom Elements, etc.

### Our Toy Browser
- **8 methods** (tree manipulation + mutation)
- **Events:** ✗ None
- **Queries:** ✗ None (manual tree walk only)
- **Layout:** ✓ Incremental + cached (but no sync access)
- **Observers:** ✗ None
- **Advanced:** ✗ None

**But we have:**
- ✓ Dirty tracking (real browsers use this internally!)
- ✓ Incremental layout with caching
- ✓ Damage tracking
- ✓ Task boundaries with automatic rendering
- ✓ Multi-backend (SkiaSharp + Canvas)

## Architecture Trade-offs

### What We Optimized For
- **Efficient mutation batching** (dirty bits)
- **Incremental layout** (cache by NodeId)
- **Minimal rendering** (damage tracking)
- **Backend abstraction** (DrawOps)

### What We Didn't Implement
- **Rich query API** (querySelector/XPath)
- **Event system** (bubbling/capturing)
- **Synchronous layout** (offsetWidth forces layout)
- **Observers** (watch for changes)

## Next Steps

If adding more DOM API, prioritize this order:

1. **getAttribute/setAttribute helpers** (5 min)
2. **classList** (10 min)
3. **textContent** (5 min)
4. **Basic traversal** (firstChild, nextSibling, etc.) (10 min)
5. **querySelector** (2-3 hours - needs selector matching)
6. **Events** (4-6 hours - needs event system)
7. **Layout queries** (2-3 hours - needs sync layout)

Total for "usable" DOM: **~30 minutes** (items 1-4)
Total for "realistic" DOM: **~10 hours** (items 1-7)

## Conclusion

**Current state:** Minimal but functional DOM for programmatic construction.

**Strengths:**
- Core tree manipulation works
- Dirty tracking + incremental layout
- Task boundaries prevent thrashing
- Multi-backend rendering

**Weaknesses:**
- No queries (must manually walk tree)
- No events (can't make interactive apps)
- No attribute getters (can only set)
- No convenience methods (classList, etc.)

**Good enough for:** Static page rendering, animation (via direct mutation), testing layout engine.

**Not enough for:** Interactive web apps, event-driven UIs, real browser usage.
