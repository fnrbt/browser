# DOM API Implementation Status

## What We Have ✓

### Node Creation
- ✓ `createElement(factory, tag, attrs)` - Create element with attributes
- ✓ `createText(factory, text)` - Create text node
- ✓ Factory-based ID allocation (stable NodeId)

### Tree Manipulation
- ✓ `appendChild(parent, child)` - Append to end
- ✓ `removeChild(parent, child)` - Remove from parent
- ✓ Automatic reparenting (if child already has parent)
- ✓ Bidirectional parent/child links

### Mutation
- ✓ `setText(node, text)` - Change text content
- ✓ `setAttribute(node, key, value)` - Set attribute

### Internal/Debug
- ✓ `markDirty(node)` - Manual dirty marking
- ✓ `clearFlags(node)` - Clear after layout
- ✓ `printTree(indent, node)` - Debug tree structure
- ✓ Dirty tracking (dirty + subtreeDirty flags)

### Data Model
- ✓ Stable node IDs (never change)
- ✓ Parent pointer (for bubbling)
- ✓ Children list (ordered)
- ✓ Attributes as Map<string, string>

## What's Missing ✗

### Basic Node Manipulation
- ✗ `insertBefore(parent, newChild, refChild)` - Insert at position
- ✗ `replaceChild(parent, newChild, oldChild)` - Replace node
- ✗ `cloneNode(node, deep)` - Clone subtree
- ✗ `insertAdjacentElement/Text/HTML` - Insert relative to node

### Attribute Access
- ✗ `getAttribute(node, key)` - Read attribute
- ✗ `removeAttribute(node, key)` - Delete attribute
- ✗ `hasAttribute(node, key)` - Check existence
- ✗ `attributes` - Attribute collection/iterator
- ✗ `toggleAttribute(node, key)` - Toggle boolean attr

### Class List
- ✗ `classList.add(class)` - Add class
- ✗ `classList.remove(class)` - Remove class
- ✗ `classList.toggle(class)` - Toggle class
- ✗ `classList.contains(class)` - Check class
- ✗ `className` - Get/set class string

### Data Attributes
- ✗ `dataset` - Access data-* attributes
- ✗ `data-*` special handling

### Text Content
- ✗ `textContent` - Get/set all text recursively
- ✗ `innerText` - Get/set rendered text
- ✗ `innerHTML` - Get/set HTML string (dangerous!)
- ✗ `outerHTML` - Include element itself

### Query/Selection
- ✗ `getElementById(id)` - Find by ID
- ✗ `getElementsByTagName(tag)` - Find by tag
- ✗ `getElementsByClassName(class)` - Find by class
- ✗ `querySelector(selector)` - CSS selector (first match)
- ✗ `querySelectorAll(selector)` - CSS selector (all matches)
- ✗ `matches(selector)` - Check if node matches selector
- ✗ `closest(selector)` - Find ancestor matching selector

### Traversal Properties
- ✗ `parentNode` - Parent (we have internal parent pointer)
- ✗ `childNodes` - Children list (we have internal children)
- ✗ `firstChild` / `lastChild` - Convenience accessors
- ✗ `nextSibling` / `previousSibling` - Sibling navigation
- ✗ `parentElement` - Parent as Element
- ✗ `children` - Element children only (no text nodes)

### Node Info
- ✗ `nodeType` - ELEMENT_NODE, TEXT_NODE, etc.
- ✗ `nodeName` - Tag name (uppercase)
- ✗ `nodeValue` - Text content (for text nodes)
- ✗ `tagName` - Element tag (we have internal tag)

### DOM Relationships
- ✗ `contains(node)` - Check if descendant
- ✗ `compareDocumentPosition(node)` - Tree order
- ✗ `isEqualNode(node)` - Structural equality
- ✗ `isSameNode(node)` - Reference equality

### Style Access
- ✗ `style` - Inline style object (CSSStyleDeclaration)
- ✗ `getComputedStyle()` - Computed styles (we have internally)
- ✗ `style.setProperty(prop, value, priority)` - Set CSS prop
- ✗ `style.removeProperty(prop)` - Remove CSS prop

### Layout/Geometry
- ✗ `offsetParent` / `offsetLeft` / `offsetTop` / `offsetWidth` / `offsetHeight`
- ✗ `clientLeft` / `clientTop` / `clientWidth` / `clientHeight`
- ✗ `scrollLeft` / `scrollTop` / `scrollWidth` / `scrollHeight`
- ✗ `getBoundingClientRect()` - Absolute position/size
- ✗ `getClientRects()` - For inline elements

### Events
- ✗ `addEventListener(type, listener, options)` - Register handler
- ✗ `removeEventListener(type, listener, options)` - Unregister
- ✗ `dispatchEvent(event)` - Fire event
- ✗ Event bubbling/capturing
- ✗ Event delegation
- ✗ `preventDefault()` / `stopPropagation()`

### Focus
- ✗ `focus()` / `blur()` - Focus management
- ✗ `tabIndex` - Tab order
- ✗ `autofocus` - Auto-focus on load

