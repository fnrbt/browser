/// HTMLElement (HTML §3.2.8): so far the event handlers (GlobalEventHandlers,
/// DocumentAndElementEventHandlers), generated onto Events.fs.
module Browser.DomImpl.HTMLElement

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node

let click (self: DomNode) = Events.click self

// ---- CSSOM View (§7.2: Extensions to the HTMLElement interface) ----------------------------------

/// offsetParent: the nearest flat-tree ancestor that is positioned, the body, or (for a static
/// element) a td / th / table; null for the root, the body, a fixed box and an element without a
/// box. Retargeted: an ancestor inside a shadow tree the element is not in gives its host.
let get_offsetParent (ctx: VmDom.Context) (self: DomNode) : DomNode option =
    match ctx.ElementMetrics self with
    | None -> None
    | Some _ when Browser.DomImpl.Element.isRootElement self || Browser.DomImpl.Element.isBodyElement self -> None
    | Some m when m.Position = Style.Fixed -> None
    | Some m ->
        let rec search (ancestor: DomNode option) =
            match ancestor with
            | None -> None
            | Some a when Browser.DomImpl.Element.isBodyElement a -> Some a
            | Some a ->
                match ctx.ElementMetrics a with
                | Some am when am.Position <> Style.Static -> Some a
                | Some _ when m.Position = Style.Static && isHtmlElement a
                              && (match localNameOf a with "td" | "th" | "table" -> true | _ -> false) -> Some a
                | _ -> search (Browser.DomImpl.Element.flatTreeParent a)
        // The roots of the element's tree and of every tree it is slotted or hosted in.
        let rec rootsOf (node: DomNode) acc =
            let root = MutableDom.shadowRootOf node
            match root with
            | Some r -> match r.parent with Some host -> rootsOf host (r :: acc) | None -> r :: acc
            | None -> acc
        let visible = rootsOf self []
        let rec retarget (node: DomNode) =
            match MutableDom.shadowRootOf node with
            | Some r when not (visible |> List.exists (fun v -> obj.ReferenceEquals(v, r))) ->
                match r.parent with Some host -> retarget host | None -> node
            | _ -> node
        search (Browser.DomImpl.Element.flatTreeParent self) |> Option.map retarget

/// The scroll offsets of the flat-tree ancestors of `self` up to and including `stop` (all of
/// them when None): client coordinates have them subtracted, offsets do not.
let private ancestorScroll (ctx: VmDom.Context) (self: DomNode) (stop: DomNode option) =
    let rec walk (node: DomNode option) sx sy =
        match node with
        | None -> sx, sy
        | Some n ->
            let sx, sy =
                match ctx.ElementMetrics n with
                | Some m when m.ScrollContainer -> sx + m.ScrollLeft, sy + m.ScrollTop
                | _ -> sx, sy
            match stop with
            | Some s when obj.ReferenceEquals(s, n) -> sx, sy
            | _ -> walk (Browser.DomImpl.Element.flatTreeParent n) sx sy
    walk (Browser.DomImpl.Element.flatTreeParent self) 0.0 0.0

let private offsetCoordinate (ctx: VmDom.Context) (self: DomNode) (horizontal: bool) =
    match ctx.ElementMetrics self with
    | None -> 0
    | Some _ when Browser.DomImpl.Element.isBodyElement self -> 0
    | Some m ->
        let parent = get_offsetParent ctx self
        let parentIsBody = parent |> Option.exists Browser.DomImpl.Element.isBodyElement
        let position =
            match parent with
            | Some p when not parentIsBody ->
                let sx, sy = ancestorScroll ctx self (Some p)
                match ctx.ElementMetrics p with
                | Some pm ->
                    if horizontal then m.X - pm.X - pm.BorderLeft + sx else m.Y - pm.Y - pm.BorderTop + sy
                | None -> 0.0
            | _ ->
                // Relative to the initial containing block.
                let sx, sy = ancestorScroll ctx self None
                let vx, vy = ctx.ViewportScroll ()
                if m.Position = Style.Fixed then (if horizontal then m.X else m.Y)
                elif horizontal then m.X + sx + vx else m.Y + sy + vy
        int (System.Math.Round position)

let get_offsetLeft (ctx: VmDom.Context) (self: DomNode) = offsetCoordinate ctx self true
let get_offsetTop (ctx: VmDom.Context) (self: DomNode) = offsetCoordinate ctx self false

// Only the border bounds are needed. ElementMetrics also walks the entire
// visible overflow subtree to compute scrollWidth and scrollHeight.
let get_offsetWidth (ctx: VmDom.Context) (self: DomNode) =
    let _, _, width, _ = ctx.Layout self
    int (System.Math.Round width)

let get_offsetHeight (ctx: VmDom.Context) (self: DomNode) =
    let _, _, _, height = ctx.Layout self
    int (System.Math.Round height)
