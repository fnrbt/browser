/// Build styled tree: DOM + CSS → DOM with computed styles
module Browser.StyleTree

open Browser.Dom
open Browser.CssParser
open Browser.Cascade
open Browser.Style

/// Element with computed style
type StyledNode = {
    Element: Element
    Style: Style
    ComputedValues: Map<string, Value>
    Children: StyledNode list
}

/// Build styled tree from DOM and stylesheet with unit resolution
let rec build (ctx: Units.Context) (stylesheet: StyleSheet) (elem: Element) (parentComputed: Map<string, Value>) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) : StyledNode =
    // Count children for :empty (Selectors-4: whitespace-only text and comments don't count)
    let childCount =
        Dom.Node.children elem
        |> List.filter (fun c ->
            match c with
            | Dom.Comment _ -> false
            | Dom.Text t -> not (System.String.IsNullOrWhiteSpace t)
            | _ -> true)
        |> List.length

    // Check if this is the root element (no ancestors)
    let isRoot = match matchCtx with | Some ctx -> ctx.Ancestors.IsEmpty | None -> true

    // Update match context with child count for this element
    let matchCtxWithChildCount =
        match matchCtx with
        | Some ctx -> Some { ctx with ChildCount = childCount; IsRoot = isRoot }
        | None -> Some { Ancestors = []; AncestorSiblingCtxs = []; PrecedingSiblings = []; FollowingSiblings = []; SiblingCtx = None; ChildCount = childCount; IsRoot = true; HasFocusedDescendant = false; ShadowHost = None; HasAncestorBloom = false; AncestorBloom0 = 0L; AncestorBloom1 = 0L; AncestorBloom2 = 0L; AncestorBloom3 = 0L }

    // Compute style for this element with unit resolution
    // Note: interactiveState is None here - for interactive features, use BrowserWindow's manual approach
    let (style, computed) = computeElementStyleResolved ctx stylesheet elem parentComputed None siblingCtx matchCtxWithChildCount

    // Update context for children (font-size and line-height propagate)
    let ownLineHeight = style.FontSize * (style.LineHeight |> Option.defaultValue 1.15)
    let childCtx = Units.Context.withFontSizeAndLineHeight style.FontSize ownLineHeight ctx

    // Check for pseudo-elements
    let matchesSubject = Cascade.matches elem None siblingCtx matchCtxWithChildCount
    let pseudoStyle pseudoElem =
        Cascade.computePseudoElementStyleResolved childCtx stylesheet computed pseudoElem matchesSubject |> Option.map fst
    let beforeStyle = pseudoStyle CssParser.Before
    let afterStyle = pseudoStyle CssParser.After

    // Helper to resolve content value to text
    let rec resolveContent (content: Style.ContentValue) : string =
        match content with
        | Style.ContentNone | Style.ContentNormal -> ""
        | Style.ContentString text -> text
        | Style.ContentAttr attrName ->
            Dom.Node.attr attrName elem |> Option.defaultValue ""
        | Style.ContentCounter _ -> "1"  // Simplified: would need counter state
        | Style.ContentOpenQuote -> "\u201C"   // Left double quotation mark
        | Style.ContentCloseQuote -> "\u201D"  // Right double quotation mark
        | Style.ContentUrl _ -> ""  // URLs in content are images (not supported yet)
        | Style.ContentMultiple values ->
            values |> List.map resolveContent |> String.concat ""

    // Create pseudo-element node from style
    let createPseudoNode (pseudoStyle: Style.Style) =
        match pseudoStyle.Content with
        | Some content ->
            let text = resolveContent content
            if text.Length > 0 then
                let textElem = Dom.Text text
                Some {
                    Element = textElem
                    Style = pseudoStyle
                    ComputedValues = computed
                    Children = []
                }
            else None
        | None -> None

    let beforeNode =
        match beforeStyle with
        | Some pseudoStyle -> createPseudoNode pseudoStyle
        | None -> None

    let afterNode =
        match afterStyle with
        | Some pseudoStyle -> createPseudoNode pseudoStyle
        | None -> None

    // Recursively build children with sibling context and match context
    let children = Dom.Node.children elem
    let totalChildren = children.Length

    // Count element-only children for nth-child (CSS nth-child ignores text/comment nodes)
    let totalElementChildren =
        children |> List.sumBy (fun c ->
            match c with | Dom.Element _ -> 1 | _ -> 0)

    // Precompute tag names and type counts for nth-of-type selectors
    let childTags = children |> List.map Dom.Node.tagName
    let tagCounts =
        childTags
        |> List.fold (fun acc tag ->
            match Map.tryFind tag acc with
            | Some n -> Map.add tag (n + 1) acc
            | None -> Map.add tag 1 acc) Map.empty

    // Track type indices as we iterate
    let mutable typeIndexMap = Map.empty<string, int>
    let mutable elementIdx = 0

    let regularChildren =
        children
        |> List.mapi (fun idx child ->
            let childTag = childTags.[idx]
            let isElement = childTag <> "#text" && childTag <> "#comment"
            // Get and increment type index for this tag
            let typeIdx = typeIndexMap |> Map.tryFind childTag |> Option.defaultValue 0
            typeIndexMap <- Map.add childTag (typeIdx + 1) typeIndexMap
            let typeCount = Map.find childTag tagCounts

            let childSiblingCtx = Some {
                Index = if isElement then elementIdx else idx
                TotalSiblings = if isElement then totalElementChildren else totalChildren
                TypeIndex = typeIdx
                TypeCount = typeCount
                TagName = childTag
            }
            // Build match context for combinators
            let precedingSiblings = children |> List.take idx |> List.rev
            let followingSiblings = if idx + 1 < children.Length then children |> List.skip (idx + 1) else []
            let childMatchCtx = Some {
                Ancestors = elem :: (matchCtx |> Option.map (fun c -> c.Ancestors) |> Option.defaultValue [])
                AncestorSiblingCtxs =
                    match matchCtx with
                    | Some p -> (siblingCtx, p.PrecedingSiblings, p.FollowingSiblings) :: p.AncestorSiblingCtxs
                    | None -> [siblingCtx, [], []]
                PrecedingSiblings = precedingSiblings
                FollowingSiblings = followingSiblings
                SiblingCtx = childSiblingCtx
                ChildCount = 0  // Will be updated in build() when recursing
                IsRoot = false  // Children are never root elements
                HasFocusedDescendant = false  // No interactive state in this static build
                ShadowHost = None
                HasAncestorBloom = false; AncestorBloom0 = 0L; AncestorBloom1 = 0L; AncestorBloom2 = 0L; AncestorBloom3 = 0L
            }
            let result = build childCtx stylesheet child computed childSiblingCtx childMatchCtx
            if isElement then elementIdx <- elementIdx + 1
            result)

    // Combine: ::before + regular children + ::after
    let allChildren =
        (match beforeNode with | Some n -> [n] | None -> [])
        @ regularChildren
        @ (match afterNode with | Some n -> [n] | None -> [])

    {
        Element = elem
        Style = style
        ComputedValues = computed
        Children = allChildren
    }

/// Build from root with initial values
let buildFromRoot (viewportWidth: float) (viewportHeight: float) (stylesheet: StyleSheet) (root: Element) : StyledNode =
    let ctx = {
        Units.Context.defaults with
            ViewportWidth = viewportWidth
            ViewportHeight = viewportHeight
    }
    build ctx stylesheet root initialValues None None