### Forms
- ✗ `value` - Form input value
- ✗ `checked` - Checkbox/radio state
- ✗ `selected` - Select option state
- ✗ `disabled` - Disabled state
- ✗ Form validation API

### Document/Window
- ✗ `document` - Document root
- ✗ `document.createElement()` - Standard creator
- ✗ `document.body` / `document.head`
- ✗ `window` - Global object
- ✗ `window.getComputedStyle()`

### Advanced
- ✗ `MutationObserver` - Observe DOM changes
- ✗ `ResizeObserver` - Observe size changes
- ✗ `IntersectionObserver` - Observe visibility
- ✗ Shadow DOM (`attachShadow`, `shadowRoot`)
- ✗ Custom Elements (`customElements.define()`)
- ✗ Templates (`<template>`, `content`)

## Priority for Implementation

### High Priority (Core functionality)
1. **getAttribute/removeAttribute** - Read/delete attributes
2. **insertBefore** - Insert at position (not just append)
3. **textContent** - Get all text recursively
4. **querySelector** - CSS selector queries (basic)
5. **classList** - Class manipulation (very common)

### Medium Priority (Convenience)
6. **Traversal properties** - firstChild, nextSibling, etc.
7. **cloneNode** - Deep cloning
8. **matches/closest** - Selector matching
9. **innerHTML** - Set HTML (simple parser integration)
10. **style property** - Inline style object

### Low Priority (Advanced)
11. **Events** - addEventListener (needs event system)
12. **Layout queries** - getBoundingClientRect (needs layout sync)
13. **Observers** - MutationObserver, ResizeObserver
14. **Shadow DOM** - Encapsulation
15. **Custom Elements** - Web components

## Implementation Notes

### Current Design Constraints

**Factory-based creation:**
```fsharp
let factory = MutableDom.createFactory()
let node = MutableDom.createElement factory "div" [("id", "foo")]
```

Standard DOM doesn't need factory:
```javascript
const node = document.createElement('div');
node.id = 'foo';
```

**Attribute access:**
Currently: `setAttribute(node, "id", "foo")`
Standard: `node.setAttribute("id", "foo")` or `node.id = "foo"`

**Tree structure:**
We expose `node.children` and `node.parent` directly.
Standard DOM uses methods: `node.childNodes`, `node.parentNode`

### Easy Wins

These would be trivial to add:

```fsharp
// Attribute getters
let getAttribute (node: DomNode) (key: string) : string option =
    match node.kind with
    | ElementNode (_, attrs) -> Map.tryFind key attrs
    | _ -> None

let hasAttribute (node: DomNode) (key: string) : bool =
    getAttribute node key |> Option.isSome

let removeAttribute (node: DomNode) (key: string) =
    match node.kind with
    | ElementNode (tag, attrs) ->
        node.kind <- ElementNode (tag, Map.remove key attrs)
        markDirty node
    | _ -> ()

// Tree traversal
let firstChild (node: DomNode) : DomNode option =
    List.tryHead node.children

let lastChild (node: DomNode) : DomNode option =
    List.tryLast node.children

let nextSibling (node: DomNode) : DomNode option =
    match node.parent with
    | None -> None
    | Some parent ->
        let siblings = parent.children
        siblings
        |> List.tryFindIndex (fun c -> c.id = node.id)
        |> Option.bind (fun idx ->
            if idx + 1 < siblings.Length then Some siblings.[idx + 1]
            else None)

// Text content (recursive)
let rec textContent (node: DomNode) : string =
    match node.kind with
    | TextNode text -> text
    | ElementNode _ ->
        node.children
        |> List.map textContent
        |> String.concat ""

// Class list helpers
let classList (node: DomNode) : string list =
    getAttribute node "class"
    |> Option.map (fun s -> s.Split(' ') |> Array.toList)
    |> Option.defaultValue []

let addClass (node: DomNode) (className: string) =
    let classes = classList node
    if not (List.contains className classes) then
        let newClasses = classes @ [className] |> String.concat " "
        setAttribute node "class" newClasses

let removeClass (node: DomNode) (className: string) =
    let classes = classList node |> List.filter ((<>) className)
    if classes.IsEmpty then
        removeAttribute node "class"
    else
        setAttribute node "class" (String.concat " " classes)
```

## What Makes a "Complete" DOM Implementation?

For a toy browser, these would be sufficient:

1. ✓ Tree manipulation (we have this)
2. ✓ Attribute get/set (partial)
3. ✓ Dirty tracking (we have this)
4. **Query selectors** (querySelector/querySelectorAll)
5. **Class manipulation** (classList)
6. **Text access** (textContent)
7. **Events** (addEventListener)
8. **Basic layout queries** (getBoundingClientRect)

Everything else is convenience methods or advanced features.

## Summary

**Implemented:** 8 core functions (create, append, remove, setText, setAttribute)
**Missing:** ~50+ standard DOM APIs

**Current state:** Enough for programmatic DOM construction and mutation.
**Next priority:** getAttribute, querySelector, classList for realistic usage.
