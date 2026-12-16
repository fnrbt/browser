/// CSS Cascade: selector matching, specificity, inheritance
module Browser.Cascade

open Browser.Dom
open Browser.CssParser
open Browser.Style


/// Specificity: (inline, ids, classes, elements)
type Specificity = int * int * int * int

/// Context for structural pseudo-class matching (sibling position)
type SiblingContext = {
    Index: int              // 0-based position among siblings
    TotalSiblings: int      // Total number of siblings
    TypeIndex: int          // 0-based position among siblings of same type
    TypeCount: int          // Total siblings of same type
    TagName: string         // Tag name for type-based matching
}

/// Position and adjacent lists at one level of ancestry. The lists are shared
/// with the traversal, not rebuilt when a selector crosses a combinator.
type AncestorSiblings = SiblingContext option * Element list * Element list

/// Context for combinator selector matching
type MatchContext = {
    Ancestors: Element list           // List of ancestors, closest first
    AncestorSiblingCtxs: AncestorSiblings list // Parallel to Ancestors, nearest first
    PrecedingSiblings: Element list   // List of preceding siblings, closest first
    FollowingSiblings: Element list   // List of following siblings, nearest first (for :has(+/~ sel))
    SiblingCtx: SiblingContext option // Sibling position info
    ChildCount: int                   // Number of children (for :empty)
    IsRoot: bool                      // Is this the root element (for :root)
    HasFocusedDescendant: bool        // Does this element have a focused descendant (for :focus-within)
    /// The shadow host of the tree whose sheet is matched (the same object as its entry in
    /// Ancestors): :host matches only it. None outside a shadow tree.
    ShadowHost: Element option
    /// 128-bit bloom filter over ancestors' classes and ids; ValueNone when
    /// ancestor bloom filtering is disabled (e.g. inside Shadow DOM for :host-context matching).
    AncestorBloom: (int64 * int64) voption
}

module Specificity =
    let inline_ = (1, 0, 0, 0)
    let zero = (0, 0, 0, 0)

    let add left right =
        let (a1, b1, c1, d1) = left
        let (a2, b2, c2, d2) = right
        (a1 + a2, b1 + b2, c1 + c2, d1 + d2)

    /// Compare two specificities, returning the higher one
    let max left right =
        let (a1, b1, c1, d1) = left
        let (a2, b2, c2, d2) = right
        if (a1, b1, c1, d1) > (a2, b2, c2, d2) then (a1, b1, c1, d1)
        else (a2, b2, c2, d2)

    let compare left right =
        let (a1, b1, c1, d1) = left
        let (a2, b2, c2, d2) = right
        if a1 <> a2 then compare a1 a2
        elif b1 <> b2 then compare b1 b2
        elif c1 <> c2 then compare c1 c2
        else compare d1 d2

/// Indexed rule with original rule index for source order
type IndexedRule = {
    Rule: CssParser.Rule
    RuleIndex: int
    OrderSlot: int
}

type IndexedStyleSheetItem = {
    Item: CssParser.StyleSheetItem
    ItemIndex: int
    OrderSlot: int
}

type CascadeOrigin =
    | UserAgent
    | User
    | Author
/// Matched declaration with specificity and source order
type MatchedDecl = {
    Property: string
    Value: Value
    Specificity: Specificity
    Order: int
    Important: bool
    /// Cascade-layer precedence index (CSS Cascade §6.1). -1 = unlayered (beats all
    /// layers for normal decls; loses to all layered !important). 0,1,2,… = layer
    /// declaration order (later layer wins for normal; earlier wins for !important).
    LayerOrder: int
    /// Origin (CSS Cascade §6.4): normal declarations rank UA < user < author;
    /// !important declarations invert to author < user < UA.
    Origin: CascadeOrigin
}

type CustomPropertyRegistration = {
    Name: string
    Syntax: string
    Inherits: bool
    InitialValue: Value option
}

/// Container query context for @container evaluation
type ContainerInfo = {
    Name: string option
    ContainerType: string
    Width: float
    Height: float
}

/// Keep precedence for comparisons and projected values for sharing between elements.
type CascadeBase = { Winners: Map<string, MatchedDecl>; Values: Map<string, Value> }
type UniversalCascade = { Physical: CascadeBase; Directional: CascadeBase; HasLogical: bool }

/// Pre-bucketed selector arm for element-only cascade matching.
type IndexedArm = {
    Rule: CssParser.Rule
    Selector: CssParser.Selector
    Specificity: Specificity
    ArmIndex: int
    RuleIndex: int
    OrderBase: int
    LayerOrder: int
    Origin: CascadeOrigin
    AncestorBloomLo: int64
    AncestorBloomHi: int64
}

/// Indexed stylesheet for fast selector matching
type IndexedStylesheet = {
    ById: Map<string, IndexedRule list>
    ByClass: Map<string, IndexedRule list>
    ByTag: Map<string, IndexedRule list>
    ByAttr: Map<string, IndexedRule list>
    ByRoot: IndexedRule list
    Universal: IndexedRule list
    ElementUniversal: IndexedRule list  // excludes flat rules folded into ElementBase
    ElementBase: UniversalCascade option
    ElemById: System.Collections.Generic.Dictionary<string, IndexedArm[]>
    ElemByClass: System.Collections.Generic.Dictionary<string, IndexedArm[]>
    ElemByTag: System.Collections.Generic.Dictionary<string, IndexedArm[]>
    ElemByAttr: System.Collections.Generic.Dictionary<string, IndexedArm[]>
    ElemByRoot: IndexedArm[]
    ElemUniversal: IndexedArm[]
    ElemScrollbarRules: IndexedRule[]
    PseudoRules: IndexedRule[]
    MediaRules: IndexedStyleSheetItem list  // Media rules need runtime evaluation
    ContainerRules: IndexedStyleSheetItem list  // Container rules need per-element evaluation
    OtherRules: IndexedStyleSheetItem list  // @supports/@layer and other nested rules
    CustomProperties: Map<string, CustomPropertyRegistration>
    /// Longhands before selector matching. Order is relative to the original declaration
    /// block; specificity, layer, origin and absolute order are supplied by the match.
    PreparedDeclarations: System.Collections.Generic.Dictionary<obj, MatchedDecl list>
    ScrollbarRules: System.Collections.Generic.Dictionary<obj, (Selector * Selector) list * (int * Declaration) list>
    /// Rules with RuleIndex < UaRuleCount are user-agent origin. The following UserRuleCount
    /// rules are user origin; remaining rules are author origin.
    UaRuleCount: int
    UserRuleCount: int
}

/// Extract the key selector (rightmost simple selector) from a selector
let rec getKeySelector (selector: CssParser.Selector) : CssParser.Selector =
    match selector with
    | CssParser.Combined (_, _, right) -> getKeySelector right
    | CssParser.WithPseudoClass (base', _) -> getKeySelector base'
    | CssParser.WithPseudoElement (base', _) -> getKeySelector base'
    | CssParser.WithAttribute (base', _, _, _) -> getKeySelector base'
    | CssParser.Compound (_, right) -> getKeySelector right  // Use rightmost part for indexing
    | other -> other

/// Get indexing keys from a selector (id, classes, tag, attr, root, or universal)
type SelectorKey =
    | IdKey of string
    | ClassKey of string
    | TagKey of string
    | AttrKey of string
    | RootKey
    | UniversalKey

/// A disjunction of necessary subject keys, not a replacement for matching.
/// A keyed base is already sufficient to admit the rule; otherwise every
/// alternative must supply a key or arbitrary subjects still need testing.
let rec getSelectorKeys (selector: CssParser.Selector) : SelectorKey list =
    match selector with
    | CssParser.Id id -> [IdKey id]
    | CssParser.Class cls -> [ClassKey cls]
    | CssParser.Element tag -> [TagKey (tag.ToLowerInvariant())]
    | CssParser.Attribute (name, _, _) -> [AttrKey (name.ToLowerInvariant())]
    | CssParser.WithPseudoClass (baseSel, CssParser.Is arms)
    | CssParser.WithPseudoClass (baseSel, CssParser.Where arms) ->
        match getSelectorKeys baseSel with
        | [UniversalKey] ->
            if arms.IsEmpty then [UniversalKey]
            else
                let keys = arms |> List.collect getSelectorKeys
                if List.contains UniversalKey keys then [UniversalKey] else List.distinct keys
        | keys -> keys
    | CssParser.WithPseudoClass (inner, CssParser.Root) ->
        match getSelectorKeys inner with
        | [UniversalKey] -> [RootKey]
        | keys -> keys
    | CssParser.WithPseudoClass (inner, _)
    | CssParser.WithPseudoElement (inner, _) -> getSelectorKeys inner
    | CssParser.WithAttribute (inner, name, _, _) ->
        match getSelectorKeys inner with
        | [UniversalKey] -> [AttrKey (name.ToLowerInvariant())]
        | keys -> keys
    | CssParser.Combined (_, _, subject) -> getSelectorKeys subject
    | CssParser.Compound (left, right) ->
        match getSelectorKeys right with
        | [UniversalKey] -> getSelectorKeys left
        | keys -> keys
    | _ -> [UniversalKey]

let bloomHash (s: string) : int64 * int64 =
    let mutable h = 2166136261L
    for i = 0 to s.Length - 1 do
        let c = s.[i]
        let b = if c >= 'A' && c <= 'Z' then int64 (int c + 32) else int64 (int c)
        h <- ((h ^^^ b) * 16777619L) &&& 0xFFFFFFFFL
    (1L <<< int (h &&& 63L), 1L <<< int ((h >>> 6) &&& 63L))

let private requiredAncestorBloom (sel: CssParser.Selector) : int64 * int64 =
    let inline merge (aLo: int64, aHi: int64) (bLo: int64, bHi: int64) = (aLo ||| bLo, aHi ||| bHi)
    let rec selfBloom s =
        match s with
        | CssParser.Id id -> bloomHash ("i:" + id)
        | CssParser.Class cls -> bloomHash ("c:" + cls)
        | CssParser.WithAttribute (inner, _, _, _)
        | CssParser.WithPseudoClass (inner, _)
        | CssParser.WithPseudoElement (inner, _) -> selfBloom inner
        | CssParser.Compound (a, b) -> merge (selfBloom a) (selfBloom b)
        | _ -> (0L, 0L)
    let rec topAncestorBloom s =
        match s with
        | CssParser.Combined (a, (CssParser.Descendant | CssParser.Child), b) ->
            merge (ancestorChainBloom a) (topAncestorBloom b)
        | CssParser.Combined (a, (CssParser.AdjacentSibling | CssParser.GeneralSibling), b) ->
            merge (topAncestorBloom a) (topAncestorBloom b)
        | _ -> (0L, 0L)
    and ancestorChainBloom s =
        match s with
        | CssParser.Combined (a, (CssParser.Descendant | CssParser.Child), b) ->
            merge (ancestorChainBloom a) (ancestorChainBloom b)
        | CssParser.Combined (a, (CssParser.AdjacentSibling | CssParser.GeneralSibling), b) ->
            merge (topAncestorBloom a) (ancestorChainBloom b)
        | other -> selfBloom other
    topAncestorBloom sel

let rec private selectorHasPseudoElement (sel: CssParser.Selector) : bool =
    match sel with
    | CssParser.WithPseudoElement (_, _) -> true
    | CssParser.Compound (a, b) -> selectorHasPseudoElement a || selectorHasPseudoElement b
    | CssParser.Combined (_, _, right) -> selectorHasPseudoElement right
    | CssParser.WithAttribute (inner, _, _, _)
    | CssParser.WithPseudoClass (inner, _) -> selectorHasPseudoElement inner
    | _ -> false

let rec selectorUsesHas (selector: CssParser.Selector) : bool =
    match selector with
    | CssParser.WithPseudoClass (_, CssParser.Has _) -> true
    | CssParser.WithPseudoClass (baseSelector, CssParser.Is selectors)
    | CssParser.WithPseudoClass (baseSelector, CssParser.Where selectors)
    | CssParser.WithPseudoClass (baseSelector, CssParser.Not selectors) ->
        selectorUsesHas baseSelector || (selectors |> List.exists selectorUsesHas)
    | CssParser.WithPseudoClass (baseSelector, _) -> selectorUsesHas baseSelector
    | CssParser.WithPseudoElement (baseSelector, _) -> selectorUsesHas baseSelector
    | CssParser.WithAttribute (baseSelector, _, _, _) -> selectorUsesHas baseSelector
    | CssParser.Compound (left, right) -> selectorUsesHas left || selectorUsesHas right
    | CssParser.Combined (left, _, right) -> selectorUsesHas left || selectorUsesHas right
    | _ -> false

let private stylesheetUsesHasCache =
    System.Collections.Generic.Dictionary<obj, bool>(HashIdentity.Reference)

let private computeStylesheetUsesHas (stylesheet: StyleSheet) : bool =
    let rec itemUsesHas item =
        match item with
        | CssParser.NormalRule rule -> rule.Selectors |> List.exists selectorUsesHas
        | CssParser.MediaRule rule -> rule.Items |> List.exists itemUsesHas
        | CssParser.SupportsRule rule -> rule.Items |> List.exists itemUsesHas
        | CssParser.LayerRule rule -> rule.Items |> List.exists itemUsesHas
        | CssParser.ContainerRule rule -> rule.Items |> List.exists itemUsesHas
        | CssParser.ScopeRule rule -> rule.Items |> List.exists itemUsesHas
        | _ -> false
    stylesheet |> List.exists itemUsesHas

let stylesheetUsesHas (stylesheet: StyleSheet) : bool =
    let key = box stylesheet
    lock stylesheetUsesHasCache (fun () ->
        match stylesheetUsesHasCache.TryGetValue key with
        | true, usesHas -> usesHas
        | false, _ ->
            let usesHas = computeStylesheetUsesHas stylesheet
            stylesheetUsesHasCache.[key] <- usesHas
            usesHas)

/// Necessary conditions on the *unchanged* target of a sibling relation. Never
/// test the current class/state of its source: a removed class can stop a match.
/// A > B ~ C additionally requires A on the shared parent of B and C.
type SiblingDependency = {
    Parent: Selector
    Source: Selector
    SourceTag: string option
    SourceAttrs: string list
    SourceUsesDefined: bool
    SourceUsesState: bool
    SourceChained: bool
    Target: Selector
    Adjacent: bool
    ReadsChildren: bool
    InvalidatesDescendants: bool
    ChainsToSibling: bool
}

let private analyzeSiblingSource (sel: Selector) : string list * bool * bool =
    let attrs = ResizeArray<string>()
    let mutable usesDefined = false
    let mutable usesState = false
    let addAttr (name: string) =
        let lower = name.ToLowerInvariant()
        if not (attrs.Contains lower) then attrs.Add lower
    let rec walkPseudo = function
        | CssParser.Defined -> usesDefined <- true
        | CssParser.Lang _ -> addAttr "lang"; addAttr "xml:lang"
        | CssParser.Link | CssParser.Visited | CssParser.AnyLink -> addAttr "href"
        | CssParser.Disabled | CssParser.Enabled -> addAttr "disabled"
        | CssParser.Required | CssParser.Optional -> addAttr "required"
        | CssParser.ReadOnly | CssParser.ReadWrite ->
            addAttr "readonly"; addAttr "disabled"; addAttr "contenteditable"
        | CssParser.PlaceholderShown -> addAttr "placeholder"; addAttr "value"
        | CssParser.Checked -> addAttr "checked"; usesState <- true
        | CssParser.Target -> addAttr "id"
        | CssParser.Is branches | CssParser.Where branches | CssParser.Not branches ->
            for b in branches do walkCompound b
        | CssParser.Has rels ->
            usesState <- true
            for _, inner in rels do walkHasInner inner
        | CssParser.Hover | CssParser.Focus | CssParser.FocusWithin | CssParser.Active
        | CssParser.FocusVisible | CssParser.Indeterminate | CssParser.Modal | CssParser.PopoverOpen | CssParser.Empty
        | CssParser.FirstChild | CssParser.LastChild | CssParser.OnlyChild
        | CssParser.FirstOfType | CssParser.LastOfType | CssParser.OnlyOfType
        | CssParser.NthChild _ | CssParser.NthLastChild _ | CssParser.NthOfType _ | CssParser.NthLastOfType _
        | CssParser.Host | CssParser.HostFn _ | CssParser.HostContext _ -> usesState <- true
        | CssParser.Root | CssParser.Scope | CssParser.UnknownPseudo _ -> ()
    and walkHasInner s =
        match s with
        | Element _ | Universal -> ()
        | Class _ -> addAttr "class"
        | Id _ -> addAttr "id"
        | Attribute (name, _, _) -> addAttr name
        | WithAttribute (inner, name, _, _) -> walkHasInner inner; addAttr name
        | WithPseudoClass (inner, p) -> walkHasInner inner; walkPseudo p
        | WithPseudoElement (inner, Slotted arg) -> walkHasInner inner; walkHasInner arg
        | WithPseudoElement (inner, _) -> walkHasInner inner
        | Compound (a, b) | Combined (a, _, b) -> walkHasInner a; walkHasInner b
    and walkCompound s =
        match s with
        | Element _ | Universal -> ()
        | Class _ -> addAttr "class"
        | Id _ -> addAttr "id"
        | Attribute (name, _, _) -> addAttr name
        | WithAttribute (inner, name, _, _) -> walkCompound inner; addAttr name
        | WithPseudoClass (inner, p) -> walkCompound inner; walkPseudo p
        | WithPseudoElement (inner, _) -> walkCompound inner
        | Compound (a, b) -> walkCompound a; walkCompound b
        | Combined (_, _, right) -> walkCompound right
    walkCompound sel
    (List.ofSeq attrs, usesDefined, usesState)

let rec private siblingSourceTag (sel: Selector) : string option =
    match sel with
    | Element tag -> Some (tag.ToLowerInvariant())
    | WithAttribute (s, _, _, _)
    | WithPseudoClass (s, _)
    | WithPseudoElement (s, _) -> siblingSourceTag s
    | Compound (a, b) ->
        match siblingSourceTag b with
        | Some _ as t -> t
        | None -> siblingSourceTag a
    | Combined (_, _, right) -> siblingSourceTag right
    | _ -> None

let rec private readsEmpty = function
    | WithPseudoClass (_, CssParser.Empty) -> true
    | WithPseudoClass (s, Is xs) | WithPseudoClass (s, Where xs) | WithPseudoClass (s, Not xs) ->
        readsEmpty s || List.exists readsEmpty xs
    | WithPseudoClass (s, _) | WithPseudoElement (s, _) | WithAttribute (s, _, _, _) -> readsEmpty s
    | Compound (a,b) | Combined (a,_,b) -> readsEmpty a || readsEmpty b
    | _ -> false

let rec private localSubject selector =
    match selector with
    | Combined (_, _, right) -> localSubject right
    | Compound (left, right) -> Compound (localSubject left, localSubject right)
    | WithAttribute (baseSel, name, op, value) -> WithAttribute (localSubject baseSel, name, op, value)
    | WithPseudoClass (baseSel, Is branches)
    | WithPseudoClass (baseSel, Where branches) ->
        WithPseudoClass (localSubject baseSel, Is (List.map localSubject branches))
    // Negation, state, :has and structural pseudos cannot safely reject a
    // candidate based on its current state. Only their positive base is required.
    | WithPseudoClass (baseSel, _) | WithPseudoElement (baseSel, _) -> localSubject baseSel
    | simple -> simple

let rec private selectorHasSiblingCombinator (sel: Selector) : bool =
    match sel with
    | Combined (left, combinator, right) ->
        combinator = AdjacentSibling
        || combinator = GeneralSibling
        || selectorHasSiblingCombinator left
        || selectorHasSiblingCombinator right
    | Compound (left, right) -> selectorHasSiblingCombinator left || selectorHasSiblingCombinator right
    | WithPseudoClass (baseSel, Is branches)
    | WithPseudoClass (baseSel, Where branches)
    | WithPseudoClass (baseSel, Not branches) ->
        selectorHasSiblingCombinator baseSel || List.exists selectorHasSiblingCombinator branches
    | WithPseudoClass (baseSel, Has rels) ->
        selectorHasSiblingCombinator baseSel
        || (rels |> List.exists (fun (c, s) ->
            c = Some AdjacentSibling || c = Some GeneralSibling || selectorHasSiblingCombinator s))
    | WithPseudoClass (baseSel, _)
    | WithPseudoElement (baseSel, _)
    | WithAttribute (baseSel, _, _, _) -> selectorHasSiblingCombinator baseSel
    | _ -> false

let private siblingDependenciesCache =
    System.Collections.Generic.Dictionary<obj, SiblingDependency list * (Selector * bool * bool) list>(HashIdentity.Reference)

let private structuralDependencies (stylesheet: StyleSheet) =
    lock siblingDependenciesCache (fun () ->
        match siblingDependenciesCache.TryGetValue (box stylesheet) with
        | true, deps -> deps
        | _ ->
            let found = ResizeArray<SiblingDependency>()
            let positions = ResizeArray<Selector * bool * bool>()
            let rec collect (inAncestor: bool) (inSibling: bool) selector =
                match selector with
                | Combined (left, combinator, right) ->
                    let isSib = combinator = AdjacentSibling || combinator = GeneralSibling
                    if isSib then
                        let parent = match left with Combined (p, Child, _) -> localSubject p | _ -> Universal
                        let sourceAttrs, sourceUsesDefined, sourceUsesState = analyzeSiblingSource left
                        found.Add
                            { Parent = parent
                              Source = localSubject left
                              SourceTag = siblingSourceTag left
                              SourceAttrs = sourceAttrs
                              SourceUsesDefined = sourceUsesDefined
                              SourceUsesState = sourceUsesState
                              SourceChained = selectorHasSiblingCombinator left
                              Target = localSubject right
                              Adjacent = combinator = AdjacentSibling
                              ReadsChildren = readsEmpty left
                              InvalidatesDescendants = inAncestor
                              ChainsToSibling = inSibling }
                    let leftInAncestor =
                        inAncestor || combinator = Child || combinator = Descendant
                    let leftInSibling =
                        inSibling || isSib
                    collect leftInAncestor leftInSibling left
                    collect inAncestor inSibling right
                | Compound (left, right) -> collect inAncestor inSibling left; collect inAncestor inSibling right
                | WithPseudoClass (baseSel, Is branches)
                | WithPseudoClass (baseSel, Where branches)
                | WithPseudoClass (baseSel, Not branches) ->
                    collect inAncestor inSibling baseSel
                    List.iter (collect inAncestor inSibling) branches
                | WithPseudoClass (baseSel, ((FirstChild | LastChild | OnlyChild | FirstOfType | LastOfType | OnlyOfType
                                             | NthChild _ | NthLastChild _ | NthOfType _ | NthLastOfType _) as p)) ->
                    positions.Add(WithPseudoClass(localSubject baseSel, p), inAncestor, inSibling)
                    collect inAncestor inSibling baseSel
                | WithPseudoClass (baseSel, Has rels) ->
                    collect inAncestor inSibling baseSel
                    for _, sel in rels do collect true false sel
                | WithPseudoClass (baseSel, _) | WithPseudoElement (baseSel, _)
                | WithAttribute (baseSel, _, _, _) -> collect inAncestor inSibling baseSel
                | _ -> ()
            let rec visit item =
                match item with
                | NormalRule r -> List.iter (collect false false) r.Selectors
                | MediaRule r -> List.iter visit r.Items
                | SupportsRule r -> List.iter visit r.Items
                | LayerRule r -> List.iter visit r.Items
                | ContainerRule r -> List.iter visit r.Items
                | ScopeRule r -> List.iter visit r.Items
                | _ -> ()
            List.iter visit stylesheet
            let deps = (found |> Seq.toList |> List.distinct), (positions |> Seq.toList |> List.distinct)
            siblingDependenciesCache.[box stylesheet] <- deps
            deps)

let stylesheetSiblingDependencies stylesheet = fst (structuralDependencies stylesheet)
let positionalSelectorsWithScope stylesheet = snd (structuralDependencies stylesheet)
let positionalSelectors stylesheet = snd (structuralDependencies stylesheet) |> List.map (fun (s, _, _) -> s)

let stylesheetUsesSiblingSelectors stylesheet = not (stylesheetSiblingDependencies stylesheet).IsEmpty

let siblingReadsChildren stylesheet = stylesheetSiblingDependencies stylesheet |> List.exists (fun d -> d.ReadsChildren)

/// Key matching a :has() anchor element (or its direct parent for `parent > *:has(...)`).
type HasAnchorKey =
    | AnchorId of string
    | AnchorClass of string
    | AnchorTag of string
    | AnchorAttr of string
    | AnchorUniversal

/// An element a :has() is attached to (its anchor): its key selector, for an anchor that only
/// a child combinator places (`.grid > *:has(...)`), the key its parent must have, and an
/// optional list of lower-cased element tags that can flip the :has().
type HasAnchor = {
    Key: HasAnchorKey
    ParentKey: HasAnchorKey option
    /// When Some key, the anchor sits behind a descendant combinator whose left side
    /// requires this key on some ancestor (e.g. `.trend-comments ul:has(...)`).
    AncestorKey: HasAnchorKey option
    /// The anchor's own selector (before `:has(...)`) so incremental invalidation can
    /// check local compound requirements (e.g. `[rpl][avatar]`, `[rpl]:is(.full-snoo-*)`).
    AnchorSelector: CssParser.Selector
    /// When Some keys, the :has() can only flip if an element matching one of these
    /// anchor keys (id/class/tag/attr) is mutated, inserted, or removed.
    InnerKeys: HasAnchorKey list option
    /// True when any top-level relative selector inside :has() uses + or ~, so a later
    /// sibling mutation can flip this anchor.
    SiblingRelative: bool
    /// True when this :has() appears left of a descendant/child combinator, so toggling
    /// the anchor can affect descendants' styles rather than only the anchor itself.
    InvalidatesDescendants: bool
}

let private anchorKeyRank = function
    | AnchorId _ -> 4
    | AnchorClass _ -> 3
    | AnchorTag _ -> 2
    | AnchorAttr _ -> 1
    | AnchorUniversal -> 0

let rec private specificAnchorKey (selector: CssParser.Selector) : HasAnchorKey option =
    // Invalidation needs one mandatory key, not one alternative from a union.
    let pick (a: HasAnchorKey option) (b: HasAnchorKey option) =
        match a, b with
        | Some ka, Some kb -> Some (if anchorKeyRank ka >= anchorKeyRank kb then ka else kb)
        | Some ka, None -> Some ka
        | None, Some kb -> Some kb
        | None, None -> None
    match selector with
    | CssParser.Id id -> Some (AnchorId id)
    | CssParser.Class cls -> Some (AnchorClass cls)
    | CssParser.Element tag -> Some (AnchorTag (tag.ToLowerInvariant()))
    | CssParser.Attribute (name, _, _) -> Some (AnchorAttr (name.ToLowerInvariant()))
    | CssParser.WithAttribute (inner, name, _, _) ->
        pick (specificAnchorKey inner) (Some (AnchorAttr (name.ToLowerInvariant())))
    | CssParser.WithPseudoClass (inner, (CssParser.Is [single] | CssParser.Where [single])) ->
        pick (specificAnchorKey inner) (specificAnchorKey single)
    | CssParser.WithPseudoClass (inner, _)
    | CssParser.WithPseudoElement (inner, _) -> specificAnchorKey inner
    | CssParser.Compound (left, right) -> pick (specificAnchorKey right) (specificAnchorKey left)
    | CssParser.Combined (_, _, right) -> specificAnchorKey right
    | _ -> None

let rec private dependsOnlyOnSelf (sel: CssParser.Selector) : bool =
    match sel with
    | CssParser.Element _ | CssParser.Id _ | CssParser.Class _ | CssParser.Universal
    | CssParser.Attribute _ -> true
    | CssParser.WithAttribute (s, _, _, _)
    | CssParser.WithPseudoElement (s, _) -> dependsOnlyOnSelf s
    | CssParser.Compound (a, b) -> dependsOnlyOnSelf a && dependsOnlyOnSelf b
    | CssParser.WithPseudoClass (s, p) ->
        dependsOnlyOnSelf s &&
        (match p with
         | CssParser.Hover | CssParser.Active | CssParser.Focus | CssParser.FocusVisible
         | CssParser.Checked | CssParser.Disabled | CssParser.Enabled
         | CssParser.ReadOnly | CssParser.ReadWrite | CssParser.Required | CssParser.Optional
         | CssParser.PlaceholderShown | CssParser.Link | CssParser.Visited | CssParser.AnyLink
         | CssParser.Target | CssParser.Modal | CssParser.PopoverOpen | CssParser.Defined | CssParser.Indeterminate
         | CssParser.Root | CssParser.Scope | CssParser.Lang _ -> true
         | CssParser.Not xs | CssParser.Is xs | CssParser.Where xs ->
             List.forall dependsOnlyOnSelf xs
         | _ -> false)
    | _ -> false

let rec private mandatoryInnerKey (sel: CssParser.Selector) : HasAnchorKey option =
    let pick (a: HasAnchorKey option) (b: HasAnchorKey option) =
        match a, b with
        | Some ka, Some kb -> Some (if anchorKeyRank ka >= anchorKeyRank kb then ka else kb)
        | Some ka, None -> Some ka
        | None, Some kb -> Some kb
        | None, None -> None
    match sel with
    | CssParser.Id id -> Some (AnchorId id)
    | CssParser.Class cls -> Some (AnchorClass cls)
    | CssParser.Element tag -> Some (AnchorTag (tag.ToLowerInvariant()))
    | CssParser.Attribute (name, _, _) -> Some (AnchorAttr (name.ToLowerInvariant()))
    | CssParser.WithAttribute (inner, name, _, _) ->
        pick (mandatoryInnerKey inner) (Some (AnchorAttr (name.ToLowerInvariant())))
    | CssParser.WithPseudoClass (inner, (CssParser.Is [single] | CssParser.Where [single])) ->
        pick (mandatoryInnerKey inner) (mandatoryInnerKey single)
    | CssParser.WithPseudoClass (inner, _)
    | CssParser.WithPseudoElement (inner, _) -> mandatoryInnerKey inner
    | CssParser.Compound (left, right) -> pick (mandatoryInnerKey right) (mandatoryInnerKey left)
    | _ -> None

let rec private selectorInnerKeys (sel: CssParser.Selector) : HasAnchorKey list option =
    let combineAll (branches: CssParser.Selector list) =
        let rec loop acc items =
            match items with
            | [] -> Some (List.distinct acc)
            | b :: rest ->
                match selectorInnerKeys b with
                | Some keys -> loop (acc @ keys) rest
                | None -> None
        loop [] branches
    match sel with
    | CssParser.Combined (left, combinator, right) ->
        if combinator = CssParser.AdjacentSibling then None
        else
            match selectorInnerKeys left, selectorInnerKeys right with
            | Some lk, Some rk -> Some (lk @ rk)
            | _ -> None
    | CssParser.WithPseudoClass (CssParser.Universal, (CssParser.Is branches | CssParser.Where branches))
        when not branches.IsEmpty && dependsOnlyOnSelf sel ->
        combineAll branches
    | _ ->
        if dependsOnlyOnSelf sel then
            match mandatoryInnerKey sel with
            | Some key -> Some [key]
            | None -> None
        else None

let private hasInnerKeys (rels: (CssParser.Combinator option * CssParser.Selector) list) : HasAnchorKey list option =
    let rec loop acc items =
        match items with
        | [] -> Some (List.distinct acc)
        | (comb, sel) :: rest ->
            if comb = Some CssParser.AdjacentSibling then None
            else
                match selectorInnerKeys sel with
                | Some keys -> loop (acc @ keys) rest
                | None -> None
    loop [] rels

/// Attaches a compound base selector (the element outside `:is()`/`:where()`/`:not()`)
/// onto a branch selector when flattening nested `:has()` anchors.
let rec private attachAnchorBase (baseSel: CssParser.Selector) (sel: CssParser.Selector) =
    match baseSel, sel with
    | CssParser.Universal, _ -> sel
    | _, CssParser.Universal -> baseSel
    | _, CssParser.WithPseudoClass (b, p) -> CssParser.WithPseudoClass (attachAnchorBase baseSel b, p)
    | _, CssParser.WithPseudoElement (b, p) -> CssParser.WithPseudoElement (attachAnchorBase baseSel b, p)
    | _, CssParser.WithAttribute (b, n, op, v) -> CssParser.WithAttribute (attachAnchorBase baseSel b, n, op, v)
    | _, CssParser.Compound (l, r) -> CssParser.Compound (attachAnchorBase baseSel l, r)
    | _ -> CssParser.Compound (baseSel, sel)

/// The anchors of the :has() in a selector, or None when one can be any element.
/// `parentKey`: the key of the compound a `>` puts before this one, if any.
let rec private hasAnchorsOf (inAncestor: bool) (parentKey: HasAnchorKey option) (ancestorKey: HasAnchorKey option) (selector: CssParser.Selector) : HasAnchor list option =
    let both (a: HasAnchor list option) (b: HasAnchor list option) =
        match a, b with
        | Some x, Some y -> Some (x @ y)
        | _ -> None
    let hasSiblingCombinator (rels: (CssParser.Combinator option * CssParser.Selector) list) =
        rels |> List.exists (fun (c, _) ->
            c = Some CssParser.AdjacentSibling || c = Some CssParser.GeneralSibling)
    // The element `anchor` describes holds a :has(): its own key, the parent's for `> *`,
    // the ancestor's for `anc *`, or innerKeys as a broad key filter when unscoped.
    let anchorFor (anchor: CssParser.Selector) (innerKeys: HasAnchorKey list option) (siblingRelative: bool) =
        match specificAnchorKey anchor, parentKey, ancestorKey with
        | Some key, _, _ ->
            Some [ { Key = key; ParentKey = parentKey; AncestorKey = ancestorKey; AnchorSelector = anchor; InnerKeys = innerKeys; SiblingRelative = siblingRelative; InvalidatesDescendants = inAncestor } ]
        | None, Some parent, _ ->
            Some [ { Key = AnchorUniversal; ParentKey = Some parent; AncestorKey = ancestorKey; AnchorSelector = anchor; InnerKeys = innerKeys; SiblingRelative = siblingRelative; InvalidatesDescendants = inAncestor } ]
        | None, None, Some anc ->
            Some [ { Key = AnchorUniversal; ParentKey = None; AncestorKey = Some anc; AnchorSelector = anchor; InnerKeys = innerKeys; SiblingRelative = siblingRelative; InvalidatesDescendants = inAncestor } ]
        | None, None, None ->
            match innerKeys with
            | Some _ ->
                Some [ { Key = AnchorUniversal; ParentKey = None; AncestorKey = None; AnchorSelector = anchor; InnerKeys = innerKeys; SiblingRelative = siblingRelative; InvalidatesDescendants = inAncestor } ]
            | None -> None
    match selector with
    | CssParser.WithPseudoClass (anchor, CssParser.Has rels) ->
        both (anchorFor anchor (hasInnerKeys rels) (hasSiblingCombinator rels)) (hasAnchorsOf inAncestor parentKey ancestorKey anchor)
    | CssParser.WithPseudoClass (anchor, CssParser.Is inners)
    | CssParser.WithPseudoClass (anchor, CssParser.Where inners)
    | CssParser.WithPseudoClass (anchor, CssParser.Not inners) ->
        let rest = hasAnchorsOf inAncestor parentKey ancestorKey anchor
        if not (inners |> List.exists selectorUsesHas) then rest
        else
            let rec collect (acc: HasAnchor list option) items =
                match acc, items with
                | None, _ -> None
                | _, [] -> acc
                | _, inner :: more ->
                    if not (selectorUsesHas inner) then collect acc more
                    else
                        let innerAnchors =
                            match inner with
                            | CssParser.Combined (left, combinator, right) ->
                                let leftInAncestor = inAncestor || combinator = CssParser.Child || combinator = CssParser.Descendant
                                let leftAnchors = hasAnchorsOf leftInAncestor None None left
                                let rightAnchors =
                                    if selectorUsesHas right then
                                        let rp = if combinator = CssParser.Child then specificAnchorKey left else None
                                        let ra = if combinator = CssParser.Descendant then specificAnchorKey left else None
                                        hasAnchorsOf inAncestor rp ra (attachAnchorBase anchor right)
                                    else Some []
                                both leftAnchors rightAnchors
                            | _ ->
                                hasAnchorsOf inAncestor parentKey ancestorKey (attachAnchorBase anchor inner)
                        collect (both acc innerAnchors) more
            collect rest inners
    | CssParser.WithPseudoClass (inner, _)
    | CssParser.WithPseudoElement (inner, _)
    | CssParser.WithAttribute (inner, _, _, _) -> hasAnchorsOf inAncestor parentKey ancestorKey inner
    | CssParser.Compound (left, right) -> both (hasAnchorsOf inAncestor parentKey ancestorKey left) (hasAnchorsOf inAncestor parentKey ancestorKey right)
    | CssParser.Combined (left, combinator, right) ->
        let rightParent = if combinator = CssParser.Child then specificAnchorKey left else None
        let rightAncestor = if combinator = CssParser.Descendant then specificAnchorKey left else None
        let leftInAncestor = inAncestor || combinator = CssParser.Child || combinator = CssParser.Descendant
        both (hasAnchorsOf leftInAncestor None None left) (hasAnchorsOf inAncestor rightParent rightAncestor right)
    | _ -> Some []

let private hasAnchorsCache =
    System.Collections.Generic.Dictionary<obj, HasAnchor list option>(HashIdentity.Reference)

/// The anchors of every :has() in the stylesheet (see hasAnchorsOf); None: some anchor can be any element.
let stylesheetHasAnchors (stylesheet: StyleSheet) : HasAnchor list option =
    let rec itemAnchors item =
        match item with
        | CssParser.NormalRule rule -> rule.Selectors |> List.map (hasAnchorsOf false None None)
        | CssParser.MediaRule rule -> rule.Items |> List.collect itemAnchors
        | CssParser.SupportsRule rule -> rule.Items |> List.collect itemAnchors
        | CssParser.LayerRule rule -> rule.Items |> List.collect itemAnchors
        | CssParser.ContainerRule rule -> rule.Items |> List.collect itemAnchors
        | CssParser.ScopeRule rule -> rule.Items |> List.collect itemAnchors
        | _ -> []
    lock hasAnchorsCache (fun () ->
        match hasAnchorsCache.TryGetValue (box stylesheet) with
        | true, anchors -> anchors
        | _ ->
            let all = stylesheet |> List.collect itemAnchors
            let anchors =
                if all |> List.exists Option.isNone then None
                else Some (all |> List.collect Option.get |> List.distinct)
            hasAnchorsCache.[box stylesheet] <- anchors
            anchors)

/// Precomputed attribute/pseudo features read by selectors and declarations in a stylesheet,
/// partitioned into self-matching features vs ancestor-side features (used for subtree invalidation).
type SelectorFeatures = {
    UsesDefined: bool
    UsesStyleAttr: bool
    DescendantUsesDefined: bool
    DescendantDefinedSelectors: CssParser.Selector list option
    DescendantUsesStyleAttr: bool
    DescendantStyleSelectors: CssParser.Selector list option
    HostContextAttrs: System.Collections.Generic.HashSet<string>
    HostContextUsesDefined: bool
    HostContextUsesStyle: bool
    Attributes: System.Collections.Generic.HashSet<string>
    DescendantAttributes: System.Collections.Generic.HashSet<string>
}

let private selectorFeaturesCache =
    System.Collections.Generic.Dictionary<obj, SelectorFeatures>(HashIdentity.Reference)

let rec private localCompoundUsesStyle (sel: CssParser.Selector) : bool =
    let rec usesAnyStyle (s: CssParser.Selector) =
        match s with
        | CssParser.Attribute (name, _, _) -> name.ToLowerInvariant() = "style"
        | CssParser.WithAttribute (inner, name, _, _) ->
            name.ToLowerInvariant() = "style" || usesAnyStyle inner
        | CssParser.WithPseudoClass (inner, pseudo) ->
            let pseudoUses =
                match pseudo with
                | CssParser.Not sels | CssParser.Is sels | CssParser.Where sels ->
                    sels |> List.exists usesAnyStyle
                | CssParser.Has items ->
                    items |> List.exists (fun (_, item) -> usesAnyStyle item)
                | CssParser.HostFn innerSel -> usesAnyStyle innerSel
                | _ -> false
            pseudoUses || usesAnyStyle inner
        | CssParser.WithPseudoElement (inner, _) -> usesAnyStyle inner
        | CssParser.Compound (a, b) -> usesAnyStyle a || usesAnyStyle b
        | CssParser.Combined (l, _, r) -> usesAnyStyle l || usesAnyStyle r
        | _ -> false
    match sel with
    | CssParser.Combined (_, _, right) -> localCompoundUsesStyle right
    | other -> usesAnyStyle other

let rec private stripStyleAttrConstraints (sel: CssParser.Selector) : CssParser.Selector =
    match sel with
    | CssParser.Attribute (name, _, _) when name.ToLowerInvariant() = "style" ->
        CssParser.Universal
    | CssParser.WithAttribute (inner, name, op, v) ->
        let inner' = stripStyleAttrConstraints inner
        if name.ToLowerInvariant() = "style" then inner'
        else CssParser.WithAttribute (inner', name, op, v)
    | CssParser.Compound (a, b) ->
        CssParser.Compound (stripStyleAttrConstraints a, stripStyleAttrConstraints b)
    | CssParser.WithPseudoElement (inner, pe) ->
        CssParser.WithPseudoElement (stripStyleAttrConstraints inner, pe)
    | CssParser.WithPseudoClass (inner, pseudo) ->
        let inner' = stripStyleAttrConstraints inner
        match pseudo with
        | CssParser.Is sels ->
            CssParser.WithPseudoClass (inner', CssParser.Is (sels |> List.map stripStyleAttrConstraints))
        | CssParser.Where sels ->
            CssParser.WithPseudoClass (inner', CssParser.Where (sels |> List.map stripStyleAttrConstraints))
        | other -> CssParser.WithPseudoClass (inner', other)
    | CssParser.Combined (l, c, r) ->
        CssParser.Combined (stripStyleAttrConstraints l, c, stripStyleAttrConstraints r)
    | other -> other

let rec private localCompoundUsesDefined (sel: CssParser.Selector) : bool =
    let rec usesAnyDefined (s: CssParser.Selector) =
        match s with
        | CssParser.WithAttribute (inner, _, _, _) -> usesAnyDefined inner
        | CssParser.WithPseudoClass (inner, pseudo) ->
            let pseudoUses =
                match pseudo with
                | CssParser.Defined -> true
                | CssParser.Not sels | CssParser.Is sels | CssParser.Where sels ->
                    sels |> List.exists usesAnyDefined
                | CssParser.Has items ->
                    items |> List.exists (fun (_, item) -> usesAnyDefined item)
                | CssParser.HostFn innerSel -> usesAnyDefined innerSel
                | _ -> false
            pseudoUses || usesAnyDefined inner
        | CssParser.WithPseudoElement (inner, _) -> usesAnyDefined inner
        | CssParser.Compound (a, b) -> usesAnyDefined a || usesAnyDefined b
        | CssParser.Combined (l, _, r) -> usesAnyDefined l || usesAnyDefined r
        | _ -> false
    match sel with
    | CssParser.Combined (_, _, right) -> localCompoundUsesDefined right
    | other -> usesAnyDefined other

let stylesheetSelectorFeatures (stylesheet: StyleSheet) : SelectorFeatures =
    lock selectorFeaturesCache (fun () ->
        match selectorFeaturesCache.TryGetValue (box stylesheet) with
        | true, features -> features
        | _ ->
            let attributes = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
            let descAttributes = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
            let hostContextAttrs = System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)
            let mutable usesDefined = false
            let mutable usesStyleAttr = false
            let mutable descUsesDefined = false
            let mutable descUsesStyleAttr = false
            let mutable hostContextUsesDefined = false
            let mutable hostContextUsesStyle = false
            let addAttr (inAncestorSide: bool) (inHostContext: bool) (name: string) =
                let lower = name.ToLowerInvariant()
                attributes.Add lower |> ignore
                if lower = "style" then usesStyleAttr <- true
                if inAncestorSide then
                    descAttributes.Add lower |> ignore
                    if lower = "style" then descUsesStyleAttr <- true
                if inHostContext then
                    hostContextAttrs.Add lower |> ignore
                    if lower = "style" then hostContextUsesStyle <- true
            let rec collectDeclAttrs (v: CssParser.Value) =
                let rec walkCvs (cvs: CssParser.ComponentValue list) =
                    for cv in cvs do
                        match cv with
                        | CssParser.CvFunction (fn, args) ->
                            if fn.Equals("attr", System.StringComparison.OrdinalIgnoreCase) then
                                match args |> List.tryPick (function CssParser.CvIdent name -> Some name | _ -> None) with
                                | Some name -> addAttr false false name
                                | None -> ()
                            walkCvs args
                        | CssParser.CvBlock (_, inner) -> walkCvs inner
                        | _ -> ()
                match v with
                | CssParser.Keyword s ->
                    let mutable idx = s.IndexOf("attr(", System.StringComparison.OrdinalIgnoreCase)
                    while idx >= 0 do
                        let start = idx + 5
                        let closeIdx = s.IndexOf(')', start)
                        if closeIdx > start then
                            let inner = s.Substring(start, closeIdx - start).Trim()
                            let mutable endName = 0
                            while endName < inner.Length && inner.[endName] <> ' ' && inner.[endName] <> '\t' && inner.[endName] <> '\r' && inner.[endName] <> '\n' && inner.[endName] <> ',' && inner.[endName] <> ')' do
                                endName <- endName + 1
                            let name = inner.Substring(0, endName)
                            if name <> "" then addAttr false false name
                        idx <- s.IndexOf("attr(", start, System.StringComparison.OrdinalIgnoreCase)
                | CssParser.Unresolved cvs
                | CssParser.PendingShorthand (_, cvs) -> walkCvs cvs
                | CssParser.WithUrlBase (_, inner) -> collectDeclAttrs inner
                | _ -> ()
            let descStyleSelectors = ResizeArray<CssParser.Selector>()
            let mutable descStyleTooMany = false
            let addDescStyleSelector (candidate: CssParser.Selector) =
                if not descStyleTooMany && localCompoundUsesStyle candidate then
                    let stripped = stripStyleAttrConstraints (localSubject candidate)
                    let mutable seen = false
                    for i = 0 to descStyleSelectors.Count - 1 do
                        if descStyleSelectors.[i] = stripped then seen <- true
                    if not seen then
                        if descStyleSelectors.Count >= 128 then descStyleTooMany <- true
                        else descStyleSelectors.Add stripped
            let descDefinedSelectors = ResizeArray<CssParser.Selector>()
            let mutable descDefinedTooMany = false
            let addDescDefinedSelector (candidate: CssParser.Selector) =
                if not descDefinedTooMany && localCompoundUsesDefined candidate then
                    let subj = localSubject candidate
                    let mutable seen = false
                    for i = 0 to descDefinedSelectors.Count - 1 do
                        if descDefinedSelectors.[i] = subj then seen <- true
                    if not seen then
                        if descDefinedSelectors.Count >= 256 then descDefinedTooMany <- true
                        else descDefinedSelectors.Add subj
            let rec walkSel (inAncestorSide: bool) (inHostContext: bool) (sel: CssParser.Selector) =
                match sel with
                | CssParser.Element _ | CssParser.Universal -> ()
                | CssParser.Class _ -> addAttr inAncestorSide inHostContext "class"
                | CssParser.Id _ -> addAttr inAncestorSide inHostContext "id"
                | CssParser.Attribute (name, _, _) -> addAttr inAncestorSide inHostContext name
                | CssParser.WithAttribute (inner, name, _, _) ->
                    walkSel inAncestorSide inHostContext inner
                    addAttr inAncestorSide inHostContext name
                | CssParser.Compound (left, right) ->
                    walkSel inAncestorSide inHostContext left
                    walkSel inAncestorSide inHostContext right
                | CssParser.Combined (left, (CssParser.Descendant | CssParser.Child), right) ->
                    if not inHostContext then
                        addDescStyleSelector left
                        addDescDefinedSelector left
                    walkSel true inHostContext left
                    walkSel inAncestorSide inHostContext right
                | CssParser.Combined (left, (CssParser.AdjacentSibling | CssParser.GeneralSibling), right) ->
                    if inAncestorSide && not inHostContext then
                        addDescStyleSelector left
                        addDescDefinedSelector left
                    walkSel inAncestorSide inHostContext left
                    walkSel inAncestorSide inHostContext right
                | CssParser.WithPseudoElement (inner, CssParser.Slotted arg) ->
                    walkSel inAncestorSide inHostContext inner
                    walkSel inAncestorSide inHostContext arg
                | CssParser.WithPseudoElement (inner, _) ->
                    walkSel inAncestorSide inHostContext inner
                | CssParser.WithPseudoClass (inner, pseudo) ->
                    walkSel inAncestorSide inHostContext inner
                    match pseudo with
                    | CssParser.Defined ->
                        usesDefined <- true
                        if inAncestorSide then descUsesDefined <- true
                        if inHostContext then hostContextUsesDefined <- true
                    | CssParser.Lang _ ->
                        addAttr inAncestorSide inHostContext "lang"
                        addAttr inAncestorSide inHostContext "xml:lang"
                    | CssParser.Link | CssParser.Visited | CssParser.AnyLink ->
                        addAttr inAncestorSide inHostContext "href"
                    | CssParser.Disabled | CssParser.Enabled ->
                        addAttr inAncestorSide inHostContext "disabled"
                    | CssParser.Required | CssParser.Optional ->
                        addAttr inAncestorSide inHostContext "required"
                    | CssParser.ReadOnly | CssParser.ReadWrite ->
                        addAttr inAncestorSide inHostContext "readonly"
                        addAttr inAncestorSide inHostContext "disabled"
                        addAttr inAncestorSide inHostContext "contenteditable"
                    | CssParser.PlaceholderShown ->
                        addAttr inAncestorSide inHostContext "placeholder"
                        addAttr inAncestorSide inHostContext "value"
                    | CssParser.Checked ->
                        addAttr inAncestorSide inHostContext "checked"
                    | CssParser.Target ->
                        addAttr inAncestorSide inHostContext "id"
                    | CssParser.HostFn s ->
                        if not inHostContext then
                            addDescStyleSelector s
                            addDescDefinedSelector s
                        walkSel true inHostContext s
                    | CssParser.HostContext s -> walkSel true true s
                    | CssParser.Is xs | CssParser.Where xs | CssParser.Not xs ->
                        for x in xs do walkSel inAncestorSide inHostContext x
                    | CssParser.Has rels ->
                        for _, s in rels do walkSel inAncestorSide inHostContext s
                    | _ -> ()
            let rec visit item =
                match item with
                | CssParser.NormalRule rule ->
                    for sel in rule.Selectors do walkSel false false sel
                    for decl in rule.Declarations do collectDeclAttrs decl.Value
                | CssParser.MediaRule rule -> List.iter visit rule.Items
                | CssParser.SupportsRule rule -> List.iter visit rule.Items
                | CssParser.LayerRule rule -> List.iter visit rule.Items
                | CssParser.ContainerRule rule -> List.iter visit rule.Items
                | CssParser.ScopeRule rule -> List.iter visit rule.Items
                | _ -> ()
            List.iter visit stylesheet
            let descStyleList =
                if descStyleTooMany then None
                else
                    let mutable out = []
                    for i = descStyleSelectors.Count - 1 downto 0 do
                        out <- descStyleSelectors.[i] :: out
                    Some out
            let descDefinedList =
                if descDefinedTooMany then None
                else
                    let mutable out = []
                    for i = descDefinedSelectors.Count - 1 downto 0 do
                        out <- descDefinedSelectors.[i] :: out
                    Some out
            let features = {
                UsesDefined = usesDefined
                UsesStyleAttr = usesStyleAttr
                DescendantUsesDefined = descUsesDefined
                DescendantDefinedSelectors = descDefinedList
                DescendantUsesStyleAttr = descUsesStyleAttr
                DescendantStyleSelectors = descStyleList
                HostContextAttrs = hostContextAttrs
                HostContextUsesDefined = hostContextUsesDefined
                HostContextUsesStyle = hostContextUsesStyle
                Attributes = attributes
                DescendantAttributes = descAttributes
            }
            selectorFeaturesCache.[box stylesheet] <- features
            features)

let rec private selectorUsesRoot = function
    | CssParser.WithPseudoClass (_, CssParser.Root) -> true
    | CssParser.WithPseudoClass (s, (CssParser.Is xs | CssParser.Where xs | CssParser.Not xs)) ->
        selectorUsesRoot s || List.exists selectorUsesRoot xs
    | CssParser.WithPseudoClass (s, CssParser.Has rels) ->
        selectorUsesRoot s || (rels |> List.exists (fun (_, inner) -> selectorUsesRoot inner))
    | CssParser.WithPseudoClass (s, _)
    | CssParser.WithPseudoElement (s, _)
    | CssParser.WithAttribute (s, _, _, _) -> selectorUsesRoot s
    | CssParser.Compound (a, b) | CssParser.Combined (a, _, b) -> selectorUsesRoot a || selectorUsesRoot b
    | _ -> false

/// Extract targeted self and subtree element subjects for an incremental stylesheet diff,
/// or Error with the first disqualifying reason if a full cache clear is required.
let analyzeDeltaRules (deltaRules: StyleSheet) : Result<(HasAnchorKey * Selector) list * (HasAnchorKey * Selector) list, string> =
    let selfSubjects = ResizeArray<HasAnchorKey * Selector>()
    let subtreeSubjects = ResizeArray<HasAnchorKey * Selector>()
    let mutable ruleCount = 0
    let mutable unsafeReason : string option = None
    let isUsableAnchor = function
        | AnchorUniversal | AnchorTag ("html" | "body" | "*") -> false
        | _ -> true
    let rec extractAncestorAnchor sel =
        match specificAnchorKey sel with
        | Some key when isUsableAnchor key -> Some (key, localSubject sel)
        | _ ->
            match sel with
            | CssParser.Combined (left, (CssParser.Descendant | CssParser.Child), _) ->
                extractAncestorAnchor left
            | _ -> None
    let rec inspectSelector (sel: CssParser.Selector) =
        if unsafeReason.IsNone then
            if selectorUsesRoot sel then
                unsafeReason <- Some "root"
            else
                match specificAnchorKey sel with
                | Some key when isUsableAnchor key ->
                    selfSubjects.Add(key, localSubject sel)
                | _ ->
                    match sel with
                    | CssParser.WithPseudoClass (CssParser.Universal, (CssParser.Is arms | CssParser.Where arms)) when not arms.IsEmpty ->
                        for arm in arms do inspectSelector arm
                    | CssParser.Combined (left, (CssParser.Descendant | CssParser.Child), _) ->
                        match extractAncestorAnchor left with
                        | Some pair -> subtreeSubjects.Add pair
                        | None -> unsafeReason <- Some (CssParser.selectorProfileLabel sel)
                    | _ -> unsafeReason <- Some (CssParser.selectorProfileLabel sel)
    let rec visit item =
        if unsafeReason.IsNone then
            match item with
            | CssParser.NormalRule rule ->
                ruleCount <- ruleCount + 1
                if ruleCount > 2000 then unsafeReason <- Some "rule-count"
                else
                    for sel in rule.Selectors do
                        inspectSelector sel
            | CssParser.MediaRule rule -> List.iter visit rule.Items
            | CssParser.SupportsRule rule -> List.iter visit rule.Items
            | CssParser.ContainerRule rule -> List.iter visit rule.Items
            // First mention fixes layer precedence across the whole sheet. Adding,
            // editing or dropping even an empty block can flip unchanged rules.
            | CssParser.LayerRule _ | CssParser.LayerStatement _ -> unsafeReason <- Some "layer-order"
            | CssParser.ScopeRule rule -> List.iter visit rule.Items
            | CssParser.KeyframesRule _ | CssParser.FontFaceRule _ -> ()
            | _ -> unsafeReason <- Some "at-rule"
    List.iter visit deltaRules
    match unsafeReason with
    | Some why -> Error why
    | None -> Ok (selfSubjects |> Seq.toList |> List.distinct, subtreeSubjects |> Seq.toList |> List.distinct)

let private rawDescriptorValue (v: Value) =
    match v with
    | Keyword s -> s.Trim().Trim('"').Trim('\'')
    | Length (n, u) -> sprintf "%g%s" n u
    | Color (r, g, b, a) ->
        if a < 255uy then sprintf "rgba(%d, %d, %d, %g)" r g b (float a / 255.0)
        else sprintf "rgb(%d, %d, %d)" r g b
    | CurrentColor -> "currentcolor"
    | _ -> ""

let private propertyRegistrationFromRule (rule: CssParser.PropertyRule) : CustomPropertyRegistration option =
    if not (rule.Name.StartsWith("--")) then None
    else
        let get prop =
            rule.Declarations
            |> List.tryFindBack (fun d -> d.Property = prop)
            |> Option.map (fun d -> d.Value)
        let syntax =
            get "syntax"
            |> Option.map rawDescriptorValue
            |> Option.defaultValue "*"
        let inherits =
            match get "inherits" |> Option.map rawDescriptorValue with
            | Some s when s.Equals("false", System.StringComparison.OrdinalIgnoreCase) -> false
            | Some s when s.Equals("true", System.StringComparison.OrdinalIgnoreCase) -> true
            | _ -> true
        let initialValue = get "initial-value"
        Some {
            Name = rule.Name
            Syntax = syntax
            Inherits = inherits
            InitialValue = initialValue
        }

let extractCustomPropertyRegistrations (stylesheet: CssParser.StyleSheet) : Map<string, CustomPropertyRegistration> =
    let rec collect items =
        items
        |> List.collect (function
            | CssParser.PropertyRule pr ->
                match propertyRegistrationFromRule pr with
                | Some reg -> [reg]
                | None -> []
            | CssParser.MediaRule mr -> collect mr.Items
            | CssParser.SupportsRule sr -> collect sr.Items
            | CssParser.LayerRule lr -> collect lr.Items
            | CssParser.ContainerRule cr -> collect cr.Items
            | CssParser.ScopeRule sc -> collect sc.Items
            | _ -> [])
    collect stylesheet
    |> List.fold (fun acc reg -> Map.add reg.Name reg acc) Map.empty

let private originForRuleIndex uaRuleCount userRuleCount ruleIndex =
    if ruleIndex < uaRuleCount then UserAgent
    elif ruleIndex < uaRuleCount + userRuleCount then User
    else Author

// A top-level item's declarations and its nested rules share this source-order range.
let private itemOrderStride = 100000

let rec private pseudoElementSubject pseudoElem = function
    | WithPseudoElement (subject, pe) when pe = pseudoElem -> Some subject
    | Combined (left, comb, right) ->
        pseudoElementSubject pseudoElem right |> Option.map (fun subject -> Combined (left, comb, subject))
    | _ -> None

let private scrollbarRule (rule: CssParser.Rule) =
    let selectors = rule.Selectors |> List.choose (fun sel -> pseudoElementSubject WebKitScrollbar sel |> Option.map (fun subject -> sel, subject))
    if selectors.IsEmpty then None
    else
        let declarations =
            rule.Declarations |> List.indexed |> List.filter (fun (_, decl) -> decl.Property = "display")
        if declarations.IsEmpty then None else Some (selectors, declarations)

let private preparedRuleCache =
    System.Collections.Generic.Dictionary<obj, MatchedDecl list * ((Selector * Selector) list * (int * Declaration) list) option>(HashIdentity.Reference)

let private buildStylesheetIndex (prepareRule: CssParser.Rule -> MatchedDecl list) prepareBase (computeSpecificity: Selector -> Specificity) (stylesheet: StyleSheet) (uaRuleCount: int) (userRuleCount: int) : IndexedStylesheet =
    let byId = System.Collections.Generic.Dictionary<string, IndexedRule list>(System.StringComparer.Ordinal)
    let byClass = System.Collections.Generic.Dictionary<string, IndexedRule list>(System.StringComparer.Ordinal)
    let byTag = System.Collections.Generic.Dictionary<string, IndexedRule list>(System.StringComparer.Ordinal)
    let byAttr = System.Collections.Generic.Dictionary<string, IndexedRule list>(System.StringComparer.Ordinal)
    let addBucket (dict: System.Collections.Generic.Dictionary<string, 'a list>) (k: string) (item: 'a) =
        match dict.TryGetValue k with
        | true, existing -> dict.[k] <- item :: existing
        | _ -> dict.[k] <- [item]
    let toRevMap (dict: System.Collections.Generic.Dictionary<string, 'a list>) =
        dict |> Seq.map (fun kv -> kv.Key, List.rev kv.Value) |> Map.ofSeq
    let elemByIdRa = System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>(System.StringComparer.Ordinal)
    let elemByClassRa = System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>(System.StringComparer.Ordinal)
    let elemByTagRa = System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>(System.StringComparer.Ordinal)
    let elemByAttrRa = System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>(System.StringComparer.Ordinal)
    let elemByRoot = ResizeArray<IndexedArm>()
    let elemUniversal = ResizeArray<IndexedArm>()
    let elemScrollbarRules = ResizeArray<IndexedRule>()
    let pseudoRules = ResizeArray<IndexedRule>()
    let addArmBucket (dict: System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>) (k: string) (arm: IndexedArm) =
        match dict.TryGetValue k with
        | true, ra -> ra.Add arm
        | _ ->
            let ra = ResizeArray<IndexedArm>()
            ra.Add arm
            dict.[k] <- ra
    let toArmDict (src: System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>) =
        let dst = System.Collections.Generic.Dictionary<string, IndexedArm[]>(System.StringComparer.Ordinal)
        for KeyValue(k, ra) in src do dst.[k] <- ra.ToArray()
        dst
    let byRoot = ResizeArray<IndexedRule>()
    let mutable universal = []
    let mutable elementUniversal = []
    let unconditional = ResizeArray<MatchedDecl>()
    let mutable mediaRules = []
    let mutable containerRules = []
    let mutable otherRules = []
    let customProperties = extractCustomPropertyRegistrations stylesheet
    let mutable ruleIndex = 0
    let prepared = System.Collections.Generic.Dictionary<obj, MatchedDecl list>(HashIdentity.Reference)
    let scrollbarRules = System.Collections.Generic.Dictionary<obj, (Selector * Selector) list * (int * Declaration) list>(HashIdentity.Reference)
    let rec prepareItem item =
        match item with
        | CssParser.NormalRule rule ->
            let key = box rule
            if not (prepared.ContainsKey key) then
                let decls, scrollbar =
                    let hit =
                        lock preparedRuleCache (fun () ->
                            match preparedRuleCache.TryGetValue key with
                            | true, v -> ValueSome v
                            | _ -> ValueNone)
                    match hit with
                    | ValueSome v -> v
                    | ValueNone ->
                        let v = prepareRule rule, scrollbarRule rule
                        lock preparedRuleCache (fun () ->
                            if preparedRuleCache.Count > 65536 then preparedRuleCache.Clear()
                            preparedRuleCache.[key] <- v)
                        v
                prepared.[key] <- decls
                match scrollbar with
                | Some s -> scrollbarRules.[key] <- s
                | None -> ()
        | CssParser.MediaRule mr -> List.iter prepareItem mr.Items
        | CssParser.SupportsRule sr -> List.iter prepareItem sr.Items
        | CssParser.LayerRule lr -> List.iter prepareItem lr.Items
        | CssParser.ContainerRule cr -> List.iter prepareItem cr.Items
        | _ -> ()

    let mutable ruleIndex = 0
    let mutable orderSlot = 0
    let rec countNestedRules (item: CssParser.StyleSheetItem) =
        match item with
        | CssParser.NormalRule _ -> 1
        | CssParser.MediaRule mr -> mr.Items |> List.sumBy countNestedRules
        | CssParser.SupportsRule sr -> sr.Items |> List.sumBy countNestedRules
        | CssParser.LayerRule lr -> lr.Items |> List.sumBy countNestedRules
        | CssParser.ContainerRule cr -> cr.Items |> List.sumBy countNestedRules
        | _ -> 0
    let ruleOrderStride = 1000
    for cssRule in stylesheet do
        prepareItem cssRule
        match cssRule with
        | CssParser.NormalRule rule ->
            let indexedRule = { Rule = rule; RuleIndex = ruleIndex; OrderSlot = orderSlot }
            let origin = originForRuleIndex uaRuleCount userRuleCount ruleIndex
            let orderBase = orderSlot * ruleOrderStride
            let hasScrollbar = scrollbarRules.ContainsKey(box rule)
            if hasScrollbar then elemScrollbarRules.Add indexedRule
            // These arms have no keyed bucket. Every ordinary element matches with
            // exactly zero specificity; pseudo-element matching still uses Universal.
            let hoist =
                not hasScrollbar &&
                List.exists (function CssParser.Universal -> true | _ -> false) rule.Selectors &&
                (rule.Selectors |> List.forall (function
                    | CssParser.Universal -> true
                    | CssParser.WithPseudoElement (CssParser.Universal, _) -> true
                    | _ -> false))
            if hoist then
                for d in prepared.[box rule] do
                    unconditional.Add { d with Order = orderBase + d.Order; Origin = origin }
            let mutable hasPseudo = false
            // Index by each selector's key (both rule-level and precomputed element arms)
            let mutable armIdx = 0
            for selector in rule.Selectors do
                let keys = getSelectorKeys selector
                for key in keys do
                    match key with
                    | IdKey id -> addBucket byId id indexedRule
                    | ClassKey cls -> addBucket byClass cls indexedRule
                    | TagKey tag -> addBucket byTag tag indexedRule
                    | AttrKey attr -> addBucket byAttr attr indexedRule
                    | RootKey -> byRoot.Add indexedRule
                    | UniversalKey ->
                        universal <- indexedRule :: universal
                        if not hoist then elementUniversal <- indexedRule :: elementUniversal
                if selectorHasPseudoElement selector then
                    hasPseudo <- true
                elif not hoist then
                    let ancLo, ancHi = requiredAncestorBloom selector
                    let arm = {
                        Rule = rule
                        Selector = selector
                        Specificity = computeSpecificity selector
                        ArmIndex = armIdx
                        RuleIndex = ruleIndex
                        OrderBase = orderBase
                        LayerOrder = -1
                        Origin = origin
                        AncestorBloomLo = ancLo
                        AncestorBloomHi = ancHi
                    }
                    for key in keys do
                        match key with
                        | IdKey id -> addArmBucket elemByIdRa id arm
                        | ClassKey cls -> addArmBucket elemByClassRa cls arm
                        | TagKey tag -> addArmBucket elemByTagRa tag arm
                        | AttrKey attr -> addArmBucket elemByAttrRa attr arm
                        | RootKey -> elemByRoot.Add arm
                        | UniversalKey -> elemUniversal.Add arm
                armIdx <- armIdx + 1
            if hasPseudo then pseudoRules.Add indexedRule
            ruleIndex <- ruleIndex + 1
            orderSlot <- orderSlot + 1
        | CssParser.MediaRule _ as mr ->
            mediaRules <- { Item = mr; ItemIndex = ruleIndex; OrderSlot = orderSlot } :: mediaRules
            ruleIndex <- ruleIndex + 1
            orderSlot <- orderSlot + max 1 (countNestedRules cssRule)
        | CssParser.ContainerRule _ as cr ->
            containerRules <- { Item = cr; ItemIndex = ruleIndex; OrderSlot = orderSlot } :: containerRules
            ruleIndex <- ruleIndex + 1
            orderSlot <- orderSlot + max 1 (countNestedRules cssRule)
        | CssParser.SupportsRule _ as item ->
            // These can expand to normal rules, but may require runtime feature/query
            // evaluation. Keep them as a source-ordered fallback bucket.
            otherRules <- { Item = item; ItemIndex = ruleIndex; OrderSlot = orderSlot } :: otherRules
            ruleIndex <- ruleIndex + 1
            orderSlot <- orderSlot + max 1 (countNestedRules cssRule)
        | CssParser.LayerRule _ as item ->
            // These can expand to normal rules, but may require runtime feature/query
            // evaluation. Keep them as a source-ordered fallback bucket.
            otherRules <- { Item = item; ItemIndex = ruleIndex; OrderSlot = orderSlot } :: otherRules
            ruleIndex <- ruleIndex + 1
            orderSlot <- orderSlot + max 1 (countNestedRules cssRule)
        | CssParser.LayerStatement _ as item ->
            // Statement-form @layer a, b, c; carries no decls but pre-declares layer
            // order; keep it in source position so computeLayerOrders can register names.
            otherRules <- { Item = item; ItemIndex = ruleIndex; OrderSlot = orderSlot } :: otherRules
            ruleIndex <- ruleIndex + 1
            orderSlot <- orderSlot + 1
        | _ ->
            ruleIndex <- ruleIndex + 1
            orderSlot <- orderSlot + 1

    {
        ById = toRevMap byId
        ByClass = toRevMap byClass
        ByTag = toRevMap byTag
        ByAttr = toRevMap byAttr
        ByRoot = List.ofSeq byRoot
        Universal = List.rev universal
        ElementUniversal = List.rev elementUniversal
        ElementBase = if unconditional.Count = 0 then None else Some (prepareBase (List.ofSeq unconditional))
        ElemById = toArmDict elemByIdRa
        ElemByClass = toArmDict elemByClassRa
        ElemByTag = toArmDict elemByTagRa
        ElemByAttr = toArmDict elemByAttrRa
        ElemByRoot = elemByRoot.ToArray()
        ElemUniversal = elemUniversal.ToArray()
        ElemScrollbarRules = elemScrollbarRules.ToArray()
        PseudoRules = pseudoRules.ToArray()
        MediaRules = List.rev mediaRules
        ContainerRules = List.rev containerRules
        OtherRules = List.rev otherRules
        CustomProperties = customProperties
        PreparedDeclarations = prepared
        ScrollbarRules = scrollbarRules
        UaRuleCount = uaRuleCount
        UserRuleCount = userRuleCount
    }


/// Number of leading rules in the document stylesheet that come from the user-agent sheet.
/// The following documentUserRuleCount rules, if any, are user origin. Single-threaded;
/// reset per document.
let mutable documentUaRuleCount = 0
let mutable documentUserRuleCount = 0

/// Whether any rule in the stylesheet sets `display: contents` (recursing into
/// nested at-rules). Used to gate the display:contents child-hoist so pages that
/// never use the feature pay nothing. (Inline-only display:contents — with no CSS
/// rule — is not detected here; it is rare.)
let stylesheetUsesDisplayContents (sheet: StyleSheet) : bool =
    let declSetsContents (d: CssParser.Declaration) =
        d.Property = "display" && (match d.Value with Keyword "contents" -> true | _ -> false)
    let rec scan (items: CssParser.StyleSheetItem list) =
        items |> List.exists (fun item ->
            match item with
            | CssParser.NormalRule r -> r.Declarations |> List.exists declSetsContents
            | CssParser.MediaRule m -> scan m.Items
            | CssParser.SupportsRule s -> scan s.Items
            | CssParser.LayerRule l -> scan l.Items
            | CssParser.ContainerRule c -> scan c.Items
            | CssParser.ScopeRule sc -> scan sc.Items
            | _ -> false)
    scan sheet

/// Descriptor for an @font-face rule
type FontFaceDescriptor = {
    Family: string
    Src: string
    Weight: int     // for a `font-weight` range (e.g. `100 900`), the lower bound
    WeightMax: int  // upper bound of the weight range; = Weight for a single weight
    Style: string  // "normal" or "italic"
    UnicodeRanges: (int * int) list
}

let private parseHexInt (s: string) : int option =
    match System.Int32.TryParse(s, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture) with
    | true, v -> Some v
    | _ -> None

let private parseUnicodeRangePart (part: string) : (int * int) option =
    let p = part.Trim()
    if p.Length < 2 || not (p.StartsWith("U", System.StringComparison.OrdinalIgnoreCase)) then
        None
    else
        let bodyStart = if p.Length >= 2 && p.[1] = '+' then 2 else 1
        let body = p.Substring(bodyStart).Trim()
        if body.Length = 0 then
            None
        elif body.Contains("?") then
            let lo = body.Replace("?", "0")
            let hi = body.Replace("?", "F")
            match parseHexInt lo, parseHexInt hi with
            | Some a, Some b -> Some (max 0 a, min 0x10FFFF b)
            | _ -> None
        else
            match body.Split([|'-'|], 2, System.StringSplitOptions.TrimEntries) with
            | [| single |] ->
                parseHexInt single |> Option.map (fun cp -> (max 0 cp, min 0x10FFFF cp))
            | [| lo; hi |] ->
                match parseHexInt lo, parseHexInt hi with
                | Some a, Some b when a <= b -> Some (max 0 a, min 0x10FFFF b)
                | Some a, Some b -> Some (max 0 b, min 0x10FFFF a)
                | _ -> None
            | _ -> None

let parseUnicodeRanges (value: string) : (int * int) list =
    value.Split([|','|], System.StringSplitOptions.RemoveEmptyEntries)
    |> Array.choose parseUnicodeRangePart
    |> Array.toList

/// Extract all font URLs from a @font-face `src:` descriptor (in source order).
/// CSS allows multiple `url(...) format("woff2"), url(...) format("woff")`
/// items separated by commas; browsers walk the list and use the first
/// format they can decode. We only support OpenType/TrueType today, so
/// callers prefer .ttf/.otf URLs over the woff/woff2 ones we'd fail to load.
let extractFontUrls (src: string) : string list =
    let s = src.Trim()
    let urls = ResizeArray<string>()
    let mutable i = 0
    while i < s.Length do
        let idx = s.IndexOf("url(", i)
        if idx < 0 then i <- s.Length
        else
            let start = idx + 4
            let mutable endIdx = start
            let mutable depth = 0
            let mutable found = false
            while endIdx < s.Length && not found do
                if s.[endIdx] = '(' then depth <- depth + 1; endIdx <- endIdx + 1
                elif s.[endIdx] = ')' then
                    if depth = 0 then found <- true
                    else depth <- depth - 1; endIdx <- endIdx + 1
                else endIdx <- endIdx + 1
            let urlPart = s.Substring(start, endIdx - start).Trim().Trim(''', '"')
            if urlPart.Length > 0 then urls.Add(urlPart)
            i <- endIdx + 1
    List.ofSeq urls

/// Back-compat single-URL extractor — returns the first url(). Prefer
/// extractFontUrls + format-aware selection at the call site.
let extractFontUrl (src: string) : string option =
    extractFontUrls src |> List.tryHead

/// Score a URL by file-extension preference. Lower is better; -1 = unsupported.
let fontUrlPriority (url: string) : int =
    let u = url.ToLowerInvariant()
    // strip query string for extension check
    let bare =
        let q = u.IndexOf('?')
        if q >= 0 then u.Substring(0, q) else u
    if bare.EndsWith(".woff2") then 0
    elif bare.EndsWith(".woff") then 10
    elif bare.EndsWith(".ttf") || bare.EndsWith(".otf") then 20
    elif bare.EndsWith(".eot") then 30
    elif bare.EndsWith(".svg") then 40         // SVG fonts — never supported
    else 5                                      // unknown extension; try anyway

/// Extract @font-face rules from stylesheet
let extractFontFaces (stylesheet: CssParser.StyleSheet) : FontFaceDescriptor list =
    stylesheet
    |> List.choose (function
        | CssParser.FontFaceRule ff -> Some ff
        | _ -> None)
    |> List.choose (fun ff ->
        // CSS cascade: when an @font-face block has multiple `src:` lines
        // (the classic bulletproof-syntax pattern with a `src: url(...eot)`
        // for IE6-8 followed by a multi-format `src: local("") , url(...) ,
        // ...`), the *later* declaration wins. tryFindBack returns the last
        // matching decl rather than the first.
        let get prop =
            ff.Declarations |> List.tryFindBack (fun d -> d.Property = prop)
            |> Option.bind (fun d ->
                match d.Value with
                | CssParser.Keyword s -> Some s
                | CssParser.Length (n, u) -> Some (sprintf "%g%s" n u)
                | _ -> None)
        match get "font-family", get "src" with
        | Some family, Some src ->
            let family = family.Trim().Trim(''', '"')
            // font-weight may be a single value or a range "<min> <max>" (CSS Fonts §4.3
            // for variable fonts). Parse both bounds; default 400.
            let weightMin, weightMax =
                let toNum (tok: string) =
                    match tok.Trim() with
                    | "bold" -> Some 700 | "normal" -> Some 400
                    | s -> match System.Int32.TryParse s with (true, w) -> Some w | _ -> None
                match get "font-weight" with
                | Some s ->
                    let parts = s.Trim().Split([| ' ' |], System.StringSplitOptions.RemoveEmptyEntries)
                    match parts |> Array.choose toNum with
                    | [| a |] -> a, a
                    | [| a; b |] -> (min a b), (max a b)
                    | _ -> 400, 400
                | None -> 400, 400
            let style =
                match get "font-style" with
                | Some "italic" | Some "oblique" -> "italic"
                | _ -> "normal"
            let unicodeRanges =
                get "unicode-range"
                |> Option.map parseUnicodeRanges
                |> Option.defaultValue []
            Some { Family = family; Src = src; Weight = weightMin; WeightMax = weightMax; Style = style; UnicodeRanges = unicodeRanges }
        | _ -> None)

/// A web font face to fetch and register (`webFontLoads`).
type WebFontLoad = {
    Url: string
    Family: string
    Weight: int
    Italic: bool
    /// Position in registration order: within a family/weight/style the first face is the one
    /// ordinary text uses, the others its per-glyph fallback (Fonts.registerWebFontAt).
    Rank: int
    /// One face per family, weight, style and unicode-range: a later rule with the same key is
    /// not loaded again.
    Key: string
}

/// The faces of @font-face rules to load, in registration order, for both builds (the .NET
/// browser queues them as background loads, the VM document fetches them while it processes its
/// sheets). `resolve` gives the absolute URL of a font URL, None to skip it (a blocked fetch).
///
/// The first decodable URL of each rule's `src` is used (OTF/TTF over WOFF/WOFF2; EOT and SVG
/// fonts never). A weight range (a variable font) registers the face at its bounds and at the
/// 400/700 stops inside it, so exact-weight requests hit and the nearest-weight fallback covers the
/// rest. A family/weight/style is often split across several rules by unicode-range (Google Fonts'
/// "latin", "latin-ext", "cyrillic"), each with only its subset's glyphs: one face per declared
/// range, basic Latin first so it is the face ordinary text uses while latin-ext still covers
/// characters like "ł". A sheet without unicode-range falls back to the subset named in the URL,
/// so not every non-compliant subset URL is fetched.
let webFontLoads (resolve: string -> string option) (faces: FontFaceDescriptor list) : WebFontLoad list =
    let candidates =
        faces
        |> List.collect (fun ff ->
            let urls =
                extractFontUrls ff.Src
                |> List.filter (fun u -> fontUrlPriority u < 30)
                |> List.sortBy fontUrlPriority
            match urls with
            | url :: _ ->
                match resolve url with
                | Some resolved ->
                    [ ff.Weight; ff.WeightMax; 400; 700 ]
                    |> List.filter (fun w -> w >= ff.Weight && w <= ff.WeightMax)
                    |> List.distinct
                    |> List.map (fun w -> (resolved, ff.Family, w, ff.Style = "italic", ff.UnicodeRanges))
                | None -> []
            | [] -> [])
        |> List.distinct
    let intersects lo hi ranges = ranges |> List.exists (fun (a, b) -> a <= hi && b >= lo)
    let subsetRank (url: string) =
        let u = url.ToLowerInvariant()
        if u.Contains("latin-ext") || u.Contains("-ext-") || u.Contains("-ext.") then 2
        elif u.Contains("latin") then 0
        else 1
    let rangeRank url ranges =
        if List.isEmpty ranges then subsetRank url
        elif intersects 0x0000 0x007F ranges then 0
        elif intersects 0x0080 0x024F ranges then 2
        else 1
    let rangeKey url ranges =
        if List.isEmpty ranges then "legacy:" + string (subsetRank url)
        else
            ranges
            |> List.map (fun (lo: int, hi: int) -> string lo + "-" + string hi)
            |> String.concat ","
    let seen = System.Collections.Generic.HashSet<string>()
    candidates
    |> List.sortBy (fun (resolved, _, _, _, ranges) -> rangeRank resolved ranges)
    |> List.choose (fun (resolved, family, weight, italic, ranges) ->
        let key = family.ToLowerInvariant() + "|" + string weight + "|" + (if italic then "italic" else "normal") + "|" + rangeKey resolved ranges
        if seen.Add key then Some (resolved, family, weight, italic, key) else None)
    |> List.mapi (fun rank (url, family, weight, italic, key) ->
        { Url = url; Family = family; Weight = weight; Italic = italic; Rank = rank; Key = key })

/// Extract @import URLs from stylesheet (in source order)
let extractImports (stylesheet: CssParser.StyleSheet) : (string * string option) list =
    stylesheet
    |> List.choose (function
        | CssParser.ImportRule ir -> Some (ir.Url, ir.MediaQuery)
        | _ -> None)

/// Extract full @import rules from stylesheet (in source order).
let extractImportRules (stylesheet: CssParser.StyleSheet) : CssParser.ImportRule list =
    stylesheet
    |> List.choose (function
        | CssParser.ImportRule ir -> Some ir
        | _ -> None)

/// Extract @keyframes rules into a lookup map: name -> sorted (percentage, declarations) list.
/// Recurses into nested at-rules (@media/@supports/@layer/@container/@scope) so that
/// keyframes declared inside e.g. an @supports block (common for scroll-driven
/// animations) are still found.
let extractKeyframes (stylesheet: CssParser.StyleSheet) : Map<string, (float * CssParser.Declaration list) list> =
    let rec collect (items: CssParser.StyleSheetItem list) : CssParser.KeyframesRule list =
        items |> List.collect (function
            | CssParser.KeyframesRule kr -> [kr]
            | CssParser.MediaRule mr -> collect mr.Items
            | CssParser.SupportsRule sr -> collect sr.Items
            | CssParser.LayerRule lr -> collect lr.Items
            | CssParser.ContainerRule cr -> collect cr.Items
            | CssParser.ScopeRule sc -> collect sc.Items
            | _ -> [])
    collect stylesheet
    |> List.fold (fun acc kr ->
        let frames =
            kr.Keyframes
            |> List.collect (fun kf ->
                let pcts = kf.Selectors |> List.map (function
                    | CssParser.From -> 0.0
                    | CssParser.To -> 100.0
                    | CssParser.Percentage p -> p)
                pcts |> List.map (fun pct -> (pct, kf.Declarations)))
            |> List.sortBy fst
        Map.add kr.Name frames acc
    ) Map.empty

// ============================================================================
// Style Sharing - Cache identical styles to reduce memory
// ============================================================================

/// One VM layout pass, shared by its document and shadow-scope caches. No keys or maps retained.
type StyleCacheWork = {
    mutable InputHits: int
    mutable InputMisses: int
    mutable PresentationalBypasses: int
    mutable KeyHashes: int
    mutable HashMapEntries: int
    mutable KeyEquals: int
    mutable MapEquals: int
    mutable SameMap: int
    mutable DistinctMapLeftEntries: int
    mutable InternHits: int
    mutable InternMisses: int
    mutable HitComputedEntries: int
    mutable MissComputedEntries: int
    mutable Conversions: int
}

let createStyleCacheWork () =
    { InputHits = 0; InputMisses = 0; PresentationalBypasses = 0; KeyHashes = 0; HashMapEntries = 0
      KeyEquals = 0; MapEquals = 0; SameMap = 0; DistinctMapLeftEntries = 0
      InternHits = 0; InternMisses = 0; HitComputedEntries = 0; MissComputedEntries = 0; Conversions = 0 }

let private floatOptEq (a: float option) (b: float option) =
    match a, b with
    | None, None -> true
    | Some x, Some y -> x = y
    | _ -> false

let private posSizeEq (a: (float option * float option) voption) (b: (float option * float option) voption) =
    match a, b with
    | ValueNone, ValueNone -> true
    | ValueSome (a1, a2), ValueSome (b1, b2) -> floatOptEq a1 b1 && floatOptEq a2 b2
    | _ -> false

let private contextEquals (a: Units.Context) (b: Units.Context) =
    a.FontSize = b.FontSize
    && a.RootFontSize = b.RootFontSize
    && a.LineHeight = b.LineHeight
    && a.RootLineHeight = b.RootLineHeight
    && a.ViewportWidth = b.ViewportWidth
    && a.ViewportHeight = b.ViewportHeight
    && floatOptEq a.ContainingWidth b.ContainingWidth
    && floatOptEq a.ContainingHeight b.ContainingHeight
    && posSizeEq a.PositionedContainingSize b.PositionedContainingSize
    && a.QuirksMode = b.QuirksMode
    && floatOptEq a.QueryContainerWidth b.QueryContainerWidth
    && floatOptEq a.QueryContainerHeight b.QueryContainerHeight
    && a.ChRatio = b.ChRatio
    && a.ExRatio = b.ExRatio
    && a.CapRatio = b.CapRatio
    && a.IcRatio = b.IcRatio

let private contextHash (c: Units.Context) =
    let inline fHash (x: float) = int (x * 16.0)
    let inline fOpt (o: float option) = match o with Some x -> int (x * 16.0) + 1 | None -> 0
    let mutable h = fHash c.FontSize
    h <- (h * 397) ^^^ fHash c.RootFontSize
    h <- (h * 397) ^^^ fHash c.LineHeight
    h <- (h * 397) ^^^ fHash c.RootLineHeight
    h <- (h * 397) ^^^ fHash c.ViewportWidth
    h <- (h * 397) ^^^ fHash c.ViewportHeight
    h <- (h * 397) ^^^ fOpt c.ContainingWidth
    h <- (h * 397) ^^^ fOpt c.ContainingHeight
    h <- (h * 397) ^^^ c.QuirksMode
    h <- (h * 397) ^^^ fOpt c.QueryContainerWidth
    h <- (h * 397) ^^^ fOpt c.QueryContainerHeight
    match c.PositionedContainingSize with
    | ValueNone -> h
    | ValueSome (w, ht) -> (((h * 397) ^^^ fOpt w) * 397) ^^^ fOpt ht

let private fastValueHash (v: Value) : int =
    match v with
    | Length (n, u) -> (int (n * 16.0) * 397) ^^^ hash u
    | Keyword s -> hash s
    | Color (r, g, b, a) -> (int r <<< 24) ||| (int g <<< 16) ||| (int b <<< 8) ||| int a
    | CurrentColor -> 17
    | Unresolved [] -> 31
    | Unresolved (t :: rest) -> (hash t * 397) ^^^ rest.Length
    | _ -> hash v

/// Style cache for sharing identical Style records
/// What an element's computed style is a function of, when it has no presentational attributes:
/// its parent's computed style (by identity: equal ones are one object), its tag, its cascaded
/// declarations, the unit context and the custom-property registrations (by identity).
[<CustomEquality; NoComparison>]
type ComputedStyleKey =
    { Hash: int
      Parent: Map<string, Value>
      Registrations: Map<string, CustomPropertyRegistration>
      Tag: string
      Cascaded: Map<string, Value>
      Context: Units.Context }
    member this.SameScope(o: ComputedStyleKey) =
        obj.ReferenceEquals(this.Parent, o.Parent)
        && obj.ReferenceEquals(this.Registrations, o.Registrations)
        && this.Tag = o.Tag
        && contextEquals this.Context o.Context
    override this.Equals(other: obj) =
        match other with
        | :? ComputedStyleKey as o ->
            this.Hash = o.Hash
            && this.SameScope(o)
            && this.Cascaded.Count = o.Cascaded.Count
            && (obj.ReferenceEquals(this.Cascaded, o.Cascaded) || this.Cascaded = o.Cascaded)
        | _ -> false
    override this.GetHashCode() = this.Hash

let private computeStyleKeyWithHash
    (parent: Map<string, Value>)
    (registrations: Map<string, CustomPropertyRegistration>)
    (tag: string)
    (cascaded: Map<string, Value>)
    (ctx: Units.Context)
    (cascadedHash: int)
    : ComputedStyleKey =
    let h =
        ((((System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode parent * 397) ^^^ hash tag) * 397) ^^^ contextHash ctx) * 397 ^^^ cascadedHash
    { Hash = h
      Parent = parent
      Registrations = registrations
      Tag = tag
      Cascaded = cascaded
      Context = ctx }

let private computeStyleKey
    (parent: Map<string, Value>)
    (registrations: Map<string, CustomPropertyRegistration>)
    (tag: string)
    (cascaded: Map<string, Value>)
    (ctx: Units.Context)
    : ComputedStyleKey =
    let mutable ch = cascaded.Count
    for KeyValue(k, v) in cascaded do
        ch <- ((ch * 397) ^^^ hash k) * 397 ^^^ fastValueHash v
    computeStyleKeyWithHash parent registrations tag cascaded ctx ch

/// Only the traced dictionary uses this wrapper. Count the actual dictionary operations
/// (including insertion), without replaying a lookup or retaining keys in a profiling table.
[<CustomEquality; NoComparison>]
type TracedStyleKey =
    { Key: ComputedStyleKey; WorkRef: StyleCacheWork ref }
    override this.GetHashCode() =
        let w = this.WorkRef.Value
        let width = this.Key.Cascaded.Count
        w.KeyHashes <- w.KeyHashes + 1
        w.HashMapEntries <- w.HashMapEntries + width
        this.Key.Hash
    override this.Equals(other: obj) =
        match other with
        | :? TracedStyleKey as o ->
            let w = this.WorkRef.Value
            w.KeyEquals <- w.KeyEquals + 1
            if this.Key.Hash = o.Key.Hash && this.Key.SameScope(o.Key) then
                w.MapEquals <- w.MapEquals + 1
                let left = this.Key.Cascaded
                let right = o.Key.Cascaded
                if obj.ReferenceEquals(left, right) then
                    w.SameMap <- w.SameMap + 1
                    true
                elif left.Count <> right.Count then false
                else
                    w.DistinctMapLeftEntries <- w.DistinctMapLeftEntries + left.Count
                    left = right
            else false
        | _ -> false

type StyleInputTable<'key when 'key: equality> =
    System.Collections.Generic.Dictionary<'key, Map<string, Value> * Style.Style>

type InputCache =
    | PlainInputs of StyleInputTable<ComputedStyleKey>
    | TracedInputs of StyleCacheWork ref * StyleInputTable<TracedStyleKey>

let private internStyleHash (ctx: Units.Context) (computed: Map<string, Value>) : int =
    let mutable h = System.HashCode.Combine(computed.Count, contextHash ctx)
    for KeyValue(prop, value) in computed do
        h <- ((h * 397) ^^^ hash prop) * 397 ^^^ fastValueHash value
    h

[<CustomEquality; NoComparison>]
type InternStyleKey =
    { Computed: Map<string, Value>
      Context: Units.Context
      Hash: int }
    override this.GetHashCode() = this.Hash
    override this.Equals(other: obj) =
        match other with
        | :? InternStyleKey as o ->
            this.Hash = o.Hash
            && contextEquals this.Context o.Context
            && this.Computed.Count = o.Computed.Count
            && (obj.ReferenceEquals(this.Computed, o.Computed) || this.Computed = o.Computed)
        | _ -> false

let internStyleKey (ctx: Units.Context) (computed: Map<string, Value>) : InternStyleKey =
    { Computed = computed; Context = ctx; Hash = internStyleHash ctx computed }

/// Identical computed styles are one object: the first Map seen with a given content is kept and
/// handed back for every later equal one, with its Style. Boxes and the layout cache hold computed
/// Maps for every element, and most of them are equal.
type StyleCache = {
    Cache: System.Collections.Generic.Dictionary<InternStyleKey, Map<string, Value> * Style.Style>
    /// Computed style and Style by what they are computed from, so an element whose inputs were
    /// seen before skips inheritance and the lookup by its whole computed Map.
    ByInputs: InputCache
    mutable Hits: int
    mutable Misses: int
}

let createStyleCacheWithTrace trace : StyleCache =
    {
        Cache = System.Collections.Generic.Dictionary<InternStyleKey, Map<string, Value> * Style.Style>()
        ByInputs =
            match trace with
            | None -> PlainInputs (System.Collections.Generic.Dictionary())
            | Some w -> TracedInputs (ref w, System.Collections.Generic.Dictionary())
        Hits = 0
        Misses = 0
    }

let createStyleCache () = createStyleCacheWithTrace None

let styleCacheCounts (cache: StyleCache) : int * int =
    let inputCount =
        match cache.ByInputs with
        | PlainInputs table -> table.Count
        | TracedInputs (_, table) -> table.Count
    (cache.Cache.Count, inputCount)

let prepareStyleCacheForPass (existing: StyleCache option) (trace: StyleCacheWork option) : StyleCache * bool =
    match existing with
    | Some sc ->
        let internCount, inputCount = styleCacheCounts sc
        if internCount < 16384 && inputCount < 32768 then
            match sc.ByInputs, trace with
            | PlainInputs _, None ->
                sc.Hits <- 0
                sc.Misses <- 0
                (sc, true)
            | TracedInputs (wRef, _), Some w ->
                wRef.Value <- w
                sc.Hits <- 0
                sc.Misses <- 0
                (sc, true)
            | _ -> (createStyleCacheWithTrace trace, false)
        else (createStyleCacheWithTrace trace, false)
    | None -> (createStyleCacheWithTrace trace, false)

/// The shared computed Map equal to `computed`, and its Style (computed on a miss).
let styleCacheIntern (cache: StyleCache) (ctx: Units.Context) (computed: Map<string, Value>) (compute: unit -> Style.Style) : Map<string, Value> * Style.Style =
    let key = internStyleKey ctx computed
    match cache.Cache.TryGetValue(key) with
    | true, shared ->
        cache.Hits <- cache.Hits + 1
        match cache.ByInputs with
        | TracedInputs (wRef, _) ->
            let w = wRef.Value
            w.InternHits <- w.InternHits + 1
            w.HitComputedEntries <- w.HitComputedEntries + computed.Count
        | PlainInputs _ -> ()
        shared
    | false, _ ->
        cache.Misses <- cache.Misses + 1
        match cache.ByInputs with
        | TracedInputs (wRef, _) ->
            let w = wRef.Value
            w.InternMisses <- w.InternMisses + 1
            w.MissComputedEntries <- w.MissComputedEntries + computed.Count
        | PlainInputs _ -> ()
        let shared = (computed, compute ())
        cache.Cache.[key] <- shared
        shared

/// Try to get a cached style, or compute and cache a new one
let styleCacheGetOrAdd (cache: StyleCache) (ctx: Units.Context) (computed: Map<string, Value>) (compute: unit -> Style.Style) : Style.Style =
    snd (styleCacheIntern cache ctx computed compute)

/// Get cache statistics
let styleCacheStats (cache: StyleCache) =
    (cache.Hits, cache.Misses, cache.Cache.Count)

/// Clear the cache
let styleCacheClear (cache: StyleCache) =
    cache.Cache.Clear()
    match cache.ByInputs with
    | PlainInputs inputs -> inputs.Clear()
    | TracedInputs (_, inputs) -> inputs.Clear()
    cache.Hits <- 0
    cache.Misses <- 0

// ============================================================================
// Dirty Tracking - Only restyle elements that changed
// ============================================================================

/// Unique key for an element based on its identity in the tree
type ElementKey = {
    Tag: string
    Id: string option
    Classes: string list
    Path: int list  // Index path from root
}

/// ASCII case-insensitive equality (HTML attribute names), without allocating.
let private asciiEqualsIgnoreCase (a: string) (b: string) =
    if a.Length <> b.Length then false
    else
        let mutable i = 0
        let mutable same = true
        while same && i < a.Length do
            let x = a.[i]
            let y = b.[i]
            if x <> y then
                let lx = if x >= 'A' && x <= 'Z' then char (int x + 32) else x
                let ly = if y >= 'A' && y <= 'Z' then char (int y + 32) else y
                if lx <> ly then same <- false
            i <- i + 1
        same

let private htmlAttr (key: string) (elem: Element) : string option =
    match Dom.Node.ns elem with
    | Some Dom.HTML ->
        let rec find (attrs: (string * string) list) =
            match attrs with
            | [] -> None
            | (k, v) :: rest -> if k = key || asciiEqualsIgnoreCase k key then Some v else find rest
        find (Dom.Node.attrs elem)
    | _ ->
        Dom.Node.attr key elem

let private matchesLanguageRange (language: string) (range: string) : bool =
    let lang = language.Trim().ToLowerInvariant()
    let range = range.Trim().ToLowerInvariant()
    if lang = "" || range = "" then
        false
    elif range = "*" then
        true
    elif not (range.Contains("*")) then
        lang = range || lang.StartsWith(range + "-")
    else
        let parts = range.Split([|'-'|], System.StringSplitOptions.RemoveEmptyEntries)
        if parts.Length = 0 then
            false
        else
            CssScan.matchesExtendedLanguageRange parts lang

let private classTokens (s: string) =
    s.Split([| ' '; '\t'; '\r'; '\n'; '\u000C' |], System.StringSplitOptions.RemoveEmptyEntries)

let elementBloom (elem: Element) : int64 * int64 =
    match elem with
    | Dom.Element (_, _, attrs, _) ->
        let mutable hLo = 0L
        let mutable hHi = 0L
        for k, v in attrs do
            if v <> "" then
                if k.Equals("id", System.StringComparison.OrdinalIgnoreCase) then
                    let lo, hi = bloomHash ("i:" + v)
                    hLo <- hLo ||| lo
                    hHi <- hHi ||| hi
                elif k.Equals("class", System.StringComparison.OrdinalIgnoreCase) then
                    for cls in classTokens v do
                        let lo, hi = bloomHash ("c:" + cls)
                        hLo <- hLo ||| lo
                        hHi <- hHi ||| hi
        (hLo, hHi)
    | _ -> (0L, 0L)

/// Create an element key
let makeElementKey (elem: Element) (path: int list) : ElementKey =
    {
        Tag = Dom.Node.tagName elem
        Id = htmlAttr "id" elem
        Classes =
            htmlAttr "class" elem
            |> Option.map (classTokens >> Array.toList)
            |> Option.defaultValue []
        Path = path
    }

/// Tracks style state for dirty checking
type StyleState() =
    let prevStyles = System.Collections.Generic.Dictionary<ElementKey, Style.Style>()
    let dirtyElements = System.Collections.Generic.HashSet<ElementKey>()

    /// Mark an element as dirty (needs restyling)
    member _.MarkDirty(key: ElementKey) =
        dirtyElements.Add(key) |> ignore

    /// Mark all elements as dirty (full restyle)
    member _.MarkAllDirty() =
        for key in prevStyles.Keys do
            dirtyElements.Add(key) |> ignore

    /// Check if an element needs restyling
    member _.NeedsRestyle(key: ElementKey) : bool =
        dirtyElements.Contains(key) || not (prevStyles.ContainsKey(key))

    /// Get previous style if element hasn't changed
    member _.TryGetCached(key: ElementKey) : Style.Style option =
        if dirtyElements.Contains(key) then
            None
        else
            match prevStyles.TryGetValue(key) with
            | true, style -> Some style
            | false, _ -> None

    /// Update stored style after computing
    member _.Update(key: ElementKey, style: Style.Style) =
        prevStyles.[key] <- style
        dirtyElements.Remove(key) |> ignore

    /// Clear dirty flags (call after full restyle)
    member _.ClearDirty() =
        dirtyElements.Clear()

    /// Get statistics
    member _.Stats = (prevStyles.Count, dirtyElements.Count)

/// Check if simple selector matches element (without combinators).
/// Type/element names are ASCII case-insensitive in HTML; try exact equality first
/// (the common case, no allocation) then fall back to an allocation-free ordinal-ignore-case
/// comparison so `DIV`/`<div>` and mixed-case tags match.
let matchesSimple (elem: Node) (tag: string) : bool =
    let t = Dom.Node.tagName elem
    t = tag || System.String.Equals(t, tag, System.StringComparison.OrdinalIgnoreCase)

/// Check if attribute selector matches
let private matchesAttribute (elem: Element) (attrName: string) (op: CssParser.AttributeOp) (value: (string * bool) option) : bool =
    match htmlAttr attrName elem with
    | Some rawAttrVal ->
        // value carries the match string and a case-insensitivity flag (the `i`/`s`
        // modifier). When case-insensitive, fold both operands to lower case (invariant).
        let fold (s: string) ci = if ci then s.ToLowerInvariant() else s
        let prep v ci = (fold rawAttrVal ci, fold v ci)
        match op with
        | CssParser.AttrExists -> true  // Attribute exists
        | CssParser.AttrEquals ->
            match value with
            | Some (v, ci) -> let (a, b) = prep v ci in a = b
            | None -> false
        | CssParser.AttrStartsWith ->
            match value with
            | Some (v, ci) -> let (a, b) = prep v ci in a.StartsWith(b)
            | None -> false
        | CssParser.AttrEndsWith ->
            match value with
            | Some (v, ci) -> let (a, b) = prep v ci in a.EndsWith(b)
            | None -> false
        | CssParser.AttrContains ->
            match value with
            | Some (v, ci) -> let (a, b) = prep v ci in a.Contains(b)
            | None -> false
        | CssParser.AttrDashMatch ->
            match value with
            | Some (v, ci) -> let (a, b) = prep v ci in a = b || a.StartsWith(b + "-")
            | None -> false
        | CssParser.AttrIncludes ->
            // [attr~=v]: v is one whole item in a whitespace-separated list.
            // An empty v, or a v containing whitespace, never matches (per spec).
            match value with
            | Some (v, ci) when v <> "" && not (v |> Seq.exists System.Char.IsWhiteSpace) ->
                let (a, b) = prep v ci
                a.Split([|' '; '\t'; '\n'; '\r'; '\012'|], System.StringSplitOptions.RemoveEmptyEntries)
                |> Array.exists (fun item -> item = b)
            | _ -> false
    | None ->
        // Attribute doesn't exist - all selector types fail
        false

/// Helper to match nth patterns (used by nth-child, nth-last-child, nth-of-type, nth-last-of-type)
let matchNthPattern (pattern: CssParser.NthPattern) (pos: int) : bool =
    match pattern with
    | CssParser.NthNumber n -> pos = n
    | CssParser.NthOdd -> pos % 2 = 1
    | CssParser.NthEven -> pos % 2 = 0
    | CssParser.NthFormula (a, b) ->
        // an + b formula: check if pos = a*n + b for some non-negative n
        if a = 0 then pos = b
        elif a > 0 then (pos - b) >= 0 && (pos - b) % a = 0
        else (pos - b) <= 0 && (pos - b) % a = 0

let private hasClassToken (classes: string) (token: string) =
    let separator c = c = ' ' || c = '\n' || c = '\r' || c = '\t' || c = '\u000C'
    let rec search start =
        let i = classes.IndexOf(token, start, System.StringComparison.Ordinal)
        if i < 0 then false
        else
            let finish = i + token.Length
            if (i = 0 || separator classes.[i-1]) && (finish = classes.Length || separator classes.[finish]) then
                // Escaped whitespace in a selector is literal; it cannot span two tokens.
                let mutable j = 0
                while j < token.Length && not (separator token.[j]) do j <- j + 1
                j = token.Length
            else search (i+1)
    token.Length > 0 && search 0

/// Necessary subject keys of rules that can read the subject's pointer state.
/// Ancestor and sibling combinators match their left operand without this
/// state (see matches), whereas functional pseudos can pass it on.
let pointerStateDependencies (sheet: StyleSheet) =
    let rec reads relative state selector =
        match selector with
        | Combined (left, _, subject) -> reads relative state subject || (relative && reads relative state left)
        | Compound (a, b) -> reads relative state a || reads relative state b
        | WithPseudoElement (s, _) | WithAttribute (s, _, _, _) -> reads relative state s
        | WithPseudoClass (s, p) ->
            p = state || reads relative state s ||
            (match p with
             | Is xs | Where xs | Not xs -> List.exists (reads relative state) xs
             | Has xs -> List.exists (snd >> reads true state) xs
             | _ -> false)
        | _ -> false
    let rec unsupportedSubject = function
        | WithPseudoElement (_, UnknownPseudoElement _) -> true
        | WithPseudoElement (s, _) | WithPseudoClass (s, _) | WithAttribute (s, _, _, _)
        | Combined (_, _, s) -> unsupportedSubject s
        | Compound (a, b) -> unsupportedSubject a || unsupportedSubject b
        | _ -> false
    let mutable hover = Set.empty
    let mutable active = Set.empty
    let add selector =
        if not (unsupportedSubject selector) then
            if reads false Hover selector then
                for key in getSelectorKeys selector do hover <- Set.add key hover
            if reads false Active selector then
                for key in getSelectorKeys selector do active <- Set.add key active
    let rec visit = function
        | NormalRule rule -> List.iter add rule.Selectors
        | MediaRule rule -> List.iter visit rule.Items
        | SupportsRule rule -> List.iter visit rule.Items
        | LayerRule rule -> List.iter visit rule.Items
        | ContainerRule rule -> List.iter visit rule.Items
        | ScopeRule rule ->
            // Boundaries can affect subjects other than the boundary element.
            for boundary in [rule.Root; rule.Limit] do
                match Option.bind CssParser.tryParseSelectorList boundary with
                | Some selectors ->
                    if List.exists (reads true Hover) selectors then hover <- Set.add UniversalKey hover
                    if List.exists (reads true Active) selectors then active <- Set.add UniversalKey active
                | None -> ()
            List.iter visit rule.Items
        | _ -> ()
    List.iter visit sheet
    hover, active

let pointerStateMayAffect (keys: Set<SelectorKey>) (node: MutableDom.DomNode) =
    match node.kind with
    | MutableDom.ElementNode (tag, attrs, _, _) when MutableDom.nodeKind node = 1 && not keys.IsEmpty ->
        if Set.contains UniversalKey keys || Set.contains (TagKey (tag.ToLowerInvariant())) keys then true
        else
            // Match HTML attribute names case-insensitively, including names
            // introduced by a namespace-aware DOM operation.
            let named name matches =
                Map.exists (fun k v ->
                    (k = name || (node.namespaceKind = Dom.HTML &&
                                  System.String.Equals(k, name, System.StringComparison.OrdinalIgnoreCase))) &&
                    matches v) attrs
            named "id" (fun id -> Set.contains (IdKey id) keys) ||
            named "class" (fun value ->
                keys |> Set.exists (function ClassKey cls -> hasClassToken value cls | _ -> false))
    | _ -> false

/// Check if a simple selector matches element (for :is()/:where()/:not() arguments).
/// siblingCtx/matchCtx carry the subject element's structural position so structural
/// pseudo-classes (:nth-child, :first-child, :empty, :root, …) work inside these
/// functional pseudos; pass None/None where that context is unavailable (e.g. when
/// scanning :has() descendants, whose positions are not tracked).
/// :checked: checked checkboxes and radio buttons, selected options. The control's state is
/// under " checked" in an element projected from the live tree (MutableDom.selectorAttrs); an
/// element without it has its defaults (the checked and selected attributes).
let private matchesChecked (elem: Element) =
    let tag = Dom.Node.tagName elem
    let state flag =
        match htmlAttr " checked" elem with
        | Some v -> v = "1"
        | None -> htmlAttr flag elem |> Option.isSome
    if tag = "option" then state "selected"
    elif tag = "input" then
        let inputType = (htmlAttr "type" elem |> Option.defaultValue "").ToLowerInvariant()
        (inputType = "checkbox" || inputType = "radio") && state "checked"
    else false

let private effectiveChildCount (elem: Element) : int =
    if Dom.Node.children elem |> List.exists (function
        | Dom.Comment _ -> false
        | Dom.Text s -> not (System.String.IsNullOrWhiteSpace s)
        | _ -> true) then 1 else 0

let private isShadowHost (elem: Element) (matchCtx: MatchContext option) =
    match matchCtx with
    | Some { ShadowHost = Some host } -> obj.ReferenceEquals(host, elem)
    | _ -> false

let matchesSimpleSelectorCtx (elem: Element) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) (simpleSelector: CssParser.SimpleSelector) : bool =
    match simpleSelector with
    | CssParser.SElement tag -> matchesSimple elem tag
    | CssParser.SClass cls ->
        match htmlAttr "class" elem with
        | Some classAttr -> hasClassToken classAttr cls
        | None -> false
    | CssParser.SId id ->
        match htmlAttr "id" elem with
        | Some elemId -> elemId = id
        | None -> false
    | CssParser.SUniversal -> true
    | CssParser.SAttribute (attrName, op, value) ->
        matchesAttribute elem attrName op value
    | CssParser.SPseudoClass pseudo ->
        match pseudo with
        | CssParser.Hover ->
            match interactiveState with Some state -> state.IsHovered | None -> false
        | CssParser.Focus ->
            match interactiveState with Some state -> state.IsFocused | None -> false
        | CssParser.Active ->
            match interactiveState with Some state -> state.IsActive | None -> false
        | CssParser.Checked -> matchesChecked elem
        | CssParser.Modal -> htmlAttr " modal" elem |> Option.isSome
        | CssParser.PopoverOpen -> htmlAttr " popover-open" elem |> Option.isSome
        | CssParser.Target -> htmlAttr " target" elem |> Option.isSome
        | CssParser.Defined -> htmlAttr " undefined" elem |> Option.isNone
        | CssParser.Disabled ->
            htmlAttr "disabled" elem |> Option.isSome
        | CssParser.Enabled ->
            let tag = Dom.Node.tagName elem
            let isFormElement = tag = "input" || tag = "select" || tag = "textarea" || tag = "button"
            isFormElement && (htmlAttr "disabled" elem |> Option.isNone)
        | CssParser.AnyLink ->
            Dom.Node.tagName elem = "a" && (htmlAttr "href" elem |> Option.isSome)
        | CssParser.Host -> isShadowHost elem matchCtx
        // Structural pseudo-classes resolve against the subject's sibling/match context
        // (available when this runs on the subject element, e.g. inside :is()/:not()).
        | CssParser.FirstChild ->
            match siblingCtx with Some c -> c.Index = 0 | None -> false
        | CssParser.LastChild ->
            match siblingCtx with Some c -> c.Index = c.TotalSiblings - 1 | None -> false
        | CssParser.NthChild pattern ->
            match siblingCtx with Some c -> matchNthPattern pattern (c.Index + 1) | None -> false
        | CssParser.NthLastChild pattern ->
            match siblingCtx with Some c -> matchNthPattern pattern (c.TotalSiblings - c.Index) | None -> false
        | CssParser.NthOfType pattern ->
            match siblingCtx with Some c -> matchNthPattern pattern (c.TypeIndex + 1) | None -> false
        | CssParser.NthLastOfType pattern ->
            match siblingCtx with Some c -> matchNthPattern pattern (c.TypeCount - c.TypeIndex) | None -> false
        | CssParser.FirstOfType ->
            match siblingCtx with Some c -> c.TypeIndex = 0 | None -> false
        | CssParser.LastOfType ->
            match siblingCtx with Some c -> c.TypeIndex = c.TypeCount - 1 | None -> false
        | CssParser.OnlyChild ->
            match siblingCtx with Some c -> c.TotalSiblings = 1 | None -> false
        | CssParser.OnlyOfType ->
            match siblingCtx with Some c -> c.TypeCount = 1 | None -> false
        | CssParser.Empty ->
            match matchCtx with Some c -> c.ChildCount = 0 | None -> false
        | CssParser.Root ->
            match matchCtx with Some c -> c.IsRoot | None -> false
        | _ -> false

/// Back-compat shim: match a simple selector without structural context.
let matchesSimpleSelector (elem: Element) (interactiveState: MutableDom.InteractiveState option) (simpleSelector: CssParser.SimpleSelector) : bool =
    matchesSimpleSelectorCtx elem interactiveState None None simpleSelector

/// Conservative local-only check of an anchor selector against an element.
/// Verifies tag, id, class, attribute, compound, and :is()/:where() clauses on the
/// element itself, returning true for dynamic, contextual, or negated pseudos.
let rec mayMatchAnchorElement (elem: Element) (selector: Selector) : bool =
    match selector with
    | Universal -> true
    | Element tag -> matchesSimple elem tag
    | Class cls ->
        match htmlAttr "class" elem with
        | Some classAttr -> hasClassToken classAttr cls
        | None -> false
    | Id id ->
        match htmlAttr "id" elem with
        | Some elemId -> elemId = id
        | None -> false
    | Attribute (attrName, op, value) ->
        matchesAttribute elem attrName op value
    | Compound (left, right) ->
        mayMatchAnchorElement elem left && mayMatchAnchorElement elem right
    | WithAttribute (baseSelector, attrName, op, value) ->
        mayMatchAnchorElement elem baseSelector && matchesAttribute elem attrName op value
    | WithPseudoElement (baseSelector, _) ->
        mayMatchAnchorElement elem baseSelector
    | WithPseudoClass (baseSelector, pseudo) ->
        if not (mayMatchAnchorElement elem baseSelector) then false
        else
            match pseudo with
            | CssParser.Is selectors
            | CssParser.Where selectors ->
                selectors |> List.exists (mayMatchAnchorElement elem)
            | _ -> true
    | Combined (_, _, right) ->
        mayMatchAnchorElement elem right

/// Check if selector matches element (with optional interactive state, sibling context, and match context for combinators)
let rec matches (elem: Element) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) (selector: Selector) : bool =
    match selector with
    | Universal -> true
    | Element tag -> matchesSimple elem tag
    | Class cls ->
        match htmlAttr "class" elem with
        | Some classAttr -> hasClassToken classAttr cls
        | None -> false
    | Id id ->
        match htmlAttr "id" elem with
        | Some elemId -> elemId = id
        | None -> false
    | Attribute (attrName, op, value) ->
        matchesAttribute elem attrName op value
    | Compound (left, right) ->
        // Both parts of compound selector must match (e.g., .btn.primary means both classes)
        matches elem interactiveState siblingCtx matchCtx left &&
        matches elem interactiveState siblingCtx matchCtx right
    | WithAttribute (baseSelector, attrName, op, value) ->
        // Base selector must match and attribute must match
        matches elem interactiveState siblingCtx matchCtx baseSelector &&
        matchesAttribute elem attrName op value
    | WithPseudoClass (baseSelector, pseudo) ->
        // Base selector must match
        let baseMatches = matches elem interactiveState siblingCtx matchCtx baseSelector
        if not baseMatches then false
        else
            // Check pseudo-class against state
            match pseudo with
            | CssParser.Hover ->
                match interactiveState with Some state -> state.IsHovered | None -> false
            | CssParser.Focus ->
                match interactiveState with Some state -> state.IsFocused | None -> false
            | CssParser.FocusWithin ->
                // :focus-within matches if element or any descendant has focus
                let selfFocused = match interactiveState with Some state -> state.IsFocused | None -> false
                let descendantFocused = match matchCtx with Some ctx -> ctx.HasFocusedDescendant | None -> false
                selfFocused || descendantFocused
            | CssParser.Active ->
                match interactiveState with Some state -> state.IsActive | None -> false
            | CssParser.Link ->
                // :link matches an unvisited hyperlink — an a/area/link element WITH an href
                // (a bare <a name> anchor is not a link). We treat every link as unvisited.
                let tag = Dom.Node.tagName elem
                (tag = "a" || tag = "area" || tag = "link") && (htmlAttr "href" elem |> Option.isSome)
            | CssParser.Visited ->
                // :visited matches visited links (we don't track visits, so never matches)
                false
            | CssParser.Root ->
                // :root matches only the root element
                match matchCtx with Some ctx -> ctx.IsRoot | None -> false
            | CssParser.Is selectors ->
                // :is() matches if any of the selectors match (structural pseudos inside
                // resolve against the subject's context)
                selectors |> List.exists (fun s -> matches elem interactiveState siblingCtx matchCtx s)
            | CssParser.Where selectors ->
                // :where() is like :is() but doesn't contribute to specificity (handled elsewhere)
                selectors |> List.exists (fun s -> matches elem interactiveState siblingCtx matchCtx s)
            | CssParser.Has args ->
                // :has(arg, …) matches if any arg is satisfied relative to this element.
                // None = descendant (scan the subtree); `> sel` = direct children;
                // `+ sel` = the immediately following element sibling; `~ sel` = any following
                // element sibling. The sibling forms read matchCtx.FollowingSiblings (nearest
                // first); without that context they cannot match.
                let isElement = function Dom.Element _ -> true | _ -> false
                let elementTag = function Dom.Element (tag, _, _, _) -> tag | _ -> ""
                let elementChildRecords parent parentSiblingCtx parentMatchCtx =
                    let children = Dom.Node.children parent
                    let allElementChildren = children |> List.filter isElement
                    let totalElementChildren = allElementChildren.Length
                    let tagCounts =
                        allElementChildren
                        |> List.countBy elementTag
                        |> Map.ofList
                    let mutable typeIndexMap = Map.empty<string, int>
                    let mutable elementIdx = 0
                    children
                    |> List.mapi (fun idx child ->
                        match child with
                        | Dom.Element _ ->
                            let tag = elementTag child
                            let typeIdx = typeIndexMap |> Map.tryFind tag |> Option.defaultValue 0
                            typeIndexMap <- Map.add tag (typeIdx + 1) typeIndexMap
                            let childSiblingCtx =
                                Some {
                                    Index = elementIdx
                                    TotalSiblings = totalElementChildren
                                    TypeIndex = typeIdx
                                    TypeCount = tagCounts |> Map.tryFind tag |> Option.defaultValue 0
                                    TagName = tag
                                }
                            let childMatchCtx =
                                { Ancestors = parent :: parentMatchCtx.Ancestors
                                  AncestorSiblingCtxs = (parentSiblingCtx, parentMatchCtx.PrecedingSiblings, parentMatchCtx.FollowingSiblings) :: parentMatchCtx.AncestorSiblingCtxs
                                  PrecedingSiblings = children |> List.take idx |> List.rev
                                  FollowingSiblings = if idx + 1 < children.Length then children |> List.skip (idx + 1) else []
                                  SiblingCtx = childSiblingCtx
                                  ChildCount = effectiveChildCount child
                                  IsRoot = false
                                  HasFocusedDescendant = false
                                  ShadowHost = parentMatchCtx.ShadowHost
                                  AncestorBloom = ValueNone }
                            elementIdx <- elementIdx + 1
                            Some (child, childSiblingCtx, Some childMatchCtx)
                        | _ -> None)
                    |> List.choose id
                let followingElementRecordsFor current currentSiblingCtx (ctx: MatchContext) =
                    let allSiblings = (List.rev ctx.PrecedingSiblings) @ [current] @ ctx.FollowingSiblings
                    let currentIndex =
                        currentSiblingCtx
                        |> Option.map (fun c -> c.Index)
                        |> Option.defaultValue (ctx.PrecedingSiblings |> List.filter isElement |> List.length)
                    ctx.FollowingSiblings
                    |> List.mapi (fun rawOffset sib -> rawOffset, sib)
                    |> List.choose (fun (rawOffset, sib) ->
                        if isElement sib then Some (rawOffset, sib) else None)
                    |> List.mapi (fun elementOffset (rawOffset, sib) ->
                        let precedingForSibling =
                            (ctx.FollowingSiblings |> List.take rawOffset |> List.rev) @ [current] @ ctx.PrecedingSiblings
                        let tag = elementTag sib
                        let sibCtx =
                            { Index = currentIndex + elementOffset + 1
                              TotalSiblings = allSiblings |> List.filter isElement |> List.length
                              TypeIndex = precedingForSibling |> List.filter (fun e -> isElement e && elementTag e = tag) |> List.length
                              TypeCount = allSiblings |> List.filter (fun e -> isElement e && elementTag e = tag) |> List.length
                              TagName = tag }
                        let sibMatchCtx =
                            { ctx with
                                PrecedingSiblings = precedingForSibling
                                FollowingSiblings = if rawOffset + 1 < ctx.FollowingSiblings.Length then ctx.FollowingSiblings |> List.skip (rawOffset + 1) else []
                                SiblingCtx = Some sibCtx }
                        sib, Some sibCtx, Some sibMatchCtx)
                let rec descendantElementRecords parent parentSiblingCtx parentMatchCtx =
                    elementChildRecords parent parentSiblingCtx parentMatchCtx
                    |> List.collect (fun (child, childSiblingCtx, childMatchCtx) ->
                        let childRecord = (child, childSiblingCtx, childMatchCtx)
                        childRecord :: descendantElementRecords child childSiblingCtx (Option.get childMatchCtx))
                let nextRelativeRecords (current, currentSiblingCtx, currentMatchCtx) combinator =
                    match currentMatchCtx with
                    | None -> []
                    | Some ctx ->
                        match combinator with
                        | CssParser.Descendant ->
                            descendantElementRecords current currentSiblingCtx ctx
                        | CssParser.Child ->
                            elementChildRecords current currentSiblingCtx ctx
                        | CssParser.AdjacentSibling ->
                            followingElementRecordsFor current currentSiblingCtx ctx |> List.truncate 1
                        | CssParser.GeneralSibling ->
                            followingElementRecordsFor current currentSiblingCtx ctx
                let rec anchoredSelectorEndpoints selector startRecord =
                    let (current, currentSiblingCtx, currentMatchCtx) = startRecord
                    match selector with
                    | CssParser.Combined (leftSel, combinator, rightSel) ->
                        anchoredSelectorEndpoints leftSel startRecord
                        |> List.collect (fun leftEndpoint ->
                            nextRelativeRecords leftEndpoint combinator
                            |> List.filter (fun (candidate, candidateSiblingCtx, candidateMatchCtx) ->
                                matches candidate interactiveState candidateSiblingCtx candidateMatchCtx rightSel))
                    | _ ->
                        if matches current interactiveState currentSiblingCtx currentMatchCtx selector then [startRecord]
                        else []
                let relativeSelectorMatches startRecords sel =
                    startRecords
                    |> List.exists (fun startRecord -> anchoredSelectorEndpoints sel startRecord |> List.isEmpty |> not)
                args |> List.exists (fun (comb, sel) ->
                    match comb with
                    | None ->
                        match matchCtx with
                        | Some ctx ->
                            let rec scan parent parentSiblingCtx parentMatchCtx =
                                elementChildRecords parent parentSiblingCtx parentMatchCtx
                                |> List.exists (fun (child, childSiblingCtx, childMatchCtx) ->
                                    matches child interactiveState childSiblingCtx childMatchCtx sel ||
                                    scan child childSiblingCtx (Option.get childMatchCtx))
                            scan elem siblingCtx ctx
                        | None -> false
                    | Some CssParser.Child ->
                        match matchCtx with
                        | Some ctx ->
                            elementChildRecords elem siblingCtx ctx
                            |> fun records -> relativeSelectorMatches records sel
                        | None -> false
                    | Some CssParser.AdjacentSibling ->
                        match matchCtx with
                        | Some ctx ->
                            followingElementRecordsFor elem siblingCtx ctx
                            |> List.truncate 1
                            |> fun records -> relativeSelectorMatches records sel
                        | None -> false
                    | Some CssParser.GeneralSibling ->
                        match matchCtx with
                        | Some ctx ->
                            followingElementRecordsFor elem siblingCtx ctx
                            |> fun records -> relativeSelectorMatches records sel
                        | None -> false
                    | Some CssParser.Descendant ->
                        // ":has(> …)" is the only combinator the parser emits besides +/~; a bare
                        // Descendant here would be the default (None) — treat defensively as subtree.
                        match matchCtx with
                        | Some ctx ->
                            let rec scan parent parentSiblingCtx parentMatchCtx =
                                elementChildRecords parent parentSiblingCtx parentMatchCtx
                                |> List.exists (fun (child, childSiblingCtx, childMatchCtx) ->
                                    matches child interactiveState childSiblingCtx childMatchCtx sel ||
                                    scan child childSiblingCtx (Option.get childMatchCtx))
                            scan elem siblingCtx ctx
                        | None -> false)
            | CssParser.Lang langRanges ->
                // :lang(en) matches by the element's *language*, which is inherited from the
                // nearest ancestor with a lang attribute (not just the element's own lang).
                let effectiveLang =
                    match htmlAttr "lang" elem with
                    | Some l when l <> "" -> Some l
                    | _ ->
                        match matchCtx with
                        | Some ctx ->
                            ctx.Ancestors
                            |> List.tryPick (fun a -> match htmlAttr "lang" a with Some l when l <> "" -> Some l | _ -> None)
                        | None -> None
                match effectiveLang with
                | Some lang ->
                    langRanges |> List.exists (matchesLanguageRange lang)
                | None -> false
            | CssParser.Enabled ->
                // :enabled matches form elements that are not disabled
                let tag = Dom.Node.tagName elem
                let isFormElement = tag = "input" || tag = "button" || tag = "select" || tag = "textarea"
                let hasDisabled = htmlAttr "disabled" elem |> Option.isSome
                isFormElement && not hasDisabled
            | CssParser.Disabled ->
                // :disabled matches form elements with disabled attribute
                let tag = Dom.Node.tagName elem
                let isFormElement = tag = "input" || tag = "button" || tag = "select" || tag = "textarea"
                let hasDisabled = htmlAttr "disabled" elem |> Option.isSome
                isFormElement && hasDisabled
            | CssParser.PlaceholderShown ->
                // :placeholder-shown matches inputs with placeholder and empty value
                // Since we don't have actual form values, we check if placeholder exists
                let tag = Dom.Node.tagName elem
                let hasPlaceholder = htmlAttr "placeholder" elem |> Option.isSome
                let isEmpty = htmlAttr "value" elem |> Option.map (fun v -> v.Trim() = "") |> Option.defaultValue true
                (tag = "input" || tag = "textarea") && hasPlaceholder && isEmpty
            | CssParser.ReadOnly ->
                // :read-only matches inputs that are not editable
                let tag = Dom.Node.tagName elem
                let isFormElement = tag = "input" || tag = "textarea"
                let hasReadOnly = htmlAttr "readonly" elem |> Option.isSome
                let hasDisabled = htmlAttr "disabled" elem |> Option.isSome
                isFormElement && (hasReadOnly || hasDisabled)
            | CssParser.ReadWrite ->
                // :read-write matches inputs that are editable
                let tag = Dom.Node.tagName elem
                let isFormElement = tag = "input" || tag = "textarea"
                let hasReadOnly = htmlAttr "readonly" elem |> Option.isSome
                let hasDisabled = htmlAttr "disabled" elem |> Option.isSome
                isFormElement && not hasReadOnly && not hasDisabled
            | CssParser.Required ->
                // :required matches form elements with required attribute
                let tag = Dom.Node.tagName elem
                let isFormElement = tag = "input" || tag = "select" || tag = "textarea"
                let hasRequired = htmlAttr "required" elem |> Option.isSome
                isFormElement && hasRequired
            | CssParser.Optional ->
                // :optional matches form elements without required attribute
                let tag = Dom.Node.tagName elem
                let isFormElement = tag = "input" || tag = "select" || tag = "textarea"
                let hasRequired = htmlAttr "required" elem |> Option.isSome
                isFormElement && not hasRequired
            | CssParser.Scope ->
                // :scope matches the scoping root; in a stylesheet that's the document root.
                // Without context, don't over-match every element (was defaulting to true).
                match matchCtx with Some ctx -> ctx.IsRoot | None -> false
            | CssParser.AnyLink ->
                // :any-link matches any anchor with href
                let tag = Dom.Node.tagName elem
                let hasHref = htmlAttr "href" elem |> Option.isSome
                tag = "a" && hasHref
            | CssParser.Checked -> matchesChecked elem
            | CssParser.Modal -> htmlAttr " modal" elem |> Option.isSome
            | CssParser.PopoverOpen -> htmlAttr " popover-open" elem |> Option.isSome
            | CssParser.Defined -> htmlAttr " undefined" elem |> Option.isNone
            | CssParser.Indeterminate ->
                // :indeterminate matches indeterminate checkboxes, radios without a selected option, or progress without value
                let tag = Dom.Node.tagName elem
                let hasIndeterminate = htmlAttr "indeterminate" elem |> Option.isSome
                (tag = "input" || tag = "progress") && hasIndeterminate
            | CssParser.Target -> htmlAttr " target" elem |> Option.isSome
            | CssParser.FocusVisible ->
                // :focus-visible matches focused elements when focus should be visible (keyboard nav)
                // For now, treat same as :focus since we don't track input method
                match interactiveState with
                | Some state -> state.IsFocused
                | None -> false
            | CssParser.FirstChild ->
                match siblingCtx with Some ctx -> ctx.Index = 0 | None -> false
            | CssParser.LastChild ->
                match siblingCtx with Some ctx -> ctx.Index = ctx.TotalSiblings - 1 | None -> false
            | CssParser.NthChild pattern ->
                match siblingCtx with
                | Some ctx ->
                    let pos = ctx.Index + 1  // nth-child uses 1-based indexing
                    matchNthPattern pattern pos
                | None -> false
            | CssParser.NthLastChild pattern ->
                match siblingCtx with
                | Some ctx ->
                    let pos = ctx.TotalSiblings - ctx.Index  // Position from end (1-based)
                    matchNthPattern pattern pos
                | None -> false
            | CssParser.NthOfType pattern ->
                match siblingCtx with
                | Some ctx ->
                    let pos = ctx.TypeIndex + 1  // 1-based position among same-type siblings
                    matchNthPattern pattern pos
                | None -> false
            | CssParser.NthLastOfType pattern ->
                match siblingCtx with
                | Some ctx ->
                    let pos = ctx.TypeCount - ctx.TypeIndex  // Position from end among same type
                    matchNthPattern pattern pos
                | None -> false
            | CssParser.FirstOfType ->
                match siblingCtx with Some ctx -> ctx.TypeIndex = 0 | None -> false
            | CssParser.LastOfType ->
                match siblingCtx with Some ctx -> ctx.TypeIndex = ctx.TypeCount - 1 | None -> false
            | CssParser.OnlyChild ->
                match siblingCtx with Some ctx -> ctx.TotalSiblings = 1 | None -> false
            | CssParser.OnlyOfType ->
                match siblingCtx with Some ctx -> ctx.TypeCount = 1 | None -> false
            | CssParser.Not simpleSelectors ->
                // :not(s1, s2, …) matches if NONE of the argument selectors match
                // (structural pseudos inside resolve against the subject's context).
                not (simpleSelectors |> List.exists (fun s -> matches elem interactiveState siblingCtx matchCtx s))
            | CssParser.Empty ->
                // :empty matches elements with no children (text or element nodes)
                match matchCtx with
                | Some ctx -> ctx.ChildCount = 0
                | None -> false
            | CssParser.Host -> isShadowHost elem matchCtx
            | CssParser.HostFn arg ->
                isShadowHost elem matchCtx && matches elem interactiveState siblingCtx matchCtx arg
            | CssParser.HostContext arg ->
                isShadowHost elem matchCtx &&
                (matches elem interactiveState siblingCtx matchCtx arg ||
                 (match matchCtx with
                  | Some ctx -> ctx.Ancestors |> List.exists (fun anc -> matches anc None None None arg)
                  | None -> false))
            | CssParser.UnknownPseudo _ ->
                // Unrecognized pseudo-class: keep the rule valid but never match.
                false
    | WithPseudoElement (_, _) ->
        // Pseudo-elements don't match real elements
        // They're handled separately during style tree construction
        false
    | Combined (leftSel, combinator, rightSel) ->
        // Right selector must match current element
        if not (matches elem interactiveState siblingCtx matchCtx rightSel) then false
        else
            match matchCtx with
            | None -> false  // No context, can't match combinators
            | Some ctx ->
                let matchAncestor selector anc rest positions =
                    let position, preceding, following, outer =
                        match positions with
                        | (position, before, after) :: tail -> position, before, after, tail
                        | [] -> None, [], [], []
                    let parentCtx =
                        { ctx with Ancestors = rest; AncestorSiblingCtxs = outer
                                   SiblingCtx = position; PrecedingSiblings = preceding; FollowingSiblings = following
                                   IsRoot = List.isEmpty rest
                                   AncestorBloom = ValueNone }
                    matches anc None position (Some parentCtx) selector
                let elementTag = function
                    | Dom.Element (tag, _, _, _) -> tag
                    | _ -> ""
                let isElement = function
                    | Dom.Element _ -> true
                    | _ -> false
                let currentIndex () =
                    match siblingCtx with Some c -> c.Index | None -> ctx.PrecedingSiblings.Length
                let siblingContextForPreceding rawOffset elementOffset sib =
                    let tag = elementTag sib
                    let olderSiblings = ctx.PrecedingSiblings |> List.skip (rawOffset + 1)
                    let followingForSibling =
                        (ctx.PrecedingSiblings |> List.take rawOffset) @ [elem] @ ctx.FollowingSiblings
                    let allSiblings = (List.rev ctx.PrecedingSiblings) @ [elem] @ ctx.FollowingSiblings
                    let sibCtx =
                        { Index = max 0 (currentIndex () - elementOffset - 1)
                          TotalSiblings = allSiblings |> List.filter isElement |> List.length
                          TypeIndex = olderSiblings |> List.filter (fun e -> isElement e && elementTag e = tag) |> List.length
                          TypeCount = allSiblings |> List.filter (fun e -> isElement e && elementTag e = tag) |> List.length
                          TagName = tag }
                    let matchCtx =
                        { ctx with
                            PrecedingSiblings = olderSiblings
                            FollowingSiblings = followingForSibling
                            ChildCount = effectiveChildCount sib
                            SiblingCtx = Some sibCtx }
                    Some sibCtx, Some matchCtx
                let matchesParent selector =
                    match ctx.Ancestors with
                    | parent :: grandparents ->
                        matchAncestor selector parent grandparents ctx.AncestorSiblingCtxs
                    | [] -> false
                match combinator with
                | CssParser.Descendant ->
                    // Left selector must match some ancestor, passing ancestor context for multi-level
                    let rec walkAncestors (remaining: Element list) (sibs: AncestorSiblings list) =
                        match remaining with
                        | [] -> false
                        | anc :: rest ->
                            if matchAncestor leftSel anc rest sibs then true
                            else walkAncestors rest (match sibs with _ :: r -> r | [] -> [])
                    match leftSel with
                    | Class _ | Id _ | Element _ | Attribute _ ->
                        ctx.Ancestors |> List.exists (fun anc -> matches anc None None None leftSel)
                    | _ -> walkAncestors ctx.Ancestors ctx.AncestorSiblingCtxs
                | CssParser.Child -> matchesParent leftSel
                | CssParser.AdjacentSibling ->
                    // Left selector must match immediately preceding element sibling
                    // Siblings share ancestors, but structural pseudo-classes on
                    // the left selector must resolve against the sibling's own
                    // sibling position, not the current element's position.
                    let prevElement = ctx.PrecedingSiblings |> List.tryFindIndex isElement
                    match prevElement with
                    | Some rawOffset ->
                        let prevSib = ctx.PrecedingSiblings.[rawOffset]
                        let leftSiblingCtx, leftMatchCtx = siblingContextForPreceding rawOffset 0 prevSib
                        matches prevSib None leftSiblingCtx leftMatchCtx leftSel
                    | None -> false
                | CssParser.GeneralSibling ->
                    let rec anyPreceding selector rawOffset elementOffset siblings =
                        match siblings with
                        | [] -> false
                        | sib :: rest ->
                            if isElement sib then
                                let sibCtx, sibMatchCtx = siblingContextForPreceding rawOffset elementOffset sib
                                matches sib None sibCtx sibMatchCtx selector ||
                                    anyPreceding selector (rawOffset + 1) (elementOffset + 1) rest
                            else anyPreceding selector (rawOffset + 1) elementOffset rest
                    match ctx.PrecedingSiblings, leftSel with
                    | [], _ -> false
                    // In A > B ~ C every candidate B shares C's parent. Keep :has
                    // on the ordinary path: it can read relative sibling context.
                    | siblings, Combined (parent, CssParser.Child, sibling) when not (selectorUsesHas parent) ->
                        matchesParent parent && anyPreceding sibling 0 0 siblings
                    | siblings, _ -> anyPreceding leftSel 0 0 siblings

/// Calculate specificity of a SimpleSelector (used by :is(), :where(), :not())
let rec simpleSpecificity (simpleSelector: CssParser.SimpleSelector) : Specificity =
    match simpleSelector with
    | CssParser.SElement _ -> (0, 0, 0, 1)
    | CssParser.SClass _ -> (0, 0, 1, 0)
    | CssParser.SId _ -> (0, 1, 0, 0)
    | CssParser.SUniversal -> Specificity.zero
    | CssParser.SAttribute _ -> (0, 0, 1, 0)
    | CssParser.SPseudoClass pc -> pseudoClassSpecificity pc

/// Calculate specificity contribution of a pseudo-class
and pseudoClassSpecificity (pc: CssParser.PseudoClass) : Specificity =
    match pc with
    | CssParser.Where _ ->
        // :where() has zero specificity per CSS spec
        Specificity.zero
    | CssParser.Is selectors ->
        // :is() takes the specificity of its most specific argument
        selectors |> List.map specificity |> List.fold Specificity.max Specificity.zero
    | CssParser.Has args ->
        // :has() takes the specificity of its most specific argument (the combinator
        // prefix itself contributes nothing).
        args |> List.map (snd >> specificity) |> List.fold Specificity.max Specificity.zero
    | CssParser.Not simpleSelectors ->
        // :not() takes the specificity of its most specific argument
        simpleSelectors |> List.map specificity |> List.fold Specificity.max Specificity.zero
    | CssParser.HostFn arg | CssParser.HostContext arg ->
        // A pseudo-class plus its argument (CSS Scoping 3).
        Specificity.add (0, 0, 1, 0) (specificity arg)
    | _ ->
        // All other pseudo-classes have class-level specificity
        (0, 0, 1, 0)

/// Calculate selector specificity
and specificity (selector: Selector) : Specificity =
    match selector with
    | Universal -> Specificity.zero
    | Element _ -> (0, 0, 0, 1)
    | Class _ -> (0, 0, 1, 0)
    | Id _ -> (0, 1, 0, 0)
    | Attribute _ ->
        // Attribute selectors have same specificity as a class
        (0, 0, 1, 0)
    | WithAttribute (baseSelector, _, _, _) ->
        // Attribute selector adds class-level specificity
        Specificity.add (specificity baseSelector) (0, 0, 1, 0)
    | WithPseudoClass (baseSelector, pc) ->
        // Pseudo-class specificity depends on the type
        Specificity.add (specificity baseSelector) (pseudoClassSpecificity pc)
    | WithPseudoElement (baseSelector, Slotted argument) ->
        // ::slotted() counts as a pseudo-element plus its argument (CSS Scoping 1 §3.2.2).
        Specificity.add (specificity baseSelector) (Specificity.add (specificity argument) (0, 0, 0, 1))
    | WithPseudoElement (baseSelector, _) ->
        // Pseudo-element has same specificity as an element
        Specificity.add (specificity baseSelector) (0, 0, 0, 1)
    | Compound (left, right) ->
        // Compound selector: sum specificities of both parts (e.g., .btn.primary = 2 classes)
        Specificity.add (specificity left) (specificity right)
    | Combined (leftSel, _, rightSel) ->
        // Combined selector: sum specificities of both parts
        Specificity.add (specificity leftSel) (specificity rightSel)

// SVG presentation attributes are author declarations of specificity zero, before
// every author stylesheet. Keep them in the cascade (including its indexed cache),
// rather than consulting the DOM after a declaration has already won.
let private svgPaintProperties =
    [ "fill"; "fill-rule"; "clip-rule"; "fill-opacity"; "stroke"; "stroke-width"; "stroke-opacity"
      "stroke-linecap"; "stroke-linejoin"; "stroke-miterlimit"; "stroke-dasharray"; "stroke-dashoffset" ]

let private svgPresentationProperties =
    Set.ofList (["color"; "opacity"; "visibility"; "pointer-events"; "font-size"; "font-family"; "clip-path"; "filter"] @ svgPaintProperties)


/// Get inline style declarations from element
let getInlineStyle (elem: Element) : MatchedDecl list =
    match htmlAttr "style" elem with
    | Some styleAttr ->
        CssParser.parseInlineDeclarations styleAttr
        |> List.mapi (fun i decl ->
            { Property = decl.Property; Value = decl.Value; Specificity = Specificity.inline_
              Order = i; Important = decl.Important; LayerOrder = -1; Origin = Author })
    | None -> []

let private elementDeclarations elem =
    let inlineDecls = getInlineStyle elem
    match elem with
    | Dom.Element (tag, Dom.SVG, attrs, _) ->
        List.fold (fun decls (name, value) ->
            if Set.contains name svgPresentationProperties || (tag = "svg" && (name = "width" || name = "height")) then
                { Property = name; Value = CssParser.parseDeclarationValue name value; Specificity = Specificity.zero
                  Order = -1; LayerOrder = 0; Origin = Author; Important = false } :: decls
            else decls) inlineDecls attrs
    | _ -> inlineDecls

type MediaEnvironment = {
    PrefersColorScheme: string
    PrefersContrast: string
    PrefersReducedMotion: string
    PrefersReducedTransparency: string
}

let defaultMediaEnvironment = {
    PrefersColorScheme = "light"
    PrefersContrast = "no-preference"
    PrefersReducedMotion = "no-preference"
    PrefersReducedTransparency = "no-preference"
}

let mutable private currentMediaEnvironment = defaultMediaEnvironment
let mutable private mediaEnvironmentVersion = 0

let getMediaEnvironment () = currentMediaEnvironment

let setMediaEnvironment env =
    currentMediaEnvironment <- env
    mediaEnvironmentVersion <- mediaEnvironmentVersion + 1

/// Simple media query evaluator
let evaluateMediaQueryWithEnvironment (env: MediaEnvironment) (query: string) (viewportWidth: float) (viewportHeight: float) : bool =
    // Parse a length value with units (px, em, rem)
    let parseMediaValue (valueStr: string) =
        if valueStr.EndsWith("px") then
            match System.Double.TryParse(valueStr.Substring(0, valueStr.Length - 2)) with
            | (true, v) -> Some v
            | _ -> None
        elif valueStr.EndsWith("em") || valueStr.EndsWith("rem") then
            let numStr = if valueStr.EndsWith("rem") then valueStr.Substring(0, valueStr.Length - 3)
                         else valueStr.Substring(0, valueStr.Length - 2)
            match System.Double.TryParse(numStr) with
            | (true, v) -> Some (v * 16.0)  // 1em/1rem = 16px default
            | _ -> None
        elif valueStr.Contains("(") then
            // calc() / min() / max() / clamp(): Wikipedia's (max-width: calc(1120px - 1px)).
            // em and rem in a media query are the initial font size (Media Queries 4, 1.3).
            let ctx = { Units.Context.defaults with ViewportWidth = viewportWidth; ViewportHeight = viewportHeight
                                                    FontSize = 16.0; RootFontSize = 16.0; ContainingWidth = None }
            Units.resolve ctx (CssParser.parseValue valueStr)
        else
            match System.Double.TryParse(valueStr) with
            | (true, v) -> Some v
            | _ -> None

    // Evaluate a single condition like "(min-width: 300px)" or, in Media
    // Queries Level 4 range syntax, "(width >= 64rem)" / "(64rem <= width)".
    let evalCondition (cond: string) =
        // Strip one pair of parentheses only: the value may end in its own (calc(... - 1px)).
        let c =
            let t = cond.Trim()
            if t.StartsWith("(") && t.EndsWith(")") then t.Substring(1, t.Length - 2).Trim() else t
        // Range syntax: detect comparison operator outside any quotes.
        // Forms we handle: `width >= N`, `width <= N`, `width > N`, `width < N`,
        // and the reversed forms (`N <= width`, etc.). We translate to a
        // min-width/max-width equivalent so the rest of the matcher works.
        let rangeMatch =
            let ops = ["<="; ">="; "<"; ">"]
            ops |> List.tryPick (fun op ->
                let idx = c.IndexOf(op)
                if idx > 0 then Some (op, c.Substring(0, idx).Trim(), c.Substring(idx + op.Length).Trim())
                else None)
        match rangeMatch with
        | Some (op, left, right) ->
            // Normalize so the property name is on the left.
            let (prop, op, valueStr) =
                match left.ToLowerInvariant(), right.ToLowerInvariant() with
                | "width", _ | "height", _ -> (left, op, right)
                | _, "width" | _, "height" ->
                    // Flip: `64rem <= width` ≡ `width >= 64rem`
                    let flipped =
                        match op with
                        | "<=" -> ">=" | ">=" -> "<=" | "<" -> ">" | ">" -> "<" | _ -> op
                    (right, flipped, left)
                | _ -> (left, op, right)
            match parseMediaValue valueStr with
            | Some v ->
                let pl = prop.ToLowerInvariant()
                if pl = "width" then
                    match op with
                    | ">=" -> viewportWidth >= v
                    | "<=" -> viewportWidth <= v
                    | ">" -> viewportWidth > v
                    | "<" -> viewportWidth < v
                    | _ -> false
                elif pl = "height" then
                    match op with
                    | ">=" -> viewportHeight >= v
                    | "<=" -> viewportHeight <= v
                    | ">" -> viewportHeight > v
                    | "<" -> viewportHeight < v
                    | _ -> false
                else false
            | None -> false
        | None ->
        let parts = c.Split(':') |> Array.map (fun s -> s.Trim())
        if parts.Length = 2 then
            let property = parts.[0]
            let valueStr = parts.[1]
            let value = parseMediaValue valueStr
            match property, value with
            | "min-width", Some v -> viewportWidth >= v
            | "max-width", Some v -> viewportWidth <= v
            | "min-height", Some v -> viewportHeight >= v
            | "max-height", Some v -> viewportHeight <= v
            | "width", Some v -> abs(viewportWidth - v) < 0.5
            | "height", Some v -> abs(viewportHeight - v) < 0.5
            | "orientation", _ ->
                if valueStr = "landscape" then viewportWidth > viewportHeight
                elif valueStr = "portrait" then viewportHeight >= viewportWidth
                else false
            | "prefers-color-scheme", _ -> valueStr = env.PrefersColorScheme
            | "prefers-contrast", _ -> valueStr = env.PrefersContrast
            | "prefers-reduced-motion", _ -> valueStr = env.PrefersReducedMotion
            | "prefers-reduced-transparency", _ -> valueStr = env.PrefersReducedTransparency
            | "color", _ -> true          // We support color
            | "color-index", _ -> false   // No color index
            | "monochrome", _ -> false    // Not monochrome
            | "hover", _ -> valueStr = "hover"  // We support hover
            | "pointer", _ -> valueStr = "fine"  // Mouse pointer
            | "any-hover", _ -> valueStr = "hover"
            | "any-pointer", _ -> valueStr = "fine"
            | "display-mode", _ -> valueStr = "browser"
            | _ -> false  // Unknown condition - don't match
        elif c.Length > 0 then
            // Bare feature like "(color)" or "(hover)" — assume matches for common features
            let feat = c.Trim()
            feat = "color" || feat = "hover" || feat = "pointer" || feat = "grid" || feat = "screen"
        else
            true

    // Evaluate a single media query branch (handles "not", type prefixes, conditions)
    let evalSingle (q: string) =
        let q = q.Trim().ToLower()
        // Handle "not" prefix
        let isNegated = q.StartsWith("not ")
        let q = if isNegated then q.Substring(4).Trim() else q
        // Handle "only" prefix
        let q = if q.StartsWith("only ") then q.Substring(5).Trim() else q
        // Check media type — "print" never matches, "screen" and "all" match
        let q, typeMatch =
            if q.StartsWith("print") then q.Substring(5).Trim(), false
            elif q.StartsWith("speech") then q.Substring(6).Trim(), false
            elif q.StartsWith("screen") then q.Substring(6).Trim(), true
            elif q.StartsWith("all") then q.Substring(3).Trim(), true
            else q, true  // No explicit type = matches
        let q = if q.StartsWith("and ") then q.Substring(4).Trim() else q
        // Media Queries 4: "(a) or (b)" holds when either does (MDN: (width <= 769px) or (width < calc(...))).
        // Split at " or " outside parentheses; each part is a list of "and"-ed conditions.
        let orParts =
            let parts = ResizeArray<string>()
            let mutable depth = 0
            let mutable start = 0
            let mutable i = 0
            while i < q.Length do
                let ch = q.[i]
                if ch = '(' then depth <- depth + 1
                elif ch = ')' then depth <- depth - 1
                if depth = 0 && i + 4 <= q.Length && q.Substring(i, 4) = " or " then
                    parts.Add(q.Substring(start, i - start))
                    start <- i + 4
                    i <- i + 4
                else
                    i <- i + 1
            parts.Add(q.Substring(start))
            List.ofSeq parts
        let conditionsOf (q: string) =
            let conditions = ResizeArray<string>()
            let mutable start = 0
            let mutable i = 0
            while i < q.Length do
                if q.[i] = '(' then
                    start <- i
                    let mutable depth = 1
                    i <- i + 1
                    while i < q.Length && depth > 0 do
                        if q.[i] = '(' then depth <- depth + 1
                        elif q.[i] = ')' then depth <- depth - 1
                        i <- i + 1
                    conditions.Add(q.Substring(start, i - start))
                else
                    i <- i + 1
            List.ofSeq conditions
        let result =
            if not typeMatch then false
            elif orParts.Length > 1 then
                orParts |> List.exists (fun part -> conditionsOf part |> List.forall evalCondition)
            elif q.Contains("(") then
                let conditions = ResizeArray<string>()
                let mutable start = 0
                let mutable i = 0
                while i < q.Length do
                    if q.[i] = '(' then
                        start <- i
                        let mutable depth = 1
                        i <- i + 1
                        while i < q.Length && depth > 0 do
                            if q.[i] = '(' then depth <- depth + 1
                            elif q.[i] = ')' then depth <- depth - 1
                            i <- i + 1
                        conditions.Add(q.Substring(start, i - start))
                    else
                        i <- i + 1
                conditions |> Seq.forall evalCondition
            else
                q = "" || q = "all" || q = "screen"
        if isNegated then not result else result

    // Support comma-separated queries (OR logic): "@media screen, print" etc.
    let branches = query.Split(',')
    branches |> Array.exists evalSingle

let evaluateMediaQuery (query: string) (viewportWidth: float) (viewportHeight: float) : bool =
    evaluateMediaQueryWithEnvironment currentMediaEnvironment query viewportWidth viewportHeight

let private knownSupportsProperties =
    Set.ofList [
        "display"; "color"; "background-color"; "background"; "background-image"; "background-position"; "background-size"
        "background-repeat"; "background-origin"; "background-clip"; "-webkit-background-clip"; "background-attachment"; "width"; "height"; "margin"; "padding"
        "font-size"; "font-family"; "font-weight"; "font-style"; "line-height"; "text-align"
        "position"; "top"; "right"; "bottom"; "left"; "z-index"; "overflow"; "scrollbar-gutter"; "scrollbar-width"; "scrollbar-color"; "opacity"
        "flex"; "flex-direction"; "flex-wrap"; "justify-content"; "align-items"; "align-content"
        "flex-grow"; "flex-shrink"; "flex-basis"; "order"; "align-self"
        "grid-template"; "grid-template-columns"; "grid-template-rows"; "grid-template-areas"; "grid-auto-flow"; "grid-column"; "grid-row"; "gap"
        "grid-column-start"; "grid-column-end"; "grid-row-start"; "grid-row-end"
        "border"; "border-top"; "border-right"; "border-bottom"; "border-left"
        "border-width"; "border-style"; "border-color"; "border-radius"; "border-shape"
        "border-block"; "border-inline"; "border-block-start"; "border-block-end"; "border-inline-start"; "border-inline-end"
        "border-block-width"; "border-block-style"; "border-block-color"; "border-inline-width"; "border-inline-style"; "border-inline-color"
        "border-block-start-width"; "border-block-start-style"; "border-block-start-color"
        "border-block-end-width"; "border-block-end-style"; "border-block-end-color"
        "border-inline-start-width"; "border-inline-start-style"; "border-inline-start-color"
        "border-inline-end-width"; "border-inline-end-style"; "border-inline-end-color"
        "border-top-left-radius"; "border-top-right-radius"; "border-bottom-right-radius"; "border-bottom-left-radius"
        "margin-inline"; "margin-block"; "margin-inline-start"; "margin-inline-end"; "margin-block-start"; "margin-block-end"
        "padding-inline"; "padding-block"; "padding-inline-start"; "padding-inline-end"; "padding-block-start"; "padding-block-end"
        "inset"; "inset-inline"; "inset-block"; "inset-inline-start"; "inset-inline-end"; "inset-block-start"; "inset-block-end"
        "border-start-start-radius"; "border-start-end-radius"; "border-end-start-radius"; "border-end-end-radius"
        "box-shadow"; "text-shadow"; "transform"; "translate"; "rotate"; "scale"; "transition"; "animation"
        "animation-timeline"; "animation-range"; "scroll-timeline"; "view-timeline"
        "scroll-timeline-name"; "scroll-timeline-axis"; "view-timeline-name"; "view-timeline-axis"
        "filter"; "backdrop-filter"; "mix-blend-mode"; "visibility"; "cursor"; "pointer-events"
        "white-space"; "word-break"; "overflow-wrap"; "text-overflow"; "text-transform"; "text-decoration"; "-webkit-text-fill-color"
        "letter-spacing"; "word-spacing"; "box-sizing"; "min-width"; "max-width"; "min-height"; "max-height"
        "float"; "clear"; "object-fit"; "aspect-ratio"; "outline"; "outline-width"; "outline-style"; "outline-color"; "outline-offset"; "list-style"; "list-style-image"; "content"; "border-image-source"
        "border-collapse"; "table-layout"; "vertical-align"; "column-count"; "column-width"
        "resize"; "user-select"; "will-change"; "backface-visibility"; "color-scheme"; "appearance"
    ] |> Set.union (Set.ofList svgPaintProperties)

let private allShorthandLonghands =
    [
        "display"; "position"; "top"; "right"; "bottom"; "left"; "z-index"; "float"; "clear"
        "width"; "height"; "min-width"; "max-width"; "min-height"; "max-height"; "box-sizing"
        "margin-top"; "margin-right"; "margin-bottom"; "margin-left"
        "padding-top"; "padding-right"; "padding-bottom"; "padding-left"
        "border-top-width"; "border-right-width"; "border-bottom-width"; "border-left-width"
        "border-top-style"; "border-right-style"; "border-bottom-style"; "border-left-style"
        "border-top-color"; "border-right-color"; "border-bottom-color"; "border-left-color"
        "border-top-left-radius"; "border-top-right-radius"; "border-bottom-right-radius"; "border-bottom-left-radius"
        "border-top-left-radius-y"; "border-top-right-radius-y"; "border-bottom-right-radius-y"; "border-bottom-left-radius-y"
        "border-image-source"; "border-image-slice"; "border-image-width"; "border-image-outset"; "border-image-repeat"
        "outline-width"; "outline-style"; "outline-color"; "outline-offset"
        "color"; "background-color"; "background-image"; "background-position"; "background-size"
        "background-repeat"; "background-origin"; "background-clip"; "background-attachment"
        "font-family"; "font-size"; "font-weight"; "font-style"; "font-variant"; "font-stretch"; "line-height"
        "text-align"; "text-align-last"; "text-indent"; "text-overflow"; "white-space"; "word-break"
        "overflow-wrap"; "text-decoration"; "text-decoration-line"; "text-decoration-style"; "text-decoration-color"
        "text-transform"; "letter-spacing"; "word-spacing"; "text-shadow"; "tab-size"; "hyphens"
        "visibility"; "opacity"; "overflow-x"; "overflow-y"; "scrollbar-gutter"; "scrollbar-width"; "scrollbar-color"; "overflow-clip-margin"; "cursor"; "pointer-events"; "resize"; "user-select"
        "list-style-type"; "list-style-position"; "list-style-image"; "content"
        "flex-direction"; "flex-wrap"; "justify-content"; "align-items"; "align-content"; "align-self"
        "flex-grow"; "flex-shrink"; "flex-basis"; "order"; "gap"; "row-gap"; "column-gap"
        "grid-template-columns"; "grid-template-rows"; "grid-auto-flow"; "grid-area"
        "grid-column-start"; "grid-column-end"; "grid-row-start"; "grid-row-end"
        "border-collapse"; "border-spacing"; "table-layout"; "caption-side"; "empty-cells"; "vertical-align"
        "column-count"; "column-width"; "column-gap"; "column-rule-width"; "column-rule-style"; "column-rule-color"
        "object-fit"; "object-position"; "aspect-ratio"; "filter"; "backdrop-filter"; "mix-blend-mode"
        "transform"; "translate"; "rotate"; "scale"; "transform-origin"; "transition"; "animation-name"; "animation-duration"
        "animation-timing-function"; "animation-delay"; "animation-iteration-count"; "animation-direction"
        "animation-fill-mode"; "animation-play-state"; "animation-timeline"; "animation-range"
        "scroll-timeline-name"; "scroll-timeline-axis"; "view-timeline-name"; "view-timeline-axis"
        "color-scheme"; "appearance"; "caret-color"; "accent-color"; "touch-action"; "scroll-behavior"
        "overscroll-behavior"; "orphans"; "widows"; "quotes"; "content-visibility"; "writing-mode"; "text-orientation"
    ] @ svgPaintProperties

let private stripBalancedOuterParens (text: string) =
    let rec strip (s: string) =
        let s = s.Trim()
        if s.Length >= 2 && s.[0] = '(' && s.[s.Length - 1] = ')' then
            let mutable depth = 0
            let mutable closesBeforeEnd = false
            for i in 0 .. s.Length - 1 do
                match s.[i] with
                | '(' -> depth <- depth + 1
                | ')' ->
                    depth <- depth - 1
                    if depth = 0 && i < s.Length - 1 then closesBeforeEnd <- true
                | _ -> ()
            if not closesBeforeEnd && depth = 0 then
                strip (s.Substring(1, s.Length - 2))
            else s
        else s
    strip text

let private evaluateSupportsSelectorFunction (condition: string) =
    let c = stripBalancedOuterParens condition
    let openIdx = c.IndexOf('(')
    if openIdx > 0 && c.EndsWith(")") then
        let fn = c.Substring(0, openIdx).Trim()
        if fn.Equals("selector", System.StringComparison.OrdinalIgnoreCase) then
            let selectorText = c.Substring(openIdx + 1, c.Length - openIdx - 2).Trim()
            CssParser.isValidSelectorList selectorText
        else
            false
    else
        false

let private supportedDisplayValues =
    Set.ofList [
        "block"; "inline"; "inline-block"; "flex"; "inline-flex"; "grid"; "inline-grid"
        "flow-root"; "none"; "table"; "inline-table"; "table-row"; "table-cell"
        "table-row-group"; "table-header-group"; "table-footer-group"; "table-column"
        "table-column-group"; "table-caption"; "list-item"; "run-in"; "contents"
        "block flow"; "inline flow"; "block flow-root"; "inline flow-root"
        "block flex"; "inline flex"; "block grid"; "inline grid"; "block table"; "inline table"
    ]

let private supportedKeywordValues =
    Map.ofList [
        "position", Set.ofList ["static"; "relative"; "absolute"; "fixed"; "sticky"]
        "overflow", Set.ofList ["visible"; "hidden"; "scroll"; "auto"; "clip"]
        "overflow-x", Set.ofList ["visible"; "hidden"; "scroll"; "auto"; "clip"]
        "overflow-y", Set.ofList ["visible"; "hidden"; "scroll"; "auto"; "clip"]
        "box-sizing", Set.ofList ["content-box"; "border-box"]
        "text-align", Set.ofList ["left"; "right"; "center"; "justify"; "start"; "end"]
        "text-align-last", Set.ofList ["auto"; "left"; "right"; "center"; "justify"; "start"; "end"]
        "white-space", Set.ofList ["normal"; "nowrap"; "pre"; "pre-wrap"; "pre-line"; "break-spaces"]
        "word-break", Set.ofList ["normal"; "break-all"; "keep-all"]
        "overflow-wrap", Set.ofList ["normal"; "break-word"; "anywhere"]
        "text-overflow", Set.ofList ["clip"; "ellipsis"]
        "text-transform", Set.ofList ["none"; "uppercase"; "lowercase"; "capitalize"]
        "flex-direction", Set.ofList ["row"; "column"; "row-reverse"; "column-reverse"]
        "flex-wrap", Set.ofList ["nowrap"; "wrap"; "wrap-reverse"]
        "justify-content", Set.ofList ["flex-start"; "flex-end"; "start"; "end"; "self-start"; "self-end"; "left"; "right"; "center"; "space-between"; "space-around"; "space-evenly"]
        "align-items", Set.ofList ["flex-start"; "flex-end"; "start"; "end"; "self-start"; "self-end"; "center"; "stretch"; "baseline"]
        "align-content", Set.ofList ["flex-start"; "flex-end"; "center"; "space-between"; "space-around"; "space-evenly"; "stretch"]
        "align-self", Set.ofList ["auto"; "flex-start"; "flex-end"; "start"; "end"; "self-start"; "self-end"; "center"; "stretch"; "baseline"]
        "float", Set.ofList ["none"; "left"; "right"]
        "clear", Set.ofList ["none"; "left"; "right"; "both"]
        "visibility", Set.ofList ["visible"; "hidden"; "collapse"]
        "table-layout", Set.ofList ["auto"; "fixed"]
        "border-collapse", Set.ofList ["separate"; "collapse"]
        "vertical-align", Set.ofList ["top"; "middle"; "bottom"; "text-top"; "text-bottom"; "baseline"; "sub"; "super"; "sup"]
        "object-fit", Set.ofList ["fill"; "contain"; "cover"; "none"; "scale-down"]
        "resize", Set.ofList ["none"; "both"; "horizontal"; "vertical"]
        "scrollbar-width", Set.ofList ["auto"; "thin"; "none"]
        "user-select", Set.ofList ["auto"; "text"; "none"; "all"]
        "pointer-events", Set.ofList ["auto"; "none"; "visiblepainted"; "visiblefill"; "visiblestroke"; "visible"; "painted"; "fill"; "stroke"; "all"; "bounding-box"]
        "mix-blend-mode", Set.ofList ["normal"; "multiply"; "screen"; "overlay"; "darken"; "lighten"; "color-dodge"; "color-burn"; "hard-light"; "soft-light"; "difference"; "exclusion"; "hue"; "saturation"; "color"; "luminosity"]
        "appearance", Set.ofList ["none"; "auto"]
        "touch-action", Set.ofList ["auto"; "none"; "pan-x"; "pan-y"; "manipulation"]
        "scroll-behavior", Set.ofList ["auto"; "smooth"]
        "overscroll-behavior", Set.ofList ["auto"; "contain"; "none"]
        "hyphens", Set.ofList ["none"; "manual"; "auto"]
        "content-visibility", Set.ofList ["visible"; "auto"; "hidden"]
        "direction", Set.ofList ["ltr"; "rtl"]
        "writing-mode", Set.ofList ["horizontal-tb"; "vertical-rl"; "vertical-lr"]
        "text-orientation", Set.ofList ["mixed"; "upright"; "sideways"]
        "unicode-bidi", Set.ofList ["normal"; "embed"; "isolate"; "bidi-override"; "isolate-override"; "plaintext"]
        "isolation", Set.ofList ["auto"; "isolate"]
        "backface-visibility", Set.ofList ["visible"; "hidden"]
        "color-scheme", Set.ofList ["light"; "dark"; "normal"]
    ]

let private supportedCssWideKeywords =
    Set.ofList ["inherit"; "initial"; "unset"; "revert"; "revert-layer"]

let private supportsCssWideKeyword value =
    Set.contains value supportedCssWideKeywords

let private supportsColorValue value =
    match CssParser.parseValue value with
    | CssParser.Color _ | CssParser.CurrentColor -> true
    | _ -> false

let private supportsLengthValue allowNegative allowUnitless value =
    match CssParser.parseValue value with
    | CssParser.Length (n, unit) ->
        (allowNegative || n >= 0.0)
        && ((allowUnitless && unit = "") || unit = "%" || (Units.lengthToPixels Units.Context.defaults n unit |> Option.isSome))
    | CssParser.Calc expr ->
        match Units.evalCalcTyped { Units.Context.defaults with ContainingWidth = Some 100.0; ContainingHeight = Some 100.0 } expr with
        | Some (_, Units.CalcLengthPercentageValue) -> true
        | _ -> false
    | _ -> false

let private supportsNumberValue allowNegative value =
    match CssParser.parseValue value with
    | CssParser.Length (n, "") -> allowNegative || n >= 0.0
    | CssParser.Keyword s ->
        match System.Double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | true, n -> allowNegative || n >= 0.0
        | _ -> false
    | _ -> false

// CSS integers may exceed the implementation's range. Saturate rather than
// wrapping a foreground stacking level into a negative one.
let private cssInteger (text: string) =
    let negative = text.StartsWith("-")
    let mutable i = if negative || text.StartsWith("+") then 1 else 0
    let mutable valid = i < text.Length
    // Accumulate negatively so that Int32.MinValue is representable.
    let limit = if negative then System.Int32.MinValue else -System.Int32.MaxValue
    let mutable n = 0
    while valid && i < text.Length do
        let digit = int text.[i] - int '0'
        if digit < 0 || digit > 9 then valid <- false
        elif n < (limit + digit) / 10 then n <- limit
        else n <- n * 10 - digit
        i <- i + 1
    if valid then Some (if negative then n else -n) else None

let private supportsIntegerValue allowNegative (value: string) =
    match cssInteger value with
    | Some n -> allowNegative || n >= 0
    | _ -> false

let private splitTopLevelWhitespace (value: string) =
    let parts = ResizeArray<string>()
    let sb = System.Text.StringBuilder()
    let mutable depth = 0
    let flush () =
        if sb.Length > 0 then
            parts.Add(sb.ToString())
            sb.Clear() |> ignore
    for ch in value do
        match ch with
        | '(' -> depth <- depth + 1; sb.Append(ch) |> ignore
        | ')' -> depth <- max 0 (depth - 1); sb.Append(ch) |> ignore
        | c when System.Char.IsWhiteSpace c && depth = 0 -> flush ()
        | _ -> sb.Append(ch) |> ignore
    flush ()
    parts |> Seq.toList

let private supportsLengthList minCount maxCount allowNegative allowAuto allowNormal (value: string) =
    let parts = splitTopLevelWhitespace value
    parts.Length >= minCount
    && parts.Length <= maxCount
    && parts |> List.forall (fun p ->
        (allowAuto && p = "auto")
        || (allowNormal && p = "normal")
        || supportsLengthValue allowNegative false p)

let private borderStyleKeywords =
    Set.ofList ["none"; "hidden"; "dotted"; "dashed"; "solid"; "double"; "groove"; "ridge"; "inset"; "outset"]

let private supportsBorderStyleValue (value: string) =
    Set.contains value borderStyleKeywords

let private supportsBorderWidthValue (value: string) =
    value = "thin" || value = "medium" || value = "thick" || supportsLengthValue false false value

let private supportsTokenList minCount maxCount predicate (value: string) =
    let parts = splitTopLevelWhitespace value
    parts.Length >= minCount
    && parts.Length <= maxCount
    && parts |> List.forall predicate

let private supportsBorderSideShorthand (value: string) =
    let parts = splitTopLevelWhitespace value
    if parts.IsEmpty || parts.Length > 3 then false
    else
        let mutable sawWidth = false
        let mutable sawStyle = false
        let mutable sawColor = false
        parts |> List.forall (fun p ->
            if not sawWidth && (p = "thin" || p = "medium" || p = "thick" || supportsLengthValue false false p) then
                sawWidth <- true
                true
            elif not sawStyle && supportsBorderStyleValue p then
                sawStyle <- true
                true
            elif not sawColor && supportsColorValue p then
                sawColor <- true
                true
            else false)

let private supportsBorderRadiusShorthand (value: string) =
    let slashParts = value.Split([|'/'|], 2)
    slashParts.Length <= 2
    && slashParts
       |> Array.forall (fun part -> supportsLengthList 1 4 false false false (part.Trim()))

let private splitSupportsTopLevelCommas (value: string) =
    let parts = ResizeArray<string>()
    let sb = System.Text.StringBuilder()
    let mutable depth = 0
    for ch in value do
        match ch with
        | '(' -> depth <- depth + 1; sb.Append(ch) |> ignore
        | ')' -> depth <- max 0 (depth - 1); sb.Append(ch) |> ignore
        | ',' when depth = 0 ->
            parts.Add(sb.ToString().Trim())
            sb.Clear() |> ignore
        | _ -> sb.Append(ch) |> ignore
    let last = sb.ToString().Trim()
    if last.Length > 0 then parts.Add(last)
    parts |> Seq.toList

/// Parse a (possibly multi-layer, comma-separated) background-position into per-layer
/// typed positions. Percent is applied to the remaining positioning area
/// (origin-size - image-size); Offset is an extra pixel displacement from that anchor.
let internal parseBackgroundPositionValues (posStr: string) : Style.BackgroundPositionValue list =
    let axis pct off : Style.BackgroundPositionAxis = { Percent = pct; Offset = off }
    let pos x y : Style.BackgroundPositionValue = { X = x; Y = y }
    let parsePct (s: string) =
        let s = s.Trim()
        if s.EndsWith("%") then
            match System.Double.TryParse(s.Substring(0, s.Length - 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
            | (true, v) -> Some v | _ -> None
        else None
    let parsePx (s: string) =
        let s = s.Trim()
        if s = "0" then Some 0.0
        elif s.EndsWith("px") then
            match System.Double.TryParse(s.Substring(0, s.Length - 2), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
            | (true, v) -> Some v | _ -> None
        else None
    let isXKeyword t = t = "left" || t = "right"
    let isYKeyword t = t = "top" || t = "bottom"
    let isEdge t = isXKeyword t || isYKeyword t
    let xKeyword t =
        match t with
        | "left" -> Some (axis 0.0 0.0)
        | "right" -> Some (axis 100.0 0.0)
        | "center" -> Some (axis 50.0 0.0)
        | _ -> parsePct t |> Option.map (fun pct -> axis pct 0.0)
    let yKeyword t =
        match t with
        | "top" -> Some (axis 0.0 0.0)
        | "bottom" -> Some (axis 100.0 0.0)
        | "center" -> Some (axis 50.0 0.0)
        | _ -> parsePct t |> Option.map (fun pct -> axis pct 0.0)
    let offsetFromEdge edge len =
        match edge with
        | "left" | "top" -> Some (axis 0.0 len)
        | "right" | "bottom" -> Some (axis 100.0 -len)
        | _ -> None
    let axisLength t = parsePx t |> Option.map (fun px -> axis 0.0 px)
    let xVal t = xKeyword t |> Option.orElseWith (fun () -> axisLength t)
    let yVal t = yKeyword t |> Option.orElseWith (fun () -> axisLength t)
    let parseOne (s: string) : Style.BackgroundPositionValue option =
        let toks = s.Trim().ToLowerInvariant().Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries)
        match toks.Length with
        | 1 ->
            match toks.[0] with
            | "left" -> Some (pos (axis 0.0 0.0) (axis 50.0 0.0))
            | "right" -> Some (pos (axis 100.0 0.0) (axis 50.0 0.0))
            | "top" -> Some (pos (axis 50.0 0.0) (axis 0.0 0.0))
            | "bottom" -> Some (pos (axis 50.0 0.0) (axis 100.0 0.0))
            | "center" -> Some (pos (axis 50.0 0.0) (axis 50.0 0.0))
            | t -> xVal t |> Option.map (fun x -> pos x (axis 50.0 0.0))
        | 2 ->
            match toks.[0], parsePx toks.[1] with
            | edge, Some len when isXKeyword edge ->
                offsetFromEdge edge len |> Option.map (fun x -> pos x (axis 50.0 0.0))
            | edge, Some len when isYKeyword edge ->
                offsetFromEdge edge len |> Option.map (fun y -> pos (axis 50.0 0.0) y)
            | _ ->
                let (xs, ys) = if isYKeyword toks.[0] || isXKeyword toks.[1] then (toks.[1], toks.[0]) else (toks.[0], toks.[1])
                match xVal xs, yVal ys with Some x, Some y -> Some (pos x y) | _ -> None
        | 3 ->
            match parsePx toks.[1], parsePx toks.[2] with
            | Some len, _ when isEdge toks.[0] ->
                match offsetFromEdge toks.[0] len with
                | Some first when isXKeyword toks.[0] -> yVal toks.[2] |> Option.map (fun y -> pos first y)
                | Some first when isYKeyword toks.[0] -> xVal toks.[2] |> Option.map (fun x -> pos x first)
                | _ -> None
            | _, Some len when isEdge toks.[1] ->
                match offsetFromEdge toks.[1] len with
                | Some second when isXKeyword toks.[1] -> yVal toks.[0] |> Option.map (fun y -> pos second y)
                | Some second when isYKeyword toks.[1] -> xVal toks.[0] |> Option.map (fun x -> pos x second)
                | _ -> None
            | _ -> None
        | 4 ->
            match parsePx toks.[1], parsePx toks.[3] with
            | Some len1, Some len2 when isEdge toks.[0] && isEdge toks.[2] ->
                match offsetFromEdge toks.[0] len1, offsetFromEdge toks.[2] len2 with
                | Some a, Some b when isXKeyword toks.[0] && isYKeyword toks.[2] -> Some (pos a b)
                | Some a, Some b when isYKeyword toks.[0] && isXKeyword toks.[2] -> Some (pos b a)
                | _ -> None
            | _ -> None
        | _ -> None
    splitSupportsTopLevelCommas posStr |> Seq.choose parseOne |> List.ofSeq

/// The legacy projection can represent only layers without pixel offsets.
let private percentPositions (values: Style.BackgroundPositionValue list) =
    values |> List.choose (fun p ->
        if p.X.Offset = 0.0 && p.Y.Offset = 0.0 then Some (p.X.Percent, p.Y.Percent)
        else None)

let private supportsUrlFunction (value: string) =
    let text = value.Trim()
    let lower = text.ToLowerInvariant()
    if lower.StartsWith("url(") && text.EndsWith(")") then
        let inner = text.Substring(4, text.Length - 5).Trim()
        inner.Length > 0 && inner.IndexOf('(') < 0 && inner.IndexOf(')') < 0
    else false

let private supportsImageLayerValue (value: string) =
    let text = value.Trim()
    let lower = text.ToLowerInvariant()
    lower = "none" ||
    supportsUrlFunction text ||
    (CssParser.parseGradientLayer text |> Option.isSome)

let private supportsImageValue (value: string) =
    let layers = splitSupportsTopLevelCommas value
    not layers.IsEmpty && layers |> List.forall supportsImageLayerValue

let private supportsBackgroundRepeatValue (value: string) =
    let layers = splitSupportsTopLevelCommas value
    let isSupported (layer: string) =
        match layer.Trim() with
        | "repeat" | "repeat-x" | "repeat-y" | "no-repeat" | "space" | "round" -> true
        | _ -> false
    not layers.IsEmpty
    && layers |> List.forall isSupported

let private supportsBackgroundBoxValue (value: string) =
    let layers = splitSupportsTopLevelCommas value
    let isSupported (layer: string) =
        match layer.Trim() with
        | "border-box" | "padding-box" | "content-box" -> true
        | _ -> false
    not layers.IsEmpty
    && layers |> List.forall isSupported

let private supportsBackgroundClipValue (value: string) =
    let layers = splitSupportsTopLevelCommas value
    let isSupported (layer: string) =
        match layer.Trim().ToLowerInvariant() with
        | "border-box" | "padding-box" | "content-box" | "text" -> true
        | _ -> false
    not layers.IsEmpty
    && layers |> List.forall isSupported

let private supportsBackgroundAttachmentValue (value: string) =
    match value.Trim() with
    | "scroll" | "fixed" | "local" -> true
    | _ -> false

let private supportsBackgroundSizeComponent (value: string) =
    value = "auto" || supportsLengthValue false false value

let private supportsBackgroundSizeLayer (value: string) =
    let parts = splitTopLevelWhitespace value
    match parts with
    | ["cover"] | ["contain"] | ["auto"] -> true
    | [one] -> supportsBackgroundSizeComponent one
    | [w; h] -> supportsBackgroundSizeComponent w && supportsBackgroundSizeComponent h
    | _ -> false

let private supportsBackgroundSizeValue (value: string) =
    let layers = splitSupportsTopLevelCommas value
    not layers.IsEmpty && layers |> List.forall supportsBackgroundSizeLayer

let private supportsBackgroundPositionValue (value: string) =
    let layers = splitSupportsTopLevelCommas value
    not layers.IsEmpty && (parseBackgroundPositionValues value).Length = layers.Length

let private supportsKnownPropertyValue prop value =
    if supportsCssWideKeyword value then true
    else
        match prop with
        | "display" -> Set.contains value supportedDisplayValues
        | "color" | "background-color" | "outline-color" | "caret-color" | "accent-color"
        | "text-decoration-color" | "border-top-color" | "border-right-color" | "border-bottom-color" | "border-left-color"
        | "border-block-start-color" | "border-block-end-color" | "border-inline-start-color" | "border-inline-end-color"
        | "column-rule-color" -> supportsColorValue value
        | "width" | "height" | "min-width" | "max-width" | "min-height" | "max-height"
        | "flex-basis" | "column-width" ->
            value = "auto"
            || value = "min-content"
            || value = "max-content"
            || value = "fit-content"
            || supportsLengthValue false false value
        | "top" | "right" | "bottom" | "left" | "margin-top" | "margin-right" | "margin-bottom" | "margin-left"
        | "margin-inline-start" | "margin-inline-end" | "margin-block-start" | "margin-block-end"
        | "inset-inline-start" | "inset-inline-end" | "inset-block-start" | "inset-block-end"
        | "letter-spacing" | "word-spacing" | "text-indent" | "outline-offset" ->
            value = "auto" || value = "normal" || supportsLengthValue true false value
        | "padding-top" | "padding-right" | "padding-bottom" | "padding-left"
        | "padding-inline-start" | "padding-inline-end" | "padding-block-start" | "padding-block-end"
        | "gap" | "row-gap" | "column-gap" | "outline-width"
        | "border-top-width" | "border-right-width" | "border-bottom-width" | "border-left-width"
        | "border-block-start-width" | "border-block-end-width" | "border-inline-start-width" | "border-inline-end-width"
        | "column-rule-width" | "overflow-clip-margin" ->
            value = "normal" || value = "thin" || value = "medium" || value = "thick" || supportsLengthValue false false value
        | "margin" -> supportsLengthList 1 4 true true false value
        | "padding" -> supportsLengthList 1 4 false false false value
        | "margin-inline" | "margin-block" | "inset-inline" | "inset-block" -> supportsLengthList 1 2 true true false value
        | "padding-inline" | "padding-block" -> supportsLengthList 1 2 false false false value
        | "border-width" | "border-inline-width" | "border-block-width" -> supportsTokenList 1 4 supportsBorderWidthValue value
        | "border-style" | "border-inline-style" | "border-block-style" -> supportsTokenList 1 4 supportsBorderStyleValue value
        | "border-color" | "border-inline-color" | "border-block-color" -> supportsTokenList 1 4 supportsColorValue value
        | "border-radius" | "border-top-left-radius" | "border-top-right-radius" | "border-bottom-right-radius" | "border-bottom-left-radius"
        | "border-start-start-radius" | "border-start-end-radius" | "border-end-start-radius" | "border-end-end-radius" ->
            supportsBorderRadiusShorthand value
        | "border" | "border-top" | "border-right" | "border-bottom" | "border-left"
        | "border-block" | "border-inline" | "border-block-start" | "border-block-end" | "border-inline-start" | "border-inline-end" ->
            supportsBorderSideShorthand value
        | "outline" ->
            supportsBorderSideShorthand value
        | "background-image" ->
            supportsImageValue value
        | "background-position" ->
            supportsBackgroundPositionValue value
        | "background-size" ->
            supportsBackgroundSizeValue value
        | "background-repeat" ->
            supportsBackgroundRepeatValue value
        | "background-origin" ->
            supportsBackgroundBoxValue value
        | "background-clip" | "-webkit-background-clip" ->
            supportsBackgroundClipValue value
        | "background-attachment" ->
            supportsBackgroundAttachmentValue value
        | "list-style-image" | "border-image-source" ->
            supportsImageLayerValue value
        | "border-shape" ->
            let v = value.Trim().ToLowerInvariant()
            v = "none" || v.StartsWith("rect(") || v.StartsWith("shape(") || v.StartsWith("polygon(")
            || v.StartsWith("circle(") || v.StartsWith("ellipse(") || v.StartsWith("inset(")
        | "font-size" -> value = "larger" || value = "smaller" || value = "medium" || supportsLengthValue false false value
        | "line-height" -> value = "normal" || supportsLengthValue false true value
        | "opacity" | "flex-grow" | "flex-shrink" -> supportsNumberValue false value
        | "order" | "z-index" | "orphans" | "widows" -> value = "auto" || supportsIntegerValue true value
        | _ ->
            match Map.tryFind prop supportedKeywordValues with
            | Some values -> Set.contains value values
            | None -> true

/// Evaluate @supports condition: checks if (property: value) pairs reference known CSS properties
let rec evaluateSupportsCondition (condition: string) : bool =
    let c = condition.Trim()
    // Handle "not (...)"
    if c.StartsWith("not ") || c.StartsWith("not(") then
        not (evaluateSupportsCondition (stripBalancedOuterParens (c.Substring(3))))
    // Handle "(...) and (...)" / "(...) or (...)"
    elif c.Contains(") and (") then
        c.Split(") and (", System.StringSplitOptions.RemoveEmptyEntries)
        |> Array.forall (fun part -> evaluateSupportsCondition (part.Trim().TrimStart('(').TrimEnd(')')))
    elif c.Contains(") or (") then
        c.Split(") or (", System.StringSplitOptions.RemoveEmptyEntries)
        |> Array.exists (fun part -> evaluateSupportsCondition (part.Trim().TrimStart('(').TrimEnd(')')))
    elif evaluateSupportsSelectorFunction c then
        true
    else
        // Single condition: (property: value) or property: value
        let inner = stripBalancedOuterParens c
        let colonIdx = inner.IndexOf(':')
        if colonIdx > 0 then
            let prop = inner.Substring(0, colonIdx).Trim().ToLowerInvariant()
            let value = inner.Substring(colonIdx + 1).Trim().ToLowerInvariant()
            // Vendor-prefixed → unsupported; custom props always supported.
            if prop.StartsWith("--") then true
            elif prop.StartsWith("-") then false
            elif not (knownSupportsProperties.Contains(prop)) then false
            else supportsKnownPropertyValue prop value
        else
            false  // Can't parse, don't match

/// Pre-parsed @container condition and query for zero-allocation evaluation per element.
[<Literal>]
let private ContainerOpInvalid = -1
[<Literal>]
let private ContainerOpMinWidth = 0
[<Literal>]
let private ContainerOpMaxWidth = 1
[<Literal>]
let private ContainerOpMinHeight = 2
[<Literal>]
let private ContainerOpMaxHeight = 3
[<Literal>]
let private ContainerOpWidthGe = 4
[<Literal>]
let private ContainerOpWidthLe = 5
[<Literal>]
let private ContainerOpWidthGt = 6
[<Literal>]
let private ContainerOpWidthLt = 7
[<Literal>]
let private ContainerOpWidthEq = 8
[<Literal>]
let private ContainerOpHeightGe = 9
[<Literal>]
let private ContainerOpHeightLe = 10
[<Literal>]
let private ContainerOpHeightGt = 11
[<Literal>]
let private ContainerOpHeightLt = 12
[<Literal>]
let private ContainerOpHeightEq = 13

type private ParsedContainerCond = { Op: int; Value: float }
type private ParsedContainerQuery = { NameFilter: string option; Conds: ParsedContainerCond[] }

let private parseSingleContainerCondition (cond: string) : ParsedContainerCond =
    let c = cond.Trim().TrimStart('(').TrimEnd(')').Trim()
    // Normalize tokenized values: "500 px" → "500px", "1.5 em" → "1.5em", "16 rem" → "16rem"
    let c = CssScan.collapseUnitSpacing c
    let parseLength (s: string) =
        let s = s.Trim().TrimEnd(')')
        if s.EndsWith("px") then
            match System.Double.TryParse(s.Replace("px", "").Trim()) with
            | true, v -> Some v
            | _ -> None
        elif s.EndsWith("em") || s.EndsWith("rem") then
            match System.Double.TryParse(s.Replace("em", "").Replace("r", "").Trim()) with
            | true, v -> Some (v * 16.0)
            | _ -> None
        else
            match System.Double.TryParse(s.Trim()) with
            | true, v -> Some v
            | _ -> None
    let make op = function Some v -> { Op = op; Value = v } | None -> { Op = ContainerOpInvalid; Value = 0.0 }
    let cl = c.ToLowerInvariant()
    if cl.StartsWith("min-width") then
        make ContainerOpMinWidth (parseLength (cl.Substring(cl.IndexOf(':') + 1)))
    elif cl.StartsWith("max-width") then
        make ContainerOpMaxWidth (parseLength (cl.Substring(cl.IndexOf(':') + 1)))
    elif cl.StartsWith("min-height") then
        make ContainerOpMinHeight (parseLength (cl.Substring(cl.IndexOf(':') + 1)))
    elif cl.StartsWith("max-height") then
        make ContainerOpMaxHeight (parseLength (cl.Substring(cl.IndexOf(':') + 1)))
    elif cl.StartsWith("width") then
        let rest = cl.Substring(5).Trim()
        if rest.StartsWith(">=") then make ContainerOpWidthGe (parseLength (rest.Substring(2)))
        elif rest.StartsWith("<=") then make ContainerOpWidthLe (parseLength (rest.Substring(2)))
        elif rest.StartsWith(">") then make ContainerOpWidthGt (parseLength (rest.Substring(1)))
        elif rest.StartsWith("<") then make ContainerOpWidthLt (parseLength (rest.Substring(1)))
        elif rest.StartsWith(":") then make ContainerOpWidthEq (parseLength (rest.Substring(1)))
        else { Op = ContainerOpInvalid; Value = 0.0 }
    elif cl.StartsWith("height") then
        let rest = cl.Substring(6).Trim()
        if rest.StartsWith(">=") then make ContainerOpHeightGe (parseLength (rest.Substring(2)))
        elif rest.StartsWith("<=") then make ContainerOpHeightLe (parseLength (rest.Substring(2)))
        elif rest.StartsWith(">") then make ContainerOpHeightGt (parseLength (rest.Substring(1)))
        elif rest.StartsWith("<") then make ContainerOpHeightLt (parseLength (rest.Substring(1)))
        elif rest.StartsWith(":") then make ContainerOpHeightEq (parseLength (rest.Substring(1)))
        else { Op = ContainerOpInvalid; Value = 0.0 }
    else { Op = ContainerOpInvalid; Value = 0.0 }

let private parsedContainerQueryCache =
    System.Collections.Generic.Dictionary<string, ParsedContainerQuery>(System.StringComparer.Ordinal)

let private parseContainerQueryOnce (query: string) : ParsedContainerQuery =
    lock parsedContainerQueryCache (fun () ->
        match parsedContainerQueryCache.TryGetValue query with
        | true, parsed -> parsed
        | _ ->
            let q = query.Trim()
            let (nameFilter, condPart) =
                let parenIdx = q.IndexOf('(')
                if parenIdx <= 0 then (None, q)
                else
                    let before = q.Substring(0, parenIdx).Trim()
                    if before.Length > 0 then (Some before, q.Substring(parenIdx))
                    else (None, q)
            let conds =
                if condPart.Contains(") and (") then
                    condPart.Split(") and (", System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map parseSingleContainerCondition
                else
                    [| parseSingleContainerCondition condPart |]
            let parsed = { NameFilter = nameFilter; Conds = conds }
            if parsedContainerQueryCache.Count >= 512 then parsedContainerQueryCache.Clear()
            parsedContainerQueryCache.[query] <- parsed
            parsed)

let private evalParsedContainerCond (c: ParsedContainerCond) (w: float) (h: float) : bool =
    match c.Op with
    | ContainerOpMinWidth -> w >= c.Value
    | ContainerOpMaxWidth -> w <= c.Value
    | ContainerOpMinHeight -> h >= c.Value
    | ContainerOpMaxHeight -> h <= c.Value
    | ContainerOpWidthGe -> w >= c.Value
    | ContainerOpWidthLe -> w <= c.Value
    | ContainerOpWidthGt -> w > c.Value
    | ContainerOpWidthLt -> w < c.Value
    | ContainerOpWidthEq -> abs (w - c.Value) < 0.5
    | ContainerOpHeightGe -> h >= c.Value
    | ContainerOpHeightLe -> h <= c.Value
    | ContainerOpHeightGt -> h > c.Value
    | ContainerOpHeightLt -> h < c.Value
    | ContainerOpHeightEq -> abs (h - c.Value) < 0.5
    | _ -> false

let private evaluateParsedContainerQuery (pq: ParsedContainerQuery) (containers: ContainerInfo list) : bool =
    let container =
        match pq.NameFilter with
        | Some name ->
            let rec find = function
                | [] -> None
                | (c: ContainerInfo) :: rest -> if c.Name = Some name then Some c else find rest
            find containers
        | None ->
            match containers with c :: _ -> Some c | [] -> None
    match container with
    | None -> false
    | Some c ->
        let mutable ok = true
        let mutable i = 0
        while ok && i < pq.Conds.Length do
            if not (evalParsedContainerCond pq.Conds.[i] c.Width c.Height) then ok <- false
            i <- i + 1
        ok

/// Evaluate a container query against the nearest matching container
let evaluateContainerQuery (query: string) (containers: ContainerInfo list) : bool =
    if containers.IsEmpty then false
    else evaluateParsedContainerQuery (parseContainerQueryOnce query) containers

/// Recursively flatten StyleSheetItems into Rules, evaluating @media queries
let rec flattenRules (viewportWidth: float) (viewportHeight: float) (items: StyleSheetItem list) : Rule list =
    items |> List.collect (function
        | CssParser.NormalRule rule -> [rule]
        | CssParser.MediaRule mediaRule ->
            if evaluateMediaQuery mediaRule.Query viewportWidth viewportHeight then
                flattenRules viewportWidth viewportHeight mediaRule.Items
            else []
        | CssParser.SupportsRule sr ->
            if evaluateSupportsCondition sr.Condition then
                flattenRules viewportWidth viewportHeight sr.Items
            else []
        | CssParser.LayerRule lr ->
            flattenRules viewportWidth viewportHeight lr.Items
        | CssParser.ContainerRule _ ->
            // Container rules are evaluated per-element against ancestor container context
            // They are handled by matchRulesIndexed when container info is available
            []
        | _ -> [])

let private collectLayeredStyleDecls
    (viewportWidth: float)
    (viewportHeight: float)
    (collectRuleDecls: int -> CssParser.Rule -> MatchedDecl list)
    (items: StyleSheetItem list)
    : MatchedDecl list =
    let mutable nameToIndex = Map.empty<string, int>
    let mutable nextLayer = 0
    let registerName n =
        match Map.tryFind n nameToIndex with
        | Some existing -> existing
        | None ->
            let i = nextLayer
            nameToIndex <- Map.add n i nameToIndex
            nextLayer <- nextLayer + 1
            i
    let registerAnonymous () =
        let i = nextLayer
        nextLayer <- nextLayer + 1
        i
    let results = ResizeArray<MatchedDecl>()
    let addDecls activeLayer decls =
        match activeLayer with
        | Some layerOrder ->
            decls |> List.iter (fun d -> results.Add { d with LayerOrder = layerOrder })
        | None ->
            decls |> List.iter results.Add

    let rec collectItems activeLayer activeLayerName ruleIdx items =
        let mutable nextRuleIdx = ruleIdx
        for item in items do
            match item with
            | CssParser.NormalRule rule ->
                collectRuleDecls (nextRuleIdx * 1000) rule |> addDecls activeLayer
                nextRuleIdx <- nextRuleIdx + 1
            | CssParser.MediaRule mediaRule ->
                if evaluateMediaQuery mediaRule.Query viewportWidth viewportHeight then
                    nextRuleIdx <- collectItems activeLayer activeLayerName nextRuleIdx mediaRule.Items
            | CssParser.SupportsRule sr ->
                if evaluateSupportsCondition sr.Condition then
                    nextRuleIdx <- collectItems activeLayer activeLayerName nextRuleIdx sr.Items
            | CssParser.LayerRule lr ->
                let layerName =
                    match lr.Name with
                    | Some n ->
                        match activeLayerName with
                        | Some parent -> Some (parent + "." + n)
                        | None -> Some n
                    | None -> None
                let layerOrder =
                    match layerName with
                    | Some n -> registerName n
                    | None -> registerAnonymous ()
                nextRuleIdx <- collectItems (Some layerOrder) layerName nextRuleIdx lr.Items
            | CssParser.LayerStatement names ->
                for n in names do
                    let qualified =
                        match activeLayerName with
                        | Some parent -> parent + "." + n
                        | None -> n
                    registerName qualified |> ignore
            | _ -> ()
        nextRuleIdx

    collectItems None None 0 items |> ignore
    results |> Seq.toList

let private rawRuleDeclarations origin orderBase layerOrder spec (rule: CssParser.Rule) =
    rule.Declarations
    |> List.mapi (fun i d ->
        { Property = d.Property; Value = d.Value; Important = d.Important; Order = orderBase + i
          Origin = origin; Specificity = spec; LayerOrder = layerOrder })

let private preparedRuleDeclarations (indexed: IndexedStylesheet) origin orderBase layerOrder spec (rule: CssParser.Rule) =
    indexed.PreparedDeclarations.[box rule]
    |> List.map (fun d ->
        { d with Order = orderBase + d.Order; Origin = origin; Specificity = spec; LayerOrder = layerOrder })

// This pseudo-element styles a platform control, not the originating element or a
// generated box. Cascade its display separately, with the original selector weight.
let private scrollbarDisplayProperty = "\u0002scrollbar-display"

let private scrollbarDeclarations origin orderBase layerOrder predicate (selectors, decls) =
    let mutable specificityOfMatch = None
    for selector, subject in selectors do
        if predicate subject then
            let spec = specificity selector
            specificityOfMatch <- Some (match specificityOfMatch with Some current -> Specificity.max current spec | None -> spec)
    match specificityOfMatch with
    | Some spec ->
        decls |> List.map (fun (i, (decl: Declaration)) ->
            { Property = scrollbarDisplayProperty; Value = decl.Value; Important = decl.Important; Order = orderBase + i
              Origin = origin; Specificity = spec; LayerOrder = layerOrder })
    | None -> []

/// Match stylesheet rules against element (with optional interactive state and sibling context)
let matchRules (stylesheet: StyleSheet) (elem: Element) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) (viewportWidth: float) (viewportHeight: float) : MatchedDecl list =
    let collectRuleDecls orderBase (rule: CssParser.Rule) =
        let predicate = matches elem interactiveState siblingCtx matchCtx
        let origin = originForRuleIndex documentUaRuleCount documentUserRuleCount (orderBase / 1000)
        let ordinary =
            match rule.Selectors |> List.tryFind predicate with
            | Some selector -> rawRuleDeclarations origin orderBase -1 (specificity selector) rule
            | None -> []
        match scrollbarRule rule with
        | Some scrollbar -> ordinary @ scrollbarDeclarations origin orderBase -1 predicate scrollbar
        | None -> ordinary
    collectLayeredStyleDecls viewportWidth viewportHeight collectRuleDecls stylesheet

/// Recursively collect declarations from indexed conditional/group rules while carrying
/// CSS cascade layer order. Layers are ordered by first matching appearance of their
/// name; anonymous layers each get a fresh slot. Statement-form @layer a, b, c;
/// pre-registers names in declared order, so later blocks reopening those names reuse
/// the declared precedence.
let private collectLayeredIndexedDecls
    (viewportWidth: float)
    (viewportHeight: float)
    (itemOrderStride: int)
    (ruleOrderStride: int)
    (uaCount: int)
    (userCount: int)
    (collectRuleDecls: CascadeOrigin -> int -> CssParser.Rule -> MatchedDecl list)
    (indexedItems: IndexedStyleSheetItem list)
    : MatchedDecl list =
    let mutable nameToIndex = Map.empty<string, int>
    let mutable next = 0
    let registerName n =
        match Map.tryFind n nameToIndex with
        | Some existing -> existing
        | None ->
            let i = next
            nameToIndex <- Map.add n i nameToIndex
            next <- next + 1
            i
    let registerAnonymous () =
        let i = next
        next <- next + 1
        i
    let results = ResizeArray<MatchedDecl>()
    let addDecls activeLayer decls =
        match activeLayer with
        | Some layerOrder ->
            decls
            |> List.iter (fun d -> results.Add { d with LayerOrder = layerOrder })
        | None ->
            decls |> List.iter results.Add

    let rec collectItems origin orderSlot activeLayer activeLayerName nestedIdx items =
        let mutable nextNestedIdx = nestedIdx
        for item in items do
            match item with
            | CssParser.NormalRule rule ->
                let orderBase = (orderSlot + nextNestedIdx) * ruleOrderStride
                collectRuleDecls origin orderBase rule |> addDecls activeLayer
                nextNestedIdx <- nextNestedIdx + 1
            | CssParser.MediaRule mediaRule ->
                if evaluateMediaQuery mediaRule.Query viewportWidth viewportHeight then
                    nextNestedIdx <- collectItems origin orderSlot activeLayer activeLayerName nextNestedIdx mediaRule.Items
            | CssParser.SupportsRule sr ->
                if evaluateSupportsCondition sr.Condition then
                    nextNestedIdx <- collectItems origin orderSlot activeLayer activeLayerName nextNestedIdx sr.Items
            | CssParser.LayerRule lr ->
                let layerName =
                    match lr.Name with
                    | Some n ->
                        match activeLayerName with
                        | Some parent -> Some (parent + "." + n)
                        | None -> Some n
                    | None -> None
                let layerOrder =
                    match layerName with
                    | Some n -> registerName n
                    | None -> registerAnonymous ()
                nextNestedIdx <- collectItems origin orderSlot (Some layerOrder) layerName nextNestedIdx lr.Items
            | CssParser.LayerStatement names ->
                for n in names do
                    let qualified =
                        match activeLayerName with
                        | Some parent -> parent + "." + n
                        | None -> n
                    registerName qualified |> ignore
            | _ -> ()
        nextNestedIdx

    ignore itemOrderStride
    indexedItems
    |> List.sortBy (fun indexedItem -> indexedItem.ItemIndex)
    |> List.iter (fun indexedItem ->
        let origin = originForRuleIndex uaCount userCount indexedItem.ItemIndex
        match indexedItem.Item with
        | CssParser.LayerStatement names ->
            for n in names do registerName n |> ignore
        | _ ->
            collectItems origin indexedItem.OrderSlot None None 0 [indexedItem.Item] |> ignore)
    results |> Seq.toList

/// A rule inside @media / @supports / @layer, as collectLayeredIndexedDecls would reach it in one
/// media environment: its place in the cascade is fixed by the walk, not by the element.
type private GroupedRule = {
    Rule: CssParser.Rule
    Origin: CascadeOrigin
    OrderBase: int
    LayerOrder: int option
}

/// The grouped rules that apply in one media environment, in source order, bucketed by key
/// selector like the top-level rules.
type private GroupedRuleIndex = {
    Rules: GroupedRule[]
    ById: Map<string, int list>
    ByClass: Map<string, int list>
    ByTag: Map<string, int list>
    ByAttr: Map<string, int list>
    ByRoot: int list
    Universal: int list
    ElemById: System.Collections.Generic.Dictionary<string, IndexedArm[]>
    ElemByClass: System.Collections.Generic.Dictionary<string, IndexedArm[]>
    ElemByTag: System.Collections.Generic.Dictionary<string, IndexedArm[]>
    ElemByAttr: System.Collections.Generic.Dictionary<string, IndexedArm[]>
    ElemByRoot: IndexedArm[]
    ElemUniversal: IndexedArm[]
    ElemScrollbarRules: GroupedRule[]
    PseudoPositions: int[]
}

let private emptyGroupedRuleIndex : GroupedRuleIndex =
    {
        Rules = [||]
        ById = Map.empty
        ByClass = Map.empty
        ByTag = Map.empty
        ByAttr = Map.empty
        ByRoot = []
        Universal = []
        ElemById = System.Collections.Generic.Dictionary<string, IndexedArm[]>(System.StringComparer.Ordinal)
        ElemByClass = System.Collections.Generic.Dictionary<string, IndexedArm[]>(System.StringComparer.Ordinal)
        ElemByTag = System.Collections.Generic.Dictionary<string, IndexedArm[]>(System.StringComparer.Ordinal)
        ElemByAttr = System.Collections.Generic.Dictionary<string, IndexedArm[]>(System.StringComparer.Ordinal)
        ElemByRoot = [||]
        ElemUniversal = [||]
        ElemScrollbarRules = [||]
        PseudoPositions = [||]
    }

let private buildGroupedRuleIndexFromRules
    (scrollbarMap: System.Collections.Generic.Dictionary<obj, (Selector * Selector) list * (int * Declaration) list>)
    (rules: GroupedRule[])
    : GroupedRuleIndex =
    if rules.Length = 0 then emptyGroupedRuleIndex
    else
    let mutable byId = Map.empty
    let mutable byClass = Map.empty
    let mutable byTag = Map.empty
    let mutable byAttr = Map.empty
    let mutable byRoot = []
    let mutable universal = []
    let add key position (bucket: Map<string, int list>) =
        match Map.tryFind key bucket with
        | Some positions -> Map.add key (position :: positions) bucket
        | None -> Map.add key [ position ] bucket
    let elemByIdRa = System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>(System.StringComparer.Ordinal)
    let elemByClassRa = System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>(System.StringComparer.Ordinal)
    let elemByTagRa = System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>(System.StringComparer.Ordinal)
    let elemByAttrRa = System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>(System.StringComparer.Ordinal)
    let elemByRoot = ResizeArray<IndexedArm>()
    let elemUniversal = ResizeArray<IndexedArm>()
    let elemScrollbarRules = ResizeArray<GroupedRule>()
    let pseudoPositions = ResizeArray<int>()
    let addArmBucket (dict: System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>) (k: string) (arm: IndexedArm) =
        match dict.TryGetValue k with
        | true, ra -> ra.Add arm
        | _ ->
            let ra = ResizeArray<IndexedArm>()
            ra.Add arm
            dict.[k] <- ra
    let toArmDict (src: System.Collections.Generic.Dictionary<string, ResizeArray<IndexedArm>>) =
        let dst = System.Collections.Generic.Dictionary<string, IndexedArm[]>(System.StringComparer.Ordinal)
        for KeyValue(k, ra) in src do dst.[k] <- ra.ToArray()
        dst
    for position in rules.Length - 1 .. -1 .. 0 do
        let g = rules.[position]
        let keys = g.Rule.Selectors |> List.collect getSelectorKeys |> List.distinct
        for key in keys do
            match key with
            | IdKey id -> byId <- add id position byId
            | ClassKey cls -> byClass <- add cls position byClass
            | TagKey tag -> byTag <- add tag position byTag
            | AttrKey attr -> byAttr <- add attr position byAttr
            | RootKey -> byRoot <- position :: byRoot
            | UniversalKey -> universal <- position :: universal
    for position = 0 to rules.Length - 1 do
        let g = rules.[position]
        if scrollbarMap.Count > 0 && scrollbarMap.ContainsKey(box g.Rule) then
            elemScrollbarRules.Add g
        let layerOrder = Option.defaultValue -1 g.LayerOrder
        let mutable hasPseudo = false
        let mutable armIdx = 0
        for selector in g.Rule.Selectors do
            if selectorHasPseudoElement selector then
                hasPseudo <- true
            else
                let ancLo, ancHi = requiredAncestorBloom selector
                let arm = {
                    Rule = g.Rule
                    Selector = selector
                    Specificity = specificity selector
                    ArmIndex = armIdx
                    RuleIndex = position
                    OrderBase = g.OrderBase
                    LayerOrder = layerOrder
                    Origin = g.Origin
                    AncestorBloomLo = ancLo
                    AncestorBloomHi = ancHi
                }
                for key in getSelectorKeys selector do
                    match key with
                    | IdKey id -> addArmBucket elemByIdRa id arm
                    | ClassKey cls -> addArmBucket elemByClassRa cls arm
                    | TagKey tag -> addArmBucket elemByTagRa tag arm
                    | AttrKey attr -> addArmBucket elemByAttrRa attr arm
                    | RootKey -> elemByRoot.Add arm
                    | UniversalKey -> elemUniversal.Add arm
            armIdx <- armIdx + 1
        if hasPseudo then pseudoPositions.Add position
    {
        Rules = rules
        ById = byId
        ByClass = byClass
        ByTag = byTag
        ByAttr = byAttr
        ByRoot = byRoot
        Universal = universal
        ElemById = toArmDict elemByIdRa
        ElemByClass = toArmDict elemByClassRa
        ElemByTag = toArmDict elemByTagRa
        ElemByAttr = toArmDict elemByAttrRa
        ElemByRoot = elemByRoot.ToArray()
        ElemUniversal = elemUniversal.ToArray()
        ElemScrollbarRules = elemScrollbarRules.ToArray()
        PseudoPositions = pseudoPositions.ToArray()
    }

/// The walk of collectLayeredIndexedDecls without an element: the same media and supports
/// evaluation, the same layer numbering and order bases, recording each rule it would try.
let private buildGroupedRuleIndex
    (scrollbarMap: System.Collections.Generic.Dictionary<obj, (Selector * Selector) list * (int * Declaration) list>)
    (viewportWidth: float)
    (viewportHeight: float)
    (itemOrderStride: int)
    (ruleOrderStride: int)
    (uaCount: int)
    (userCount: int)
    (indexedItems: IndexedStyleSheetItem list)
    : GroupedRuleIndex =
    let reached = ResizeArray<GroupedRule>()
    collectLayeredIndexedDecls
        viewportWidth viewportHeight itemOrderStride ruleOrderStride uaCount userCount
        (fun origin orderBase rule ->
            reached.Add { Rule = rule; Origin = origin; OrderBase = orderBase; LayerOrder = None }
            [ { Property = ""; Value = Keyword ""; Specificity = Specificity.zero; Order = reached.Count - 1
                Important = false; LayerOrder = -1; Origin = origin } ])
        indexedItems
    |> List.iter (fun marker ->
        // collectLayeredIndexedDecls stamps the layer of the group on each declaration it returns.
        if marker.LayerOrder >= 0 then
            let i = marker.Order
            reached.[i] <- { reached.[i] with LayerOrder = Some marker.LayerOrder })
    buildGroupedRuleIndexFromRules scrollbarMap (reached.ToArray())

let private groupedRuleIndexCache =
    System.Collections.Generic.Dictionary<obj, (float * float * MediaEnvironment * int * int) * GroupedRuleIndex>(HashIdentity.Reference)

/// The grouped-rule index of `indexed` for this viewport and media environment, built once.
let private groupedRuleIndexFor (indexed: IndexedStylesheet) (viewportWidth: float) (viewportHeight: float) itemOrderStride ruleOrderStride =
    let key = (viewportWidth, viewportHeight, currentMediaEnvironment, itemOrderStride, ruleOrderStride)
    lock groupedRuleIndexCache (fun () ->
        match groupedRuleIndexCache.TryGetValue (box indexed) with
        | true, (builtFor, index) when builtFor = key -> index
        | _ ->
            let index =
                buildGroupedRuleIndex indexed.ScrollbarRules viewportWidth viewportHeight itemOrderStride ruleOrderStride
                    indexed.UaRuleCount indexed.UserRuleCount (indexed.MediaRules @ indexed.OtherRules)
            // Keyed by index identity: an index no layout uses any more is never hit again.
            if groupedRuleIndexCache.Count >= 64 && not (groupedRuleIndexCache.ContainsKey(box indexed)) then
                groupedRuleIndexCache.Clear()
            groupedRuleIndexCache.[box indexed] <- (key, index)
            index)

type private PreparedContainerRule = {
    ItemIndex: int
    OrderSlot: int
    Query: ParsedContainerQuery
    Items: CssParser.StyleSheetItem list
}

type private ContainerIndexEntry = {
    Prepared: PreparedContainerRule[]
    mutable ViewportKey: float * float * MediaEnvironment * int * int
    mutable LastContainers: ContainerInfo list
    mutable LastIndex: GroupedRuleIndex
    ByMask: System.Collections.Generic.Dictionary<string, GroupedRuleIndex>
}

let private containerRuleIndexCache =
    System.Collections.Generic.Dictionary<obj, ContainerIndexEntry>(HashIdentity.Reference)

/// Key-indexed index of matching @container rules for this stylesheet, viewport/media, and container stack.
let private containerRuleIndexFor (indexed: IndexedStylesheet) (viewportWidth: float) (viewportHeight: float) (containers: ContainerInfo list) itemOrderStride ruleOrderStride : GroupedRuleIndex =
    if containers.IsEmpty || indexed.ContainerRules.IsEmpty then emptyGroupedRuleIndex
    else
    let vpKey = (viewportWidth, viewportHeight, currentMediaEnvironment, itemOrderStride, ruleOrderStride)
    let entry =
        lock containerRuleIndexCache (fun () ->
            match containerRuleIndexCache.TryGetValue (box indexed) with
            | true, existing -> existing
            | _ ->
                let prep = ResizeArray<PreparedContainerRule>()
                for item in indexed.ContainerRules do
                    match item.Item with
                    | CssParser.ContainerRule cr ->
                        prep.Add { ItemIndex = item.ItemIndex; OrderSlot = item.OrderSlot; Query = parseContainerQueryOnce cr.Query; Items = cr.Items }
                    | _ -> ()
                let created = {
                    Prepared = prep.ToArray()
                    ViewportKey = vpKey
                    LastContainers = []
                    LastIndex = emptyGroupedRuleIndex
                    ByMask = System.Collections.Generic.Dictionary<string, GroupedRuleIndex>(System.StringComparer.Ordinal)
                }
                if containerRuleIndexCache.Count >= 64 then containerRuleIndexCache.Clear()
                containerRuleIndexCache.[box indexed] <- created
                created)
    if entry.Prepared.Length = 0 then emptyGroupedRuleIndex
    else
    lock entry (fun () ->
        if entry.ViewportKey = vpKey && obj.ReferenceEquals(entry.LastContainers, containers) then
            entry.LastIndex
        else
            if entry.ViewportKey <> vpKey then
                entry.ByMask.Clear()
                entry.ViewportKey <- vpKey
                entry.LastContainers <- []
            let matchedIndices = ResizeArray<int>()
            for i = 0 to entry.Prepared.Length - 1 do
                if evaluateParsedContainerQuery entry.Prepared.[i].Query containers then
                    matchedIndices.Add i
            if matchedIndices.Count = 0 then
                entry.LastContainers <- containers
                entry.LastIndex <- emptyGroupedRuleIndex
                emptyGroupedRuleIndex
            else
                let sb = System.Text.StringBuilder(matchedIndices.Count * 3)
                for j = 0 to matchedIndices.Count - 1 do
                    if j > 0 then sb.Append(',') |> ignore
                    sb.Append(matchedIndices.[j]) |> ignore
                let maskKey = sb.ToString()
                let idx =
                    match entry.ByMask.TryGetValue maskKey with
                    | true, cached -> cached
                    | _ ->
                        let rules = ResizeArray<GroupedRule>()
                        for j = 0 to matchedIndices.Count - 1 do
                            let p = entry.Prepared.[matchedIndices.[j]]
                            let origin = originForRuleIndex indexed.UaRuleCount indexed.UserRuleCount p.ItemIndex
                            let nested = flattenRules viewportWidth viewportHeight p.Items
                            let mutable nestedIdx = 0
                            for rule in nested do
                                let orderBase = (p.OrderSlot + nestedIdx) * ruleOrderStride
                                nestedIdx <- nestedIdx + 1
                                rules.Add { Rule = rule; Origin = origin; OrderBase = orderBase; LayerOrder = None }
                        let built = buildGroupedRuleIndexFromRules indexed.ScrollbarRules (rules.ToArray())
                        if entry.ByMask.Count >= 128 then entry.ByMask.Clear()
                        entry.ByMask.[maskKey] <- built
                        built
                entry.LastContainers <- containers
                entry.LastIndex <- idx
                idx)

/// What collectLayeredIndexedDecls returns for an element with this id, classes, tag, attrs, and isRoot,
/// trying only the grouped rules whose key selector it can match, in the same order.
let private collectGroupedDeclsIndexed
    (index: GroupedRuleIndex)
    (elemId: string option)
    (elemClasses: string list)
    (elemTag: string)
    (elemAttrs: (string * string) list)
    (isRoot: bool)
    (collectRuleDecls: CascadeOrigin -> int -> int -> CssParser.Rule -> MatchedDecl list)
    : MatchedDecl list =
    let candidates = System.Collections.Generic.SortedSet<int>()
    let addAll (positions: int list) = for p in positions do candidates.Add p |> ignore
    match elemId with
    | Some id -> Map.tryFind id index.ById |> Option.iter addAll
    | None -> ()
    for cls in elemClasses do
        Map.tryFind cls index.ByClass |> Option.iter addAll
    Map.tryFind elemTag index.ByTag |> Option.iter addAll
    for k, _ in elemAttrs do
        Map.tryFind (k.ToLowerInvariant()) index.ByAttr |> Option.iter addAll
    if isRoot then addAll index.ByRoot
    addAll index.Universal
    [ for position in candidates do
        let rule = index.Rules.[position]
        yield! collectRuleDecls rule.Origin rule.OrderBase (Option.defaultValue -1 rule.LayerOrder) rule.Rule ]

let collectLayeredIndexedDeclsForDiagnostics
    (viewportWidth: float)
    (viewportHeight: float)
    (collectRuleDecls: CascadeOrigin -> int -> CssParser.Rule -> MatchedDecl list)
    (indexedItems: IndexedStyleSheetItem list)
    : MatchedDecl list =
    collectLayeredIndexedDecls
        viewportWidth
        viewportHeight
        itemOrderStride
        1000
        0
        0
        collectRuleDecls
        indexedItems

/// Per-pass diagnostic. A row is one rule, not one selector: a comma-list
/// enters the index as a rule and tries its arms in order until the first hit.
type CandidateRow = {
    Source: string; Order: int; Rule: CssParser.Rule
    mutable Visits: int
    Hits: int[]; Misses: int[]; WrongKey: int[]
}

type CandidateTrace = System.Collections.Generic.Dictionary<obj,CandidateRow>

let private traceCandidate (trace: CandidateTrace) source order (rule: CssParser.Rule)
                           elemId classes tag predicate =
    let row =
        match trace.TryGetValue (box rule) with
        | true, row -> row
        | _ ->
            let n = rule.Selectors.Length
            let row = { Source = source; Order = order; Rule = rule; Visits = 0
                        Hits = Array.zeroCreate n; Misses = Array.zeroCreate n; WrongKey = Array.zeroCreate n }
            trace.[box rule] <- row
            row
    row.Visits <- row.Visits + 1
    let mutable i = -1
    rule.Selectors |> List.tryFind (fun sel ->
        i <- i + 1
        let ok = predicate sel
        if ok then row.Hits.[i] <- row.Hits.[i] + 1
        else
            row.Misses.[i] <- row.Misses.[i] + 1
            let wrong =
                match getKeySelector sel with
                | Id id -> Some id <> elemId
                | Class c -> not (List.contains c classes)
                | Element t -> t <> tag
                | _ -> false
            if wrong then row.WrongKey.[i] <- row.WrongKey.[i] + 1
        ok)

let private traceArm (trace: CandidateTrace) source (arm: IndexedArm) elemId classes tag (matched: bool) =
    let row =
        match trace.TryGetValue (box arm.Rule) with
        | true, row -> row
        | _ ->
            let n = arm.Rule.Selectors.Length
            let row = { Source = source; Order = arm.OrderBase; Rule = arm.Rule; Visits = 0
                        Hits = Array.zeroCreate n; Misses = Array.zeroCreate n; WrongKey = Array.zeroCreate n }
            trace.[box arm.Rule] <- row
            row
    row.Visits <- row.Visits + 1
    let i = arm.ArmIndex
    if i >= 0 && i < row.Hits.Length then
        if matched then row.Hits.[i] <- row.Hits.[i] + 1
        else
            row.Misses.[i] <- row.Misses.[i] + 1
            let wrong =
                match getKeySelector arm.Selector with
                | Id id -> Some id <> elemId
                | Class c -> not (List.contains c classes)
                | Element t -> t <> tag
                | _ -> false
            if wrong then row.WrongKey.[i] <- row.WrongKey.[i] + 1

let private matchElementArmsIndexedUsing trace (indexed: IndexedStylesheet) (elem: Element) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) (viewportWidth: float) (viewportHeight: float) (containers: ContainerInfo list) : MatchedDecl list =
    let itemOrderStride = 100000
    let ruleOrderStride = 1000
    let uaCount = indexed.UaRuleCount
    let userCount = indexed.UserRuleCount
    let elemAttrs =
        match elem with
        | Dom.Element (_, _, attrs, _) -> attrs
        | _ -> []
    let elemId = htmlAttr "id" elem
    let elemClassStr = htmlAttr "class" elem
    let elemClasses =
        match trace, elemClassStr with
        | Some _, Some cls -> classTokens cls |> Array.toList
        | _ -> []
    let elemTag = (Dom.Node.tagName elem).ToLowerInvariant()
    let isRoot =
        match matchCtx with
        | Some mc -> mc.IsRoot
        | None -> elemTag = "html"
    let ancBloom =
        match matchCtx with
        | Some mc -> mc.AncestorBloom
        | None -> ValueNone
    let predicate = matches elem interactiveState siblingCtx matchCtx
    let out = ResizeArray<MatchedDecl>()
    let inline appendDecl origin orderBase layerOrder spec rule =
        let baseDecls = indexed.PreparedDeclarations.[box rule]
        for d in baseDecls do
            out.Add { d with Order = orderBase + d.Order; Origin = origin; Specificity = spec; LayerOrder = layerOrder }
    let evalArms (source: string) (arms: IndexedArm[]) =
        for i = 0 to arms.Length - 1 do
            let arm = arms.[i]
            let bloomOk =
                if arm.AncestorBloomLo = 0L && arm.AncestorBloomHi = 0L then true
                else
                    match ancBloom with
                    | ValueSome (bLo, bHi) ->
                        (bLo &&& arm.AncestorBloomLo) = arm.AncestorBloomLo
                        && (bHi &&& arm.AncestorBloomHi) = arm.AncestorBloomHi
                    | ValueNone -> true
            if bloomOk then
                let ok = predicate arm.Selector
                match trace with
                | Some t -> traceArm t source arm elemId elemClasses elemTag ok
                | None -> ()
                if ok then
                    appendDecl arm.Origin arm.OrderBase arm.LayerOrder arm.Specificity arm.Rule

    // Flat top-level element arms
    match elemId with
    | Some id ->
        match indexed.ElemById.TryGetValue id with
        | true, arms -> evalArms "flat" arms
        | _ -> ()
    | None -> ()
    match elemClassStr with
    | Some cls when cls <> "" ->
        for c in classTokens cls do
            match indexed.ElemByClass.TryGetValue c with
            | true, arms -> evalArms "flat" arms
            | _ -> ()
    | _ -> ()
    match indexed.ElemByTag.TryGetValue elemTag with
    | true, arms -> evalArms "flat" arms
    | _ -> ()
    for attrName, _ in elemAttrs do
        match indexed.ElemByAttr.TryGetValue (attrName.ToLowerInvariant()) with
        | true, arms -> evalArms "flat" arms
        | _ -> ()
    if isRoot && indexed.ElemByRoot.Length > 0 then
        evalArms "flat" indexed.ElemByRoot
    if indexed.ElemUniversal.Length > 0 then
        evalArms "flat" indexed.ElemUniversal

    // Grouped & container helper (identical key-bucketed lookup)
    let evalGroupBuckets (source: string) (idx: GroupedRuleIndex) =
        if idx.Rules.Length > 0 then
            match elemId with
            | Some id ->
                match idx.ElemById.TryGetValue id with
                | true, arms -> evalArms source arms
                | _ -> ()
            | None -> ()
            match elemClassStr with
            | Some cls when cls <> "" ->
                for c in classTokens cls do
                    match idx.ElemByClass.TryGetValue c with
                    | true, arms -> evalArms source arms
                    | _ -> ()
            | _ -> ()
            match idx.ElemByTag.TryGetValue elemTag with
            | true, arms -> evalArms source arms
            | _ -> ()
            for attrName, _ in elemAttrs do
                match idx.ElemByAttr.TryGetValue (attrName.ToLowerInvariant()) with
                | true, arms -> evalArms source arms
                | _ -> ()
            if isRoot && idx.ElemByRoot.Length > 0 then
                evalArms source idx.ElemByRoot
            if idx.ElemUniversal.Length > 0 then
                evalArms source idx.ElemUniversal

    // Grouped rules (@media / @supports / @layer)
    let grouped = groupedRuleIndexFor indexed viewportWidth viewportHeight itemOrderStride ruleOrderStride
    evalGroupBuckets "group" grouped

    // Container rules (cached & key-indexed per container stack)
    let containerIdx = containerRuleIndexFor indexed viewportWidth viewportHeight containers itemOrderStride ruleOrderStride
    evalGroupBuckets "container" containerIdx

    // ::-webkit-scrollbar rules (only when sheet has any)
    if indexed.ScrollbarRules.Count > 0 then
        for i = 0 to indexed.ElemScrollbarRules.Length - 1 do
            let ir = indexed.ElemScrollbarRules.[i]
            match indexed.ScrollbarRules.TryGetValue(box ir.Rule) with
            | true, scrollbar ->
                let origin = originForRuleIndex uaCount userCount ir.RuleIndex
                for d in scrollbarDeclarations origin (ir.OrderSlot * ruleOrderStride) -1 predicate scrollbar do
                    out.Add d
            | _ -> ()
        let addGroupedScrollbars (sbRules: GroupedRule[]) =
            for i = 0 to sbRules.Length - 1 do
                let g = sbRules.[i]
                match indexed.ScrollbarRules.TryGetValue(box g.Rule) with
                | true, scrollbar ->
                    let layerOrder = Option.defaultValue -1 g.LayerOrder
                    for d in scrollbarDeclarations g.Origin g.OrderBase layerOrder predicate scrollbar do
                        out.Add d
                | _ -> ()
        addGroupedScrollbars grouped.ElemScrollbarRules
        addGroupedScrollbars containerIdx.ElemScrollbarRules

    List.ofSeq out

let private matchRulesIndexedUsing trace declarations (universal: IndexedRule list) (indexed: IndexedStylesheet) (elem: Element) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) (viewportWidth: float) (viewportHeight: float) (containers: ContainerInfo list) : MatchedDecl list =
    let itemOrderStride = 100000
    let ruleOrderStride = 1000
    let uaCount = indexed.UaRuleCount
    let userCount = indexed.UserRuleCount

    // Get element's id, classes, tag, attrs, and root flag for lookup
    let elemAttrs =
        match elem with
        | Dom.Element (_, _, attrs, _) -> attrs
        | _ -> []
    let elemId = htmlAttr "id" elem
    let elemClasses =
        htmlAttr "class" elem
        |> Option.map (classTokens >> Array.toList)
        |> Option.defaultValue []
    let elemTag = (Dom.Node.tagName elem).ToLowerInvariant()
    let isRoot =
        match matchCtx with
        | Some mc -> mc.IsRoot
        | None -> elemTag = "html"
    let collectRuleDecls source origin orderBase layerOrder (rule: CssParser.Rule) =
        let predicate = matches elem interactiveState siblingCtx matchCtx
        let matched =
            match trace with
            | None -> rule.Selectors |> List.tryFind predicate
            | Some t -> traceCandidate t source orderBase rule elemId elemClasses elemTag predicate
        let ordinary =
            match matched with
            | Some selector -> declarations origin orderBase layerOrder (specificity selector) rule
            | None -> []
        if indexed.ScrollbarRules.Count = 0 then ordinary
        else
            match indexed.ScrollbarRules.TryGetValue(box rule) with
            | true, scrollbar -> ordinary @ scrollbarDeclarations origin orderBase layerOrder predicate scrollbar
            | _ -> ordinary

    // Collect candidate rules from relevant buckets (avoiding duplicates)
    let seen = System.Collections.Generic.HashSet<int>()
    let candidates = ResizeArray<IndexedRule>()

    // Add from ID bucket
    match elemId with
    | Some id ->
        match Map.tryFind id indexed.ById with
        | Some rules ->
            for r in rules do
                if seen.Add(r.RuleIndex) then candidates.Add(r)
        | None -> ()
    | None -> ()

    // Add from class buckets
    for cls in elemClasses do
        match Map.tryFind cls indexed.ByClass with
        | Some rules ->
            for r in rules do
                if seen.Add(r.RuleIndex) then candidates.Add(r)
        | None -> ()

    // Add from tag bucket
    match Map.tryFind elemTag indexed.ByTag with
    | Some rules ->
        for r in rules do
            if seen.Add(r.RuleIndex) then candidates.Add(r)
    | None -> ()

    // Add from attribute buckets
    for attrName, _ in elemAttrs do
        match Map.tryFind (attrName.ToLowerInvariant()) indexed.ByAttr with
        | Some rules ->
            for r in rules do
                if seen.Add(r.RuleIndex) then candidates.Add(r)
        | None -> ()

    // Add :root bucket
    if isRoot then
        for r in indexed.ByRoot do
            if seen.Add(r.RuleIndex) then candidates.Add(r)

    // Add universal rules
    for r in universal do
        if seen.Add(r.RuleIndex) then candidates.Add(r)

    // Media/supports/layer rules: walked once per media environment, in source order so nested
    // @layer context is preserved, and bucketed; each element tries only its candidates.
    let groupedDecls =
        collectGroupedDeclsIndexed
            (groupedRuleIndexFor indexed viewportWidth viewportHeight itemOrderStride ruleOrderStride)
            elemId elemClasses elemTag elemAttrs isRoot (collectRuleDecls "group")

    // Match candidate rules against element
    let normalDecls =
        candidates
        |> Seq.collect (fun ir ->
            collectRuleDecls "flat" (originForRuleIndex uaCount userCount ir.RuleIndex) (ir.OrderSlot * ruleOrderStride) -1 ir.Rule)
        |> Seq.toList

    // Process container rules (cached & key-indexed per container stack)
    let containerIdx = containerRuleIndexFor indexed viewportWidth viewportHeight containers itemOrderStride ruleOrderStride
    let containerDecls =
        if containerIdx.Rules.Length = 0 then []
        else
            collectGroupedDeclsIndexed containerIdx elemId elemClasses elemTag elemAttrs isRoot (collectRuleDecls "container")

    normalDecls @ groupedDecls @ containerDecls

/// Match original (unexpanded) declarations for callers inspecting stylesheet matches.
let matchRulesIndexed (indexed: IndexedStylesheet) elem interactiveState siblingCtx matchCtx viewportWidth viewportHeight containers =
    matchRulesIndexedUsing None rawRuleDeclarations indexed.Universal indexed elem interactiveState siblingCtx matchCtx viewportWidth viewportHeight containers

/// Expand CSS shorthand properties
let private retainUrlBase baseUrl value =
    match value with
    | Unresolved _ | PendingShorthand _ -> WithUrlBase (baseUrl, value)
    | _ -> value

let private atUrlBase baseUrl (decl: MatchedDecl) =
    let value = retainUrlBase baseUrl decl.Value
    if obj.ReferenceEquals(value, decl.Value) then decl else { decl with Value = value }

let rec expandShorthand (decl: MatchedDecl) : MatchedDecl list =
    match decl.Value with
    | WithUrlBase (baseUrl, value) ->
        expandShorthand { decl with Value = value } |> List.map (atUrlBase baseUrl)
    | _ ->
    // A CSS-wide keyword (inherit/initial/unset/revert) on a shorthand applies to every
    // one of its longhands (CSS Cascade §7.3). Expand it directly so computeStyle resolves
    // each longhand; non-shorthands keep the keyword and are resolved as-is.
    let isCssWide =
        match decl.Value with
        | Keyword ("inherit" | "initial" | "unset" | "revert" | "revert-layer") -> true
        | _ -> false
    let shorthandLonghands =
        match decl.Property with
        | "margin" -> Some ["margin-top"; "margin-right"; "margin-bottom"; "margin-left"]
        | "padding" -> Some ["padding-top"; "padding-right"; "padding-bottom"; "padding-left"]
        | "margin-inline" | "margin-block" | "padding-inline" | "padding-block" | "inset-inline" | "inset-block" ->
            Some [decl.Property + "-start"; decl.Property + "-end"]
        | "inset" -> Some ["top"; "right"; "bottom"; "left"]
        | "grid-column" | "grid-row" -> Some [decl.Property + "-start"; decl.Property + "-end"]
        | "grid-area" -> Some ["grid-row-start"; "grid-column-start"; "grid-row-end"; "grid-column-end"; "grid-area"]
        | "grid-template" -> Some ["grid-template-rows"; "grid-template-columns"; "grid-template-areas"]
        | "border-radius" ->
            Some ["border-top-left-radius"; "border-top-right-radius"; "border-bottom-right-radius"; "border-bottom-left-radius"
                  "border-top-left-radius-y"; "border-top-right-radius-y"; "border-bottom-right-radius-y"; "border-bottom-left-radius-y"]
        | "border-top-left-radius" | "border-top-right-radius" | "border-bottom-left-radius" | "border-bottom-right-radius"
        | "border-start-start-radius" | "border-start-end-radius" | "border-end-start-radius" | "border-end-end-radius" ->
            Some [decl.Property; decl.Property + "-y"]
        | "border-width" -> Some ["border-top-width"; "border-right-width"; "border-bottom-width"; "border-left-width"]
        | "border-style" -> Some ["border-top-style"; "border-right-style"; "border-bottom-style"; "border-left-style"]
        | "border-color" -> Some ["border-top-color"; "border-right-color"; "border-bottom-color"; "border-left-color"]
        | "border" -> Some ["border-top-width"; "border-top-style"; "border-top-color";
                            "border-right-width"; "border-right-style"; "border-right-color";
                            "border-bottom-width"; "border-bottom-style"; "border-bottom-color";
                            "border-left-width"; "border-left-style"; "border-left-color"]
        | "border-top" -> Some ["border-top-width"; "border-top-style"; "border-top-color"]
        | "border-right" -> Some ["border-right-width"; "border-right-style"; "border-right-color"]
        | "border-bottom" -> Some ["border-bottom-width"; "border-bottom-style"; "border-bottom-color"]
        | "border-left" -> Some ["border-left-width"; "border-left-style"; "border-left-color"]
        | "border-block-start" | "border-block-end" | "border-inline-start" | "border-inline-end" ->
            Some [decl.Property + "-width"; decl.Property + "-style"; decl.Property + "-color"]
        | "border-inline" | "border-block" ->
            Some [decl.Property + "-start-width"; decl.Property + "-start-style"; decl.Property + "-start-color"
                  decl.Property + "-end-width"; decl.Property + "-end-style"; decl.Property + "-end-color"]
        | "border-inline-width" | "border-block-width" ->
            let p = decl.Property.Replace("-width", "")
            Some [p + "-start-width"; p + "-end-width"]
        | "border-inline-style" | "border-block-style" ->
            let p = decl.Property.Replace("-style", "")
            Some [p + "-start-style"; p + "-end-style"]
        | "border-inline-color" | "border-block-color" ->
            let p = decl.Property.Replace("-color", "")
            Some [p + "-start-color"; p + "-end-color"]
        | "font" -> Some ["font-style"; "font-variant"; "font-weight"; "font-size"; "line-height"; "font-family"]
        | "background" -> Some ["background-color"; "background-image"; "background-position"; "background-size";
                               "background-repeat"; "background-origin"; "background-clip"; "background-attachment"]
        | "flex" -> Some ["flex-grow"; "flex-shrink"; "flex-basis"]
        | "flex-flow" -> Some ["flex-direction"; "flex-wrap"]
        | "list-style" -> Some ["list-style-type"; "list-style-position"; "list-style-image"]
        | "overflow" -> Some ["overflow-x"; "overflow-y"]
        | "gap" -> Some ["row-gap"; "column-gap"]
        | "place-items" -> Some ["align-items"; "justify-items"]
        | "place-content" -> Some ["align-content"; "justify-content"]
        | "outline" -> Some ["outline-width"; "outline-style"; "outline-color"]
        | "text-decoration" -> Some ["text-decoration-line"; "text-decoration-style"; "text-decoration-color"]
        | "animation" -> Some ["animation-name"; "animation-duration"; "animation-timing-function"; "animation-delay";
                                "animation-iteration-count"; "animation-direction"; "animation-fill-mode";
                                "animation-play-state"; "animation-timeline"; "animation-range"]
        | "all" -> Some allShorthandLonghands
        | _ -> None
    if isCssWide then
        match shorthandLonghands with
        | Some longhands -> longhands |> List.map (fun p -> { decl with Property = p })
        | None -> [decl]
    else
    match decl.Property with
    | "overflow" ->
        match decl.Value with
        | Keyword raw ->
            let parts = raw.Trim().Split([| ' '; '\t'; '\r'; '\n' |], System.StringSplitOptions.RemoveEmptyEntries)
            let isOverflowKw (s: string) =
                match s.ToLowerInvariant() with
                | "visible" | "hidden" | "scroll" | "auto" | "clip" -> true
                | _ -> false
            if parts.Length = 1 && isOverflowKw parts.[0] then
                let v = Keyword (parts.[0].ToLowerInvariant())
                [ { decl with Property = "overflow-x"; Value = v }
                  { decl with Property = "overflow-y"; Value = v } ]
            elif parts.Length = 2 && isOverflowKw parts.[0] && isOverflowKw parts.[1] then
                [ { decl with Property = "overflow-x"; Value = Keyword (parts.[0].ToLowerInvariant()) }
                  { decl with Property = "overflow-y"; Value = Keyword (parts.[1].ToLowerInvariant()) } ]
            else [decl]
        | _ -> [decl]
    | "border-image" ->
        // Expand into source/slice/repeat longhands so the rest of the pipeline (and the
        // style cache) sees the same longhands as the explicit longhand form. Slice numbers
        // (+ optional `fill`) precede any `/`; the url is the source; one of
        // stretch/repeat/round/space is the repeat.
        match decl.Value with
        | Keyword s ->
            let urlArgument = CssScan.firstUrlArgument s
            let gradientFunction =
                let text = s.Trim()
                let lower = text.ToLowerInvariant()
                let prefixes =
                    [ "repeating-linear-gradient("
                      "linear-gradient("
                      "repeating-radial-gradient("
                      "radial-gradient("
                      "repeating-conic-gradient("
                      "conic-gradient(" ]
                let starts =
                    prefixes
                    |> List.choose (fun prefix ->
                        let i = lower.IndexOf(prefix, System.StringComparison.Ordinal)
                        if i >= 0 then Some i else None)
                match starts with
                | [] -> None
                | _ ->
                    let start = starts |> List.min
                    let mutable depth = 0
                    let mutable closeIdx = -1
                    let mutable i = start
                    while i < text.Length && closeIdx < 0 do
                        if text.[i] = '(' then depth <- depth + 1
                        elif text.[i] = ')' then
                            depth <- depth - 1
                            if depth = 0 then closeIdx <- i
                        i <- i + 1
                    if closeIdx >= start then Some (start, closeIdx, text.Substring(start, closeIdx - start + 1)) else None
            let withoutGradient =
                match gradientFunction with
                | Some (start, closeIdx, _) ->
                    let text = s.Trim()
                    text.Remove(start, closeIdx - start + 1).Insert(start, " ")
                | None -> s
            let noSource = CssScan.stripUrlFunctions withoutGradient
            let slashParts = noSource.Split([| '/' |], System.StringSplitOptions.None)
            let cleaned = if slashParts.Length > 0 then slashParts.[0] else noSource
            let stripRepeatModes (part: string) =
                let modes = set ["stretch"; "repeat"; "round"; "space"]
                part.Split([| ' '; '\t'; '\r'; '\n' |], System.StringSplitOptions.RemoveEmptyEntries)
                |> Array.filter (fun t -> not (Set.contains t modes))
                |> String.concat " "
            let nums =
                CssScan.numberTokens cleaned
            let sliceStr = String.concat " " (nums @ (if cleaned.Contains("fill") then ["fill"] else []))
            let widthStr =
                if slashParts.Length > 1 then
                    let text = stripRepeatModes slashParts.[1]
                    if text = "" then None else Some text
                else None
            let outsetStr =
                if slashParts.Length > 2 then
                    let text = stripRepeatModes slashParts.[2]
                    if text = "" then None else Some text
                else None
            let repeatStr =
                let modes =
                    noSource.Split([| ' '; '/'; ',' |], System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.filter (fun t -> t = "stretch" || t = "repeat" || t = "round" || t = "space")
                    |> Array.truncate 2
                if modes.Length = 0 then None else Some (String.concat " " modes)
            [ if urlArgument.IsSome then
                  yield { decl with Property = "border-image-source"; Value = Keyword (sprintf "url(\"%s\")" urlArgument.Value) }
              else
                  match gradientFunction with
                  | Some (_, _, gradient) -> yield { decl with Property = "border-image-source"; Value = Keyword gradient }
                  | None -> ()
              if sliceStr <> "" then yield { decl with Property = "border-image-slice"; Value = Keyword sliceStr }
              match widthStr with Some w -> yield { decl with Property = "border-image-width"; Value = Keyword w } | None -> ()
              match outsetStr with Some o -> yield { decl with Property = "border-image-outset"; Value = Keyword o } | None -> ()
              match repeatStr with Some r -> yield { decl with Property = "border-image-repeat"; Value = Keyword r } | None -> () ]
        | _ -> [decl]
    | "background" ->
        // The background shorthand RESETS all of its longhands: the component the value
        // names is set, and every omitted longhand reverts to its initial value
        // (CSS Backgrounds §3.10) — so e.g. `background: red` clears a prior
        // background-image. This is still a single-layer shorthand parser, but it
        // preserves the box keywords that drive background-origin/background-clip.
        let backgroundInitials =
            [ "background-color", Keyword "transparent"
              "background-image", Keyword "none"
              "background-position", Keyword "0% 0%"
              "background-size", Keyword "auto"
              "background-repeat", Keyword "repeat"
              "background-origin", Keyword "padding-box"
              "background-clip", Keyword "border-box"
              "background-attachment", Keyword "scroll" ]
        let withReset (specifiedDecls: MatchedDecl list) =
            let specified =
                specifiedDecls
                |> List.map (fun d -> d.Property)
                |> Set.ofList
            specifiedDecls @
            (backgroundInitials
             |> List.filter (fun (p, _) -> not (Set.contains p specified))
             |> List.map (fun (p, v) -> { decl with Property = p; Value = v }))
        let backgroundBoxKeywords = set ["border-box"; "padding-box"; "content-box"]
        let topLevelWords (s: string) =
            let words = ResizeArray<string>()
            let sb = System.Text.StringBuilder()
            let mutable depth = 0
            let flush () =
                if sb.Length > 0 then
                    words.Add(sb.ToString())
                    sb.Clear() |> ignore
            for ch in s do
                match ch with
                | '(' -> depth <- depth + 1; sb.Append(ch) |> ignore
                | ')' -> depth <- max 0 (depth - 1); sb.Append(ch) |> ignore
                | ' ' | '\t' | '\n' | '\r' when depth = 0 -> flush()
                | _ -> sb.Append(ch) |> ignore
            flush()
            words |> Seq.toList
        let boxDeclsFromKeyword (s: string) =
            let boxes =
                topLevelWords s
                |> List.choose (fun w ->
                    let lw = w.Trim().ToLowerInvariant()
                    if Set.contains lw backgroundBoxKeywords then Some lw else None)
            match boxes with
            | first :: second :: _ ->
                [ { decl with Property = "background-origin"; Value = Keyword first }
                  { decl with Property = "background-clip"; Value = Keyword second } ]
            | [single] ->
                [ { decl with Property = "background-origin"; Value = Keyword single }
                  { decl with Property = "background-clip"; Value = Keyword single } ]
            | [] -> []
        let stripBoxKeywords (s: string) =
            let parts =
                topLevelWords s
                |> List.filter (fun w -> not (Set.contains (w.Trim().ToLowerInvariant()) backgroundBoxKeywords))
            String.concat " " parts
        let splitTopLevelCommas (s: string) =
            let layers = ResizeArray<string>()
            let sb = System.Text.StringBuilder()
            let mutable depth = 0
            let flush () =
                let text = sb.ToString().Trim()
                if text <> "" then layers.Add text
                sb.Clear() |> ignore
            for ch in s do
                match ch with
                | '(' -> depth <- depth + 1; sb.Append(ch) |> ignore
                | ')' -> depth <- max 0 (depth - 1); sb.Append(ch) |> ignore
                | ',' when depth = 0 -> flush()
                | _ -> sb.Append(ch) |> ignore
            flush()
            layers |> Seq.toList
        let isColorToken (w: string) =
            match CssParser.parseValue w with
            | Color _ | CurrentColor -> true
            | Keyword kw when kw = "transparent" -> true
            | _ -> false
        let keywordDecls (s: string) =
            let layers = splitTopLevelCommas s
            // One word is a color (or a keyword such as none); several words go through the
            // per-layer parser below, which tells colors from positions, sizes and repeats
            // (`background: 0 0` is a position, and leaves the color transparent).
            let severalWords = (topLevelWords (stripBoxKeywords s)).Length > 1
            if layers.Length <= 1 && not severalWords then
                let boxes = boxDeclsFromKeyword s
                let core = stripBoxKeywords s
                let coreValue = CssParser.parseValue core
                let hasCore = core.Trim() <> ""
                let hasGradient = core.Contains("gradient(")
                let hasUrl = core.Contains("url(")
                let main =
                    if not hasCore then []
                    elif hasGradient || hasUrl then
                        [ { decl with Property = "background-image"; Value = coreValue } ]
                    else
                        [ { decl with Property = "background-color"; Value = coreValue } ]
                withReset (main @ boxes)
            else
                let repeatKeywords = set ["repeat"; "repeat-x"; "repeat-y"; "no-repeat"; "space"; "round"]
                let attachmentKeywords = set ["scroll"; "fixed"; "local"]
                let parseLayer (layer: string) =
                    let mutable image = None
                    let mutable repeat = None
                    let mutable attachment = None
                    let mutable color = None
                    let boxes = ResizeArray<string>()
                    let position = ResizeArray<string>()
                    let size = ResizeArray<string>()
                    let mutable afterSlash = false
                    let addPositionPart (part: string) =
                        let text = part.Trim()
                        if text <> "" then
                            if afterSlash then size.Add text else position.Add text
                    for word in topLevelWords layer do
                        let lw = word.Trim().ToLowerInvariant()
                        if lw.Contains("url(") || lw.Contains("gradient(") then
                            image <- Some word
                        elif Set.contains lw repeatKeywords then
                            repeat <- Some lw
                        elif Set.contains lw attachmentKeywords then
                            attachment <- Some lw
                        elif Set.contains lw backgroundBoxKeywords then
                            boxes.Add lw
                        elif word = "/" then
                            afterSlash <- true
                        elif word.Contains("/") then
                            let slash = word.IndexOf('/')
                            addPositionPart (word.Substring(0, slash))
                            afterSlash <- true
                            addPositionPart (word.Substring(slash + 1))
                        elif color.IsNone && isColorToken word then
                            color <- Some word
                        else
                            addPositionPart word
                    let positionText =
                        if position.Count = 0 then "0% 0%" else String.concat " " (Seq.toList position)
                    let sizeText =
                        if size.Count = 0 then "auto" else String.concat " " (Seq.toList size)
                    let originText, clipText =
                        match Seq.toList boxes with
                        | first :: second :: _ -> first, second
                        | [single] -> single, single
                        | [] -> "padding-box", "border-box"
                    (Option.defaultValue "none" image,
                     positionText,
                     sizeText,
                     Option.defaultValue "repeat" repeat,
                     Option.defaultValue "scroll" attachment,
                     originText,
                     clipText,
                     color)
                let parsed = layers |> List.map parseLayer
                let images = parsed |> List.map (fun (image, _, _, _, _, _, _, _) -> image)
                let imageText = String.concat ", " images
                let imageValue =
                    if images |> List.exists (fun image -> image.Contains("url(")) then Keyword imageText
                    else CssParser.parseValue imageText
                let positions = parsed |> List.map (fun (_, position, _, _, _, _, _, _) -> position) |> String.concat ", "
                let sizes = parsed |> List.map (fun (_, _, size, _, _, _, _, _) -> size) |> String.concat ", "
                let repeats = parsed |> List.map (fun (_, _, _, repeat, _, _, _, _) -> repeat) |> String.concat ", "
                let attachments = parsed |> List.map (fun (_, _, _, _, attachment, _, _, _) -> attachment) |> String.concat ", "
                let origins = parsed |> List.map (fun (_, _, _, _, _, origin, _, _) -> origin) |> String.concat ", "
                let clips = parsed |> List.map (fun (_, _, _, _, _, _, clip, _) -> clip) |> String.concat ", "
                let colorDecl =
                    parsed
                    |> List.rev
                    |> List.tryPick (fun (_, _, _, _, _, _, _, color) -> color)
                    |> Option.map (fun color -> { decl with Property = "background-color"; Value = CssParser.parseValue color })
                    |> Option.defaultValue { decl with Property = "background-color"; Value = Keyword "transparent" }
                let main =
                    [ { decl with Property = "background-image"; Value = imageValue }
                      { decl with Property = "background-position"; Value = Keyword positions }
                      { decl with Property = "background-size"; Value = Keyword sizes }
                      { decl with Property = "background-repeat"; Value = Keyword repeats }
                      { decl with Property = "background-attachment"; Value = Keyword attachments }
                      { decl with Property = "background-origin"; Value = Keyword origins }
                      { decl with Property = "background-clip"; Value = Keyword clips }
                      colorDecl ]
                withReset main
        match decl.Value with
        | Gradient _ | Gradients _ -> withReset [{ decl with Property = "background-image" }]
        | Keyword s when s.Contains("gradient(") ->
            keywordDecls s
        | Keyword s when s.Contains("url(") ->
            keywordDecls s
        | Unresolved _ ->
            // A var() background can resolve to a color OR an image; we can't tell until
            // substitution. Apply it to both longhands and reset the rest — each consumer
            // ignores an incompatible resolved value (a gradient is not a valid color, etc.).
            withReset [{ decl with Property = "background-image" }; { decl with Property = "background-color" }]
        | Keyword s -> keywordDecls s
        | _ -> withReset [{ decl with Property = "background-color" }]
    | "border-top-left-radius" | "border-top-right-radius" | "border-bottom-left-radius" | "border-bottom-right-radius"
    | "border-start-start-radius" | "border-start-end-radius" | "border-end-start-radius" | "border-end-end-radius" ->
        let values =
            match decl.Value with
            | Keyword s -> splitTopLevelWhitespace s |> List.map CssParser.parseValue
            | value -> [value]
        match values with
        | [a] -> [{ decl with Value = a }; { decl with Property = decl.Property + "-y"; Value = a }]
        | [a; b] -> [{ decl with Value = a }; { decl with Property = decl.Property + "-y"; Value = b }]
        | _ -> []
    | "margin-inline" | "margin-block" | "padding-inline" | "padding-block" | "inset-inline" | "inset-block" ->
        let values =
            match decl.Value with
            | Keyword s -> splitTopLevelWhitespace s |> List.map CssParser.parseValue
            | value -> [value]
        match values with
        | [a] -> [{ decl with Property = decl.Property + "-start"; Value = a }; { decl with Property = decl.Property + "-end"; Value = a }]
        | [a; b] -> [{ decl with Property = decl.Property + "-start"; Value = a }; { decl with Property = decl.Property + "-end"; Value = b }]
        | _ -> []
    | "padding" | "margin" ->
        // padding/margin: 20px / 10px 20px / 10px 20px 30px / 10px 20px 30px 40px
        let prefix = decl.Property
        let expandBoxShorthand (value: CssParser.Value) =
            match value with
            | CssParser.Keyword s ->
                // Split at top-level whitespace: "0 calc(0.75rem - 0.0625rem)" is two values.
                let parts = splitTopLevelWhitespace s |> List.toArray
                let parseLenOrKeyword (p: string) : CssParser.Value =
                    let p = p.Trim()
                    // Handle "auto" keyword
                    if p = "auto" then CssParser.Keyword "auto"
                    elif p.Contains "(" then CssParser.parseValue p
                    else
                        let mutable i = 0
                        while i < p.Length && (System.Char.IsDigit(p.[i]) || p.[i] = '.' || p.[i] = '-') do
                            i <- i + 1
                        let numStr = if i > 0 then p.Substring(0, i) else "0"
                        let unit = if i < p.Length then p.Substring(i) else "px"
                        match System.Double.TryParse(numStr) with
                        | true, n -> CssParser.Length (n, unit)
                        | _ -> CssParser.Length (0.0, "px")
                if parts.Length = 1 then
                    let v = parseLenOrKeyword parts.[0]
                    (v, v, v, v)
                elif parts.Length = 2 then
                    let v = parseLenOrKeyword parts.[0]
                    let h = parseLenOrKeyword parts.[1]
                    (v, h, v, h)
                elif parts.Length = 3 then
                    let t = parseLenOrKeyword parts.[0]
                    let h = parseLenOrKeyword parts.[1]
                    let b = parseLenOrKeyword parts.[2]
                    (t, h, b, h)
                elif parts.Length = 4 then
                    (parseLenOrKeyword parts.[0], parseLenOrKeyword parts.[1], parseLenOrKeyword parts.[2], parseLenOrKeyword parts.[3])
                else
                    (value, value, value, value)
            | _ -> (value, value, value, value)
        let (top, right, bottom, left) = expandBoxShorthand decl.Value
        [
            { decl with Property = prefix + "-top"; Value = top }
            { decl with Property = prefix + "-right"; Value = right }
            { decl with Property = prefix + "-bottom"; Value = bottom }
            { decl with Property = prefix + "-left"; Value = left }
        ]
    | "grid-column" | "grid-row" ->
        // <line> [ / <line> ]: the start and end longhands (CSS Grid §8.4). A lone custom ident
        // is also the end; anything else leaves the end auto. Kept as text: the computed style
        // joins the two again (gridPlacementOf).
        let text =
            match decl.Value with
            | Keyword v -> Some v
            | Length (n, "") when floor n = n -> Some (string (int64 n))
            | _ -> None
        match text with
        | Some t ->
            match t.Split('/') |> Array.map (fun part -> part.Trim()) with
            | [| a |] ->
                let isIdent = a <> "auto" && a.Length > 0 && not (System.Char.IsDigit a.[0]) && a.[0] <> '-' && a.[0] <> '+' && not (a.StartsWith "span")
                [ { decl with Property = decl.Property + "-start"; Value = Keyword a }
                  { decl with Property = decl.Property + "-end"; Value = Keyword (if isIdent then a else "auto") } ]
            | [| a; b |] ->
                [ { decl with Property = decl.Property + "-start"; Value = Keyword a }
                  { decl with Property = decl.Property + "-end"; Value = Keyword b } ]
            | _ -> []
        | None -> []
    | "grid-area" ->
        // <grid-line> [ / <grid-line> ]{0,3} per CSS Grid §8.4.
        let text =
            match decl.Value with
            | Keyword v -> Some v
            | Length (n, "") when floor n = n -> Some (string (int64 n))
            | _ -> None
        let isCustomIdent (a: string) =
            a <> "auto" && a.Length > 0 && not (System.Char.IsDigit a.[0]) && a.[0] <> '-' && a.[0] <> '+' && not (a.StartsWith "span")
        match text with
        | Some "none" -> [decl]
        | Some t ->
            let parts = t.Split('/') |> Array.map (fun part -> part.Trim())
            if parts.Length = 1 && isCustomIdent parts.[0] then
                [ { decl with Property = "grid-area"; Value = Keyword parts.[0] } ]
            else
                let emit4 rs cs re ce =
                    [ { decl with Property = "grid-row-start"; Value = Keyword rs }
                      { decl with Property = "grid-column-start"; Value = Keyword cs }
                      { decl with Property = "grid-row-end"; Value = Keyword re }
                      { decl with Property = "grid-column-end"; Value = Keyword ce }
                      { decl with Property = "grid-area"; Value = Keyword "none" } ]
                match parts with
                | [| a |] -> emit4 a "auto" "auto" "auto"
                | [| a; b |] ->
                    emit4 a b (if isCustomIdent a then a else "auto") (if isCustomIdent b then b else "auto")
                | [| a; b; c |] ->
                    emit4 a b c (if isCustomIdent b then b else "auto")
                | [| a; b; c; d |] -> emit4 a b c d
                | _ -> []
        | None -> []
    | "inset" ->
        // inset: 1 to 4 values for top, right, bottom, left (as margin).
        let values =
            match decl.Value with
            | Keyword v -> splitTopLevelWhitespace v |> List.map CssParser.parseValue
            | value -> [value]
        let top, right, bottom, left =
            match values with
            | [a] -> a, a, a, a
            | [a; b] -> a, b, a, b
            | [a; b; c] -> a, b, c, b
            | [a; b; c; d] -> a, b, c, d
            | _ -> decl.Value, decl.Value, decl.Value, decl.Value
        [
            { decl with Property = "top"; Value = top }
            { decl with Property = "right"; Value = right }
            { decl with Property = "bottom"; Value = bottom }
            { decl with Property = "left"; Value = left }
        ]
    | "gap" ->
        // gap: <row-gap> [<column-gap>]. Two values map row then column; one
        // value applies to both. Two lengths parse to Keyword "a b" (no single
        // Value holds both), so split it here.
        match decl.Value with
        | Keyword s when s.Trim().Contains(" ") ->
            let parts = s.Trim().Split([| ' '; '\t' |], System.StringSplitOptions.RemoveEmptyEntries)
            if parts.Length >= 2 then
                [ { decl with Property = "row-gap"; Value = parseValue parts.[0] }
                  { decl with Property = "column-gap"; Value = parseValue parts.[1] } ]
            else
                [ { decl with Property = "row-gap" }; { decl with Property = "column-gap" } ]
        | _ ->
            [ { decl with Property = "row-gap" }
              { decl with Property = "column-gap" } ]
    | "columns" ->
        // columns shorthand: columns: <width> <count> or <count> <width>
        match decl.Value with
        | Keyword s ->
            let parts = s.Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries)
            let mutable countDecl = None
            let mutable widthDecl = None
            for part in parts do
                if part = "auto" then ()
                else
                    match System.Int32.TryParse(part) with
                    | true, _ -> countDecl <- Some { decl with Property = "column-count"; Value = Keyword part }
                    | _ -> widthDecl <- Some { decl with Property = "column-width"; Value = CssParser.parseValue part }
            List.append (countDecl |> Option.toList) (widthDecl |> Option.toList)
        | _ -> [decl]
    | "column-rule" ->
        // column-rule: <width> <style> <color>
        match decl.Value with
        | Keyword s ->
            let parts = s.Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries)
            let results = ResizeArray<MatchedDecl>()
            for part in parts do
                let partLower = part.ToLower()
                if List.contains partLower ["none"; "solid"; "dashed"; "dotted"; "double"] then
                    results.Add({ decl with Property = "column-rule-style"; Value = Keyword partLower })
                elif System.Char.IsDigit(partLower.[0]) || partLower.[0] = '.' then
                    results.Add({ decl with Property = "column-rule-width"; Value = CssParser.parseValue part })
                else
                    results.Add({ decl with Property = "column-rule-color"; Value = CssParser.parseValue part })
            results |> List.ofSeq
        | _ -> [decl]
    | "container" ->
        // container shorthand: container: <name> / <type>
        match decl.Value with
        | Keyword s when s.Contains("/") ->
            let parts = s.Split('/')
            let name = parts.[0].Trim()
            let ctype = parts.[1].Trim()
            [
                { decl with Property = "container-name"; Value = Keyword name }
                { decl with Property = "container-type"; Value = Keyword ctype }
            ]
        | Keyword s ->
            // Just a type (no name)
            [{ decl with Property = "container-type"; Value = Keyword (s.Trim()) }]
        | _ -> [decl]
    | "flex" ->
        // The basis can be a math function containing whitespace or can appear
        // before the factors. A bare zero is a basis only after both factors.
        let zero = Length (0.0, "")
        let one = Length (1.0, "")
        let zeroPercent = Length (0.0, "%")
        let auto = Keyword "auto"
        let isFactor = function Length (n, "") -> n >= 0.0 | _ -> false
        let isBasis = function
            | Length (n, unit) -> n >= 0.0 && (unit <> "" || n = 0.0)
            | Calc _ | Keyword ("auto" | "content" | "min-content" | "max-content" | "fit-content") -> true
            | _ -> false
        let values =
            match decl.Value with
            | Keyword s -> splitTopLevelWhitespace s |> List.map CssParser.parseValue
            | v -> [v]
        let parts =
            match values with
            | [Keyword "none"] -> Some (zero, zero, auto)
            | [Keyword "auto"] -> Some (one, one, auto)
            | [g] when isFactor g -> Some (g, one, zeroPercent)
            | [b] when isBasis b -> Some (one, one, b)
            | [g; s] when isFactor g && isFactor s -> Some (g, s, zeroPercent)
            | [g; b] when isFactor g && isBasis b -> Some (g, one, b)
            | [b; g] when isBasis b && isFactor g -> Some (g, one, b)
            | [g; s; b] when isFactor g && isFactor s && isBasis b -> Some (g, s, b)
            | [b; g; s] when isBasis b && isFactor g && isFactor s -> Some (g, s, b)
            | _ -> None
        match parts with
        | Some (grow, shrink, basis) ->
            [ { decl with Property = "flex-grow"; Value = grow }
              { decl with Property = "flex-shrink"; Value = shrink }
              { decl with Property = "flex-basis"; Value = basis } ]
        | None -> [decl]
    | "flex-flow" ->
        // flex-flow: <flex-direction> || <flex-wrap>, in any order.
        match decl.Value with
        | Keyword s ->
            let parts = s.Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries)
            [ for p in parts do
                match p with
                | "row" | "row-reverse" | "column" | "column-reverse" ->
                    yield { decl with Property = "flex-direction"; Value = Keyword p }
                | "nowrap" | "wrap" | "wrap-reverse" ->
                    yield { decl with Property = "flex-wrap"; Value = Keyword p }
                | _ -> () ]
        | _ -> [decl]
    | "place-items" ->
        // place-items: center expands to align-items and justify-items
        [
            { decl with Property = "align-items" }
            { decl with Property = "justify-items" }
        ]
    | "place-content" ->
        // place-content: center expands to align-content and justify-content
        [
            { decl with Property = "align-content" }
            { decl with Property = "justify-content" }
        ]
    | "border-inline" | "border-block" ->
        (expandShorthand { decl with Property = decl.Property + "-start" })
        @ (expandShorthand { decl with Property = decl.Property + "-end" })
    | "border-inline-width" | "border-inline-style" | "border-inline-color"
    | "border-block-width" | "border-block-style" | "border-block-color" ->
        let suffix =
            if decl.Property.EndsWith("-width") then "width"
            elif decl.Property.EndsWith("-style") then "style"
            else "color"
        let axisPrefix = decl.Property.Substring(0, decl.Property.Length - suffix.Length - 1)
        let firstVal, secondVal =
            match decl.Value with
            | Keyword s ->
                let parts = s.Split([|' '; '\t'|], System.StringSplitOptions.RemoveEmptyEntries)
                if parts.Length >= 2 then (CssParser.parseValue parts.[0], CssParser.parseValue parts.[1])
                else (decl.Value, decl.Value)
            | _ -> (decl.Value, decl.Value)
        [
            { decl with Property = axisPrefix + "-start-" + suffix; Value = firstVal }
            { decl with Property = axisPrefix + "-end-" + suffix; Value = secondVal }
        ]
    | "border" | "border-top" | "border-bottom" | "border-left" | "border-right"
    | "border-block-start" | "border-block-end" | "border-inline-start" | "border-inline-end" ->
        // border: 2px solid red expands to border-width, border-style, border-color
        // border-top: 5px solid #333 expands to border-top-width, border-top-style, border-top-color
        let parseLengthFromString (s: string) : Value option =
            let s = s.Trim()
            if s = "0" then Some (Length (0.0, "px"))
            else
                let mutable i = 0
                while i < s.Length && (System.Char.IsDigit(s.[i]) || s.[i] = '.' || s.[i] = '-') do
                    i <- i + 1
                if i > 0 && i < s.Length then
                    match System.Double.TryParse(s.Substring(0, i)) with
                    | (true, v) -> Some (Length (v, s.Substring(i)))
                    | _ -> None
                elif i > 0 && i = s.Length then
                    match System.Double.TryParse(s) with
                    | (true, v) -> Some (Length (v, "px"))
                    | _ -> None
                else None

        let parseColorFromString (s: string) : Value option =
            match CssParser.parseColorValue (s.ToLower()) with
            | Some (r, g, b, a) -> Some (Color (r, g, b, a))
            | None -> None

        let parseComponents (s: string) =
            // Split at spaces outside parentheses: a colour from a custom property keeps its
            // author's spacing (rgb(0, 200, 0)) and must stay one component.
            let parts =
                let result = ResizeArray<string>()
                let sb = System.Text.StringBuilder()
                let mutable depth = 0
                for ch in s do
                    if ch = '(' then depth <- depth + 1
                    elif ch = ')' then depth <- depth - 1
                    if (ch = ' ' || ch = '\t' || ch = '\n') && depth = 0 then
                        if sb.Length > 0 then result.Add(sb.ToString()); sb.Clear() |> ignore
                    else sb.Append(ch) |> ignore
                if sb.Length > 0 then result.Add(sb.ToString())
                result.ToArray()
            let mutable width = None
            let mutable style = None
            let mutable color = None
            for part in parts do
                let p = part.ToLowerInvariant()
                if p.StartsWith("calc(") || p.StartsWith("min(") || p.StartsWith("max(") || p.StartsWith("clamp(") then
                    // A math function is a length: GitHub's frame border is max(1px, .0625rem) solid ...
                    width <- Some (CssParser.parseValue part)
                else
                    match parseLengthFromString part with
                    | Some len -> width <- Some len
                    | None ->
                        match part with
                        | "thin" | "medium" | "thick" -> width <- Some (Keyword part)
                        | _ ->
                            match parseColorFromString part with
                            | Some col -> color <- Some col
                            | None ->
                                match part with
                                | "solid" | "dashed" | "dotted" | "double" | "none" | "hidden" | "groove" | "ridge" | "inset" | "outset" -> style <- Some (Keyword part)
                                | _ -> ()
            (width, style, color)

        let (width, style, color) =
            match decl.Value with
            | Keyword s -> parseComponents s
            | Length _ -> (Some decl.Value, None, None)
            | Color _ -> (None, None, Some decl.Value)
            | _ -> (None, None, None)

        // For "border" expand to border-width/style/color (which further expand to per-side)
        // For "border-top" etc expand directly to border-top-width/style/color
        let (widthProp, styleProp, colorProp) =
            if decl.Property = "border" then
                ("border-width", "border-style", "border-color")
            else
                let side = decl.Property.Substring(7) // "top", "bottom", "left", "right"
                (sprintf "border-%s-width" side, sprintf "border-%s-style" side, sprintf "border-%s-color" side)

        // The border[-side] shorthand sets all of width/style/color; an omitted
        // component reverts to its initial value (medium / none / currentcolor) so
        // e.g. `border: 1px solid` clears a previously-set border-color. The
        // `initial` reset propagates per-side on the second expand pass.
        let results = ResizeArray<MatchedDecl>()
        match width with
        | Some w -> results.Add({ decl with Property = widthProp; Value = w })
        | None -> results.Add({ decl with Property = widthProp; Value = Keyword "initial" })
        match style with
        | Some s -> results.Add({ decl with Property = styleProp; Value = s })
        | None -> results.Add({ decl with Property = styleProp; Value = Keyword "initial" })
        match color with
        | Some c -> results.Add({ decl with Property = colorProp; Value = c })
        | None -> results.Add({ decl with Property = colorProp; Value = Keyword "initial" })

        results |> List.ofSeq
    | "border-width" | "border-style" | "border-color" ->
        let suffix =
            match decl.Property with
            | "border-width" -> "-width"
            | "border-style" -> "-style"
            | _ -> "-color"
        let expandFourSide t r b l =
            [ { decl with Property = "border-top" + suffix; Value = t }
              { decl with Property = "border-right" + suffix; Value = r }
              { decl with Property = "border-bottom" + suffix; Value = b }
              { decl with Property = "border-left" + suffix; Value = l } ]
        let vals =
            match decl.Value with
            | Keyword s ->
                CssParser.componentsOfText s
                |> List.choose (function
                    | CssParser.CvWhitespace -> None
                    | cv -> Some (CssParser.parseValueFromComponents [cv]))
            | v -> [v]
        match vals with
        | [a] -> expandFourSide a a a a
        | [a; b] -> expandFourSide a b a b
        | [a; b; c] -> expandFourSide a b c b
        | [a; b; c; d] -> expandFourSide a b c d
        | _ -> []
    | "border-radius" ->
        // border-radius shorthand: 1-4 values per axis, mapped to corners (TL, TR, BR, BL).
        // The elliptical "<h-radii> / <v-radii>" form emits the vertical radii as `-y` longhands.
        //   1: all  2: TL/BR, TR/BL  3: TL, TR/BL, BR  4: TL, TR, BR, BL
        let corners = ["border-top-left-radius"; "border-top-right-radius"; "border-bottom-right-radius"; "border-bottom-left-radius"]
        let mapCorners (vals: Value[]) : Value[] =
            match vals.Length with
            | 0 -> [| decl.Value; decl.Value; decl.Value; decl.Value |]
            | 1 -> [| vals.[0]; vals.[0]; vals.[0]; vals.[0] |]
            | 2 -> [| vals.[0]; vals.[1]; vals.[0]; vals.[1] |]
            | 3 -> [| vals.[0]; vals.[1]; vals.[2]; vals.[1] |]
            | _ -> [| vals.[0]; vals.[1]; vals.[2]; vals.[3] |]
        let parseVals (str: string) =
            str.Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries) |> Array.map CssParser.parseValue
        match decl.Value with
        | Keyword s ->
            let (hStr, vOpt) =
                if s.Contains("/") then
                    let i = s.IndexOf('/')
                    (s.Substring(0, i).Trim(), Some (s.Substring(i + 1).Trim()))
                else (s.Trim(), None)
            let rx = mapCorners (parseVals hStr)
            let rxDecls = corners |> List.mapi (fun i name -> { decl with Property = name; Value = rx.[i] })
            let ryDecls =
                match vOpt with
                | Some vStr ->
                    let ry = mapCorners (parseVals vStr)
                    corners |> List.mapi (fun i name -> { decl with Property = name + "-y"; Value = ry.[i] })
                | None -> []
            rxDecls @ ryDecls
        | _ -> corners |> List.map (fun name -> { decl with Property = name; Value = decl.Value })
    | "outline" ->
        // outline: width style color (order can vary)
        // e.g., outline: 2px solid red
        match decl.Value with
        | Keyword valueStr ->
            let parts = valueStr.Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries)
            let results = ResizeArray<MatchedDecl>()
            for part in parts do
                let partLower = part.ToLower()
                // Check if it's a style keyword
                if List.contains partLower ["none"; "solid"; "dashed"; "dotted"; "double"; "groove"; "ridge"; "inset"; "outset"] then
                    results.Add({ decl with Property = "outline-style"; Value = Keyword partLower })
                // Check if it's a length
                elif System.Char.IsDigit(partLower.[0]) || partLower.[0] = '.' then
                    let v = CssParser.parseValue part
                    results.Add({ decl with Property = "outline-width"; Value = v })
                else
                    // Assume it's a color
                    let c = CssParser.parseValue part
                    results.Add({ decl with Property = "outline-color"; Value = c })
            List.ofSeq results
        | _ -> [decl]
    | "list-style" ->
        // list-style shorthand: type position (image not supported)
        // e.g., "list-style: square inside" or "list-style: decimal"
        match decl.Value with
        | Keyword value ->
            let parts = value.Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries)
            let results = ResizeArray<MatchedDecl>()
            let typeKeywords = ["disc"; "circle"; "square"; "decimal"; "decimal-leading-zero";
                                "lower-alpha"; "upper-alpha"; "lower-roman"; "upper-roman";
                                "disclosure-closed"; "disclosure-open"; "none"]
            let positionKeywords = ["inside"; "outside"]
            for part in parts do
                let partLower = part.ToLower()
                if List.contains partLower typeKeywords then
                    results.Add({ decl with Property = "list-style-type"; Value = Keyword partLower })
                elif List.contains partLower positionKeywords then
                    results.Add({ decl with Property = "list-style-position"; Value = Keyword partLower })
            if results.Count > 0 then List.ofSeq results else [decl]
        | _ -> [decl]
    | "text-decoration" ->
        // text-decoration shorthand: line || style || color. The style model carries one
        // decoration line, so this preserves the existing single-line behavior while
        // allowing common forms such as `underline dotted`.
        match decl.Value with
        | Keyword value ->
            let parts = value.Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries)
            let results = ResizeArray<MatchedDecl>()
            let lineKeywords = set ["none"; "underline"; "overline"; "line-through"]
            let styleKeywords = set ["solid"; "double"; "dotted"; "dashed"; "wavy"]
            for part in parts do
                let partLower = part.ToLowerInvariant()
                if Set.contains partLower lineKeywords then
                    results.Add({ decl with Property = "text-decoration-line"; Value = Keyword partLower })
                elif Set.contains partLower styleKeywords then
                    results.Add({ decl with Property = "text-decoration-style"; Value = Keyword partLower })
                else
                    let colorValue = CssParser.parseValue part
                    match colorValue with
                    | Color _ | CurrentColor ->
                        results.Add({ decl with Property = "text-decoration-color"; Value = colorValue })
                    | _ -> ()
            if results.Count > 0 then List.ofSeq results else [decl]
        | _ -> [decl]
    | "animation" ->
        // animation shorthand: name duration [timing] [delay] [iteration-count] [direction] [fill-mode] [play-state]
        match decl.Value with
        | Keyword "none" -> [{ decl with Property = "animation-name"; Value = Keyword "none" }]
        | Keyword s ->
            let splitTopLevelSpaces (text: string) =
                let tokens = ResizeArray<string>()
                let mutable depth = 0
                let mutable tokenStart = -1
                for i = 0 to text.Length - 1 do
                    let ch = text.[i]
                    if ch = '(' then
                        if tokenStart < 0 then tokenStart <- i
                        depth <- depth + 1
                    elif ch = ')' then
                        if tokenStart < 0 then tokenStart <- i
                        if depth > 0 then depth <- depth - 1
                    elif (ch = ' ' || ch = '\t' || ch = '\r' || ch = '\n') && depth = 0 then
                        if tokenStart >= 0 then
                            tokens.Add(text.Substring(tokenStart, i - tokenStart))
                            tokenStart <- -1
                    else
                        if tokenStart < 0 then tokenStart <- i
                if tokenStart >= 0 then
                    tokens.Add(text.Substring(tokenStart, text.Length - tokenStart))
                tokens.ToArray()
            let parts = splitTopLevelSpaces s
            let isDuration (p: string) =
                if p.EndsWith("ms") then
                    match System.Double.TryParse(p.Substring(0, p.Length - 2)) with (true, _) -> true | _ -> false
                elif p.EndsWith("s") then
                    match System.Double.TryParse(p.Substring(0, p.Length - 1)) with (true, _) -> true | _ -> false
                else false
            let isTimingFn (p: string) =
                let low = p.ToLowerInvariant()
                List.contains low ["ease"; "linear"; "ease-in"; "ease-out"; "ease-in-out"; "step-start"; "step-end"]
                || (low.StartsWith("cubic-bezier(") && low.EndsWith(")"))
                || (low.StartsWith("steps(") && low.EndsWith(")"))
                || (low.StartsWith("linear(") && low.EndsWith(")"))
            let isDirection (p: string) = List.contains p ["normal"; "reverse"; "alternate"; "alternate-reverse"]
            let isFillMode (p: string) = List.contains p ["none"; "forwards"; "backwards"; "both"]
            let isPlayState (p: string) = p = "running" || p = "paused"
            let isIterCount (p: string) = p = "infinite" || (match System.Double.TryParse(p) with (true, _) -> true | _ -> false)

            let results = ResizeArray<MatchedDecl>()
            let mutable durationFound = false
            let mutable nameFound = false
            for part in parts do
                if isDuration part && not durationFound then
                    results.Add({ decl with Property = "animation-duration"; Value = Keyword part })
                    durationFound <- true
                elif isDuration part && durationFound then
                    results.Add({ decl with Property = "animation-delay"; Value = Keyword part })
                elif isTimingFn part then
                    results.Add({ decl with Property = "animation-timing-function"; Value = Keyword part })
                elif isDirection part then
                    // direction/fill-mode/iteration keywords are matched by category
                    // regardless of position; the name is whatever isn't a keyword.
                    // (CSS allows e.g. `animation: linear both reveal` where the name
                    // follows the fill-mode.)
                    results.Add({ decl with Property = "animation-direction"; Value = Keyword part })
                elif isFillMode part then
                    results.Add({ decl with Property = "animation-fill-mode"; Value = Keyword part })
                elif isPlayState part then
                    results.Add({ decl with Property = "animation-play-state"; Value = Keyword part })
                elif isIterCount part then
                    results.Add({ decl with Property = "animation-iteration-count"; Value = Keyword part })
                elif not nameFound then
                    results.Add({ decl with Property = "animation-name"; Value = Keyword part })
                    nameFound <- true
            if results.Count > 0 then List.ofSeq results else [decl]
        | _ -> [decl]
    | "word-wrap" ->
        // word-wrap is a legacy alias for overflow-wrap
        [{ decl with Property = "overflow-wrap" }]
    | "font" ->
        // The slash is a CSS delimiter even without surrounding whitespace.
        // Token boundaries also keep units, quoted families and calc() intact.
        match decl.Value with
        | Keyword value ->
            let results = ResizeArray<MatchedDecl>()
            let add prop v = results.Add({ decl with Property = prop; Value = v })
            let rec skipSpace tokens =
                match tokens with
                | CvWhitespace :: rest -> skipSpace rest
                | _ -> tokens
            let family tokens =
                match skipSpace tokens with
                | [] -> false
                | names ->
                    add "font-family" (Keyword (serializeComponentValues names))
                    true
            let sizeAndFamily size rest =
                add "font-size" (parseValueFromComponents [size])
                match skipSpace rest with
                | CvDelim "/" :: tail ->
                    match skipSpace tail with
                    | height :: names ->
                        add "line-height" (parseValueFromComponents [height])
                        family names
                    | [] -> false
                | names -> family names
            let rec parseFontParts tokens =
                match skipSpace tokens with
                | CvIdent word :: rest ->
                    match word.ToLowerInvariant() with
                    | "normal" -> parseFontParts rest
                    | "italic" | "oblique" ->
                        add "font-style" (Keyword (word.ToLowerInvariant()))
                        parseFontParts rest
                    | "bold" | "bolder" | "lighter" ->
                        add "font-weight" (Keyword (word.ToLowerInvariant()))
                        parseFontParts rest
                    | "small-caps" ->
                        add "font-variant" (Keyword "small-caps")
                        parseFontParts rest
                    | "xx-small" | "x-small" | "small" | "medium" | "large" | "x-large"
                    | "xx-large" | "xxx-large" | "smaller" | "larger" ->
                        sizeAndFamily (CvIdent (word.ToLowerInvariant())) rest
                    | _ -> false
                | CvNumber (weight, raw) :: rest when weight >= 1.0 && weight <= 1000.0 ->
                    add "font-weight" (Keyword raw)
                    parseFontParts rest
                | ((CvDimension _ | CvPercentage _ | CvFunction _ | CvNumber (0.0, _)) as size) :: rest ->
                    sizeAndFamily size rest
                | _ -> false
            if parseFontParts (componentsOfText value) then List.ofSeq results else [decl]
        | _ -> [decl]
    | "grid-template" ->
        match decl.Value with
        | Keyword "none" ->
            [ { decl with Property = "grid-template-rows"; Value = Keyword "none" }
              { decl with Property = "grid-template-columns"; Value = Keyword "none" }
              { decl with Property = "grid-template-areas"; Value = Keyword "none" } ]
        | Keyword raw ->
            let s = raw.Trim()
            // Split on first top-level '/' outside quotes, parens, and [...] line-name brackets.
            let mutable slashIdx = -1
            let mutable parenDepth = 0
            let mutable bracketDepth = 0
            let mutable inQuote = '\000'
            let mutable i = 0
            while i < s.Length && slashIdx < 0 do
                let c = s.[i]
                if inQuote <> '\000' then
                    if c = '\\' && i + 1 < s.Length then i <- i + 1
                    elif c = inQuote then inQuote <- '\000'
                elif c = '"' || c = '\'' then
                    inQuote <- c
                elif c = '(' then parenDepth <- parenDepth + 1
                elif c = ')' && parenDepth > 0 then parenDepth <- parenDepth - 1
                elif c = '[' then bracketDepth <- bracketDepth + 1
                elif c = ']' && bracketDepth > 0 then bracketDepth <- bracketDepth - 1
                elif c = '/' && parenDepth = 0 && bracketDepth = 0 then
                    slashIdx <- i
                i <- i + 1
            let leftPart = if slashIdx >= 0 then s.Substring(0, slashIdx).Trim() else s
            let colsPart = if slashIdx >= 0 then Some (s.Substring(slashIdx + 1).Trim()) else None
            if leftPart.Contains("\"") || leftPart.Contains("'") then
                // Areas syntax: ( [line-names]? <string> <track-size>? [line-names]? )+ ( / <explicit-track-list> )?
                let areas = ResizeArray<string>()
                let rows = ResizeArray<string>()
                let mutable pos = 0
                let mutable pendingTokens = System.Text.StringBuilder()
                let flushPendingAsRowSize () =
                    let t = pendingTokens.ToString().Trim()
                    pendingTokens.Clear() |> ignore
                    if areas.Count > 0 then
                        rows.Add(if t = "" then "auto" else t)
                while pos < leftPart.Length do
                    let c = leftPart.[pos]
                    if c = '"' || c = '\'' then
                        if areas.Count > 0 then flushPendingAsRowSize ()
                        else pendingTokens.Clear() |> ignore
                        let q = c
                        pos <- pos + 1
                        let qsb = System.Text.StringBuilder()
                        while pos < leftPart.Length && leftPart.[pos] <> q do
                            if leftPart.[pos] = '\\' && pos + 1 < leftPart.Length then
                                qsb.Append(leftPart.[pos + 1]) |> ignore
                                pos <- pos + 2
                            else
                                qsb.Append(leftPart.[pos]) |> ignore
                                pos <- pos + 1
                        if pos < leftPart.Length then pos <- pos + 1
                        areas.Add("\"" + qsb.ToString() + "\"")
                    elif c = '[' then
                        // Skip [line-name] annotations between rows
                        pos <- pos + 1
                        while pos < leftPart.Length && leftPart.[pos] <> ']' do pos <- pos + 1
                        if pos < leftPart.Length then pos <- pos + 1
                    else
                        pendingTokens.Append(c) |> ignore
                        pos <- pos + 1
                if areas.Count > 0 then
                    flushPendingAsRowSize ()
                    let areasVal = String.concat " " areas
                    let rowsVal = String.concat " " rows
                    let colsVal = match colsPart with Some c when c <> "" -> c | _ -> "none"
                    [ { decl with Property = "grid-template-areas"; Value = Keyword areasVal }
                      { decl with Property = "grid-template-rows"; Value = CssParser.parseDeclarationValue "grid-template-rows" rowsVal }
                      { decl with Property = "grid-template-columns"; Value = CssParser.parseDeclarationValue "grid-template-columns" colsVal } ]
                else
                    [decl]
            else
                match colsPart with
                | Some cols when cols <> "" && leftPart <> "" ->
                    [ { decl with Property = "grid-template-rows"; Value = CssParser.parseDeclarationValue "grid-template-rows" leftPart }
                      { decl with Property = "grid-template-columns"; Value = CssParser.parseDeclarationValue "grid-template-columns" cols }
                      { decl with Property = "grid-template-areas"; Value = Keyword "none" } ]
                | _ -> [decl]
        | _ -> [decl]
    | "-webkit-background-clip" -> [ { decl with Property = "background-clip" } ]
    | _ -> [decl]

/// Leaf shorthands whose per-component expansion may leave longhands unspecified.
/// Per CSS Cascade §7.3 a shorthand sets ALL its longhands, so any the value did
/// not name reverts to its initial — e.g. `font: 14px serif` must reset font-weight/
/// font-style/line-height, and `outline: 1px solid` must reset outline-color.
/// (Box shorthands and `background` already emit every longhand; `border`/`flex`
/// go through intermediate shorthands / have special defaults and are excluded.)
let private leafShorthandLonghands (prop: string) : string list option =
    match prop with
    | "font" -> Some ["font-style"; "font-variant"; "font-weight"; "font-size"; "line-height"; "font-family"]
    | "outline" -> Some ["outline-width"; "outline-style"; "outline-color"]
    | "list-style" -> Some ["list-style-type"; "list-style-position"; "list-style-image"]
    | "animation" -> Some ["animation-name"; "animation-duration"; "animation-timing-function"; "animation-delay";
                           "animation-iteration-count"; "animation-direction"; "animation-fill-mode";
                           "animation-play-state"; "animation-timeline"; "animation-range"]
    | _ -> None

/// The longhands a shorthand with var() is held for until substitution (background and animation
/// keep their own handling).
let private varShorthandLonghands (prop: string) : string list option =
    let sides (suffix: string) = [ "border-top-" + suffix; "border-right-" + suffix; "border-bottom-" + suffix; "border-left-" + suffix ]
    match prop with
    | "border" -> Some (sides "width" @ sides "style" @ sides "color")
    | "border-top" | "border-right" | "border-bottom" | "border-left"
    | "border-block-start" | "border-block-end" | "border-inline-start" | "border-inline-end" ->
        Some [ prop + "-width"; prop + "-style"; prop + "-color" ]
    | "border-inline" | "border-block" ->
        Some [ prop + "-start-width"; prop + "-start-style"; prop + "-start-color"
               prop + "-end-width"; prop + "-end-style"; prop + "-end-color" ]
    | "border-inline-width" | "border-block-width" ->
        let axisPrefix = prop.Substring(0, prop.Length - 6)
        Some [ axisPrefix + "-start-width"; axisPrefix + "-end-width" ]
    | "border-inline-style" | "border-block-style" ->
        let axisPrefix = prop.Substring(0, prop.Length - 6)
        Some [ axisPrefix + "-start-style"; axisPrefix + "-end-style" ]
    | "border-inline-color" | "border-block-color" ->
        let axisPrefix = prop.Substring(0, prop.Length - 6)
        Some [ axisPrefix + "-start-color"; axisPrefix + "-end-color" ]
    | "border-width" -> Some (sides "width")
    | "border-style" -> Some (sides "style")
    | "border-color" -> Some (sides "color")
    | "border-radius" ->
        Some [ "border-top-left-radius"; "border-top-right-radius"; "border-bottom-right-radius"; "border-bottom-left-radius"
               "border-top-left-radius-y"; "border-top-right-radius-y"; "border-bottom-right-radius-y"; "border-bottom-left-radius-y" ]
    | "outline" -> Some [ "outline-width"; "outline-style"; "outline-color" ]
    | "margin" -> Some [ "margin-top"; "margin-right"; "margin-bottom"; "margin-left" ]
    | "padding" -> Some [ "padding-top"; "padding-right"; "padding-bottom"; "padding-left" ]
    | "margin-inline" | "margin-block" | "padding-inline" | "padding-block" | "inset-inline" | "inset-block" ->
        Some [prop + "-start"; prop + "-end"]
    | "inset" -> Some [ "top"; "right"; "bottom"; "left" ]
    | "grid-column" | "grid-row" -> Some [ prop + "-start"; prop + "-end" ]
    | "grid-area" -> Some [ "grid-row-start"; "grid-column-start"; "grid-row-end"; "grid-column-end"; "grid-area" ]
    | "grid-template" -> Some [ "grid-template-rows"; "grid-template-columns"; "grid-template-areas" ]
    | "gap" -> Some [ "row-gap"; "column-gap" ]
    | "flex" -> Some [ "flex-grow"; "flex-shrink"; "flex-basis" ]
    | "flex-flow" -> Some [ "flex-direction"; "flex-wrap" ]
    | "overflow" -> Some [ "overflow-x"; "overflow-y" ]
    | "text-decoration" -> Some [ "text-decoration-line"; "text-decoration-style"; "text-decoration-color" ]
    | "place-items" -> Some [ "align-items"; "justify-items" ]
    | "place-content" -> Some [ "align-content"; "justify-content" ]
    | "font" | "list-style" -> leafShorthandLonghands prop
    | _ -> None

/// The longhands of each shorthand, found by expanding it with `initial` (None: not a shorthand).
let private shorthandLonghandsCache = System.Collections.Generic.Dictionary<string, string list option>()

/// A shorthand whose value holds var() is expanded after substitution, per element (CSS Variables
/// 1 §3.2): each of its longhands holds the shorthand and its tokens until resolvePendingShorthands.
/// Split by position first, GitHub's border: var(--w) solid var(--c) put var(--w) in the border
/// colour and drew a dark frame where the page has a light grey one.
let rec expandShorthandWithReset (decl: MatchedDecl) : MatchedDecl list =
    match decl.Value with
    | WithUrlBase (baseUrl, value) ->
        expandShorthandWithReset { decl with Value = value } |> List.map (atUrlBase baseUrl)
    | Unresolved tokens ->
        match shorthandLonghands decl with
        | Some longhands -> longhands |> List.map (fun lh -> { decl with Property = lh; Value = PendingShorthand (decl.Property, tokens) })
        | None -> [decl]
    | _ when decl.Property = "white-space" ->
        match decl.Value with
        | Keyword kw ->
            let kwl = kw.ToLowerInvariant()
            if kwl = "normal" || kwl = "nowrap" || kwl = "pre" || kwl = "pre-wrap" || kwl = "pre-line" || kwl = "break-spaces"
               || kwl = "collapse" || kwl = "preserve" || kwl = "preserve-breaks"
               || kwl = "inherit" || kwl = "initial" || kwl = "unset" || kwl = "revert" || kwl = "revert-layer" then
                expandShorthand decl
            else
                []
        | _ -> expandShorthand decl
    | _ ->
    let expanded = expandShorthand decl
    match leafShorthandLonghands decl.Property with
    // Only reset when expansion actually produced longhands (not the unparsed
    // `[decl]` fallback, which keeps Property = the shorthand name).
    | Some longhands when expanded |> List.exists (fun d -> d.Property <> decl.Property) ->
        let produced =
            expanded
            |> List.collect (fun d ->
                match leafShorthandLonghands d.Property with
                | Some leaves -> d.Property :: leaves
                | None -> [d.Property])
            |> Set.ofList
        let resets =
            longhands
            |> List.filter (fun lh -> not (Set.contains lh produced))
            |> List.map (fun lh -> { decl with Property = lh; Value = Keyword "initial" })
        expanded @ resets
    | _ -> expanded

and private shorthandLonghands (decl: MatchedDecl) : string list option =
    match varShorthandLonghands decl.Property with
    | Some longhands -> Some longhands
    | None ->
        match shorthandLonghandsCache.TryGetValue decl.Property with
        | true, known -> known
        | _ ->
            let properties =
                expandShorthandWithReset { decl with Value = Keyword "initial" }
                |> List.collect expandShorthand
                |> List.map (fun d -> d.Property)
                |> List.distinct
            let known = if properties = [decl.Property] || properties.IsEmpty then None else Some properties
            shorthandLonghandsCache.[decl.Property] <- known
            known

/// CSS Grid §7.3: each string is a row, and whitespace need not separate a
/// named cell from a null cell (one or more consecutive dots).
let private parseGridTemplateAreas tokens =
    let isName c =
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
        || c = '-' || c = '_' || c >= '\u0080'
    let mutable bounds = Map.empty
    let mutable columns = 0
    let mutable row = 1
    let parseRow (text: string) =
        let mutable col = 1
        let mutable pos = 0
        let mutable valid = true
        while valid && pos < text.Length do
            match text.[pos] with
            | ' ' | '\t' | '\n' | '\r' | '\f' -> pos <- pos + 1
            | '.' ->
                while pos < text.Length && text.[pos] = '.' do pos <- pos + 1
                col <- col + 1
            | c when isName c ->
                let start = pos
                while pos < text.Length && isName text.[pos] do pos <- pos + 1
                let name = text.Substring(start, pos - start)
                let rect =
                    match Map.tryFind name bounds with
                    | Some (rs, cs, _, ce, count) ->
                        rs, min cs col, row + 1, max ce (col + 1), count + 1
                    | None -> row, col, row + 1, col + 1, 1
                bounds <- Map.add name rect bounds
                col <- col + 1
            | _ -> valid <- false
        if row = 1 then columns <- col - 1
        row <- row + 1
        valid && columns > 0 && col - 1 = columns
    let rec parseRows = function
        | TWhitespace :: rest -> parseRows rest
        | TString text :: rest when parseRow text -> parseRows rest
        | [TEof] -> columns > 0
        | _ -> false
    let isRectangle _ (rs, cs, re, ce, count) = count = (re - rs) * (ce - cs)
    if parseRows tokens && Map.forall isRectangle bounds then Some bounds else None

let rec private isValidGridTemplateAreas value =
    let rec hasVar = function
        | TIdent name :: TLParen :: _ when name.ToLowerInvariant() = "var" -> true
        | _ :: rest -> hasVar rest
        | [] -> false
    match value with
    | WithUrlBase (_, inner) -> isValidGridTemplateAreas inner
    | Unresolved _ | Keyword ("none" | "inherit" | "initial" | "unset" | "revert" | "revert-layer") -> true
    | Keyword text ->
        let tokens = CssParser.tokenize text
        (parseGridTemplateAreas tokens).IsSome || hasVar tokens
    | _ -> false

// The second pass expands intermediate shorthands (e.g. border -> border-width -> sides).
// Pending var() longhands are markers here, not substituted values.
let private expandDeclarations decls =
    decls
    |> List.collect expandShorthandWithReset
    |> List.collect expandShorthand
    |> List.filter (fun d -> d.Property <> "grid-template-areas" || isValidGridTemplateAreas d.Value)
    // A longhand of a shorthand that names things (font, list-style, animation, grid) was not
    // normalized with it: its keywords are, through the tokenizer, for the longhand. (Goes when
    // shorthands expand on the component tree.)
    |> List.map (fun d ->
        match d.Value with
        | Keyword text when CssParser.identifiersAreKeywords d.Property && CssParser.lowerAscii text <> text ->
            let value = CssParser.parseDeclarationValue d.Property text
            { d with Value = value }
        | _ -> d)


let private compareInt left right =
    if left < right then -1
    elif left > right then 1
    else 0

let private originRank (d: MatchedDecl) =
    // CSS Cascade §6.4: origin+importance is a coarser tier than layers/specificity.
    // Normal: UA < user < author. !important inverts: author < user < UA.
    match d.Important, d.Origin with
    | false, UserAgent -> 0
    | false, User -> 1
    | false, Author -> 2
    | true, Author -> 0
    | true, User -> 1
    | true, UserAgent -> 2

let private layerRank (d: MatchedDecl) =
    // CSS Cascade §6.1: within the same importance, cascade layers outrank
    // specificity. For normal decls a later layer wins and unlayered
    // (LayerOrder = -1) beats every layer; for !important the layer order is
    // inverted (earlier layer wins, unlayered !important loses to layered).
    // Style attributes outrank rules of the same origin and importance, even layered !important.
    if d.Specificity = Specificity.inline_ then System.Int32.MaxValue
    elif d.Important then
        if d.LayerOrder < 0 then System.Int32.MinValue else -d.LayerOrder
    else
        if d.LayerOrder < 0 then System.Int32.MaxValue else d.LayerOrder

let private compareSpecificityExplicit (left: Specificity) (right: Specificity) =
    let (la, lb, lc, ld) = left
    let (ra, rb, rc, rd) = right
    let a = compareInt la ra
    if a <> 0 then a
    else
        let b = compareInt lb rb
        if b <> 0 then b
        else
            let c = compareInt lc rc
            if c <> 0 then c
            else compareInt ld rd

let private compareCascadeDecl (left: MatchedDecl) (right: MatchedDecl) =
    let imp = compareInt (if left.Important then 1 else 0) (if right.Important then 1 else 0)
    if imp <> 0 then imp
    else
        let origin = compareInt (originRank left) (originRank right)
        if origin <> 0 then origin
        else
            let layer = compareInt (layerRank left) (layerRank right)
            if layer <> 0 then layer
            else
                let spec = compareSpecificityExplicit left.Specificity right.Specificity
                if spec <> 0 then spec
                else compareInt left.Order right.Order

// Logical sides participate in the same cascade as their physical counterparts.
// Keep winners for both inline directions until inheritance has resolved direction.
let private physicalLogicalProperty rtl (property: string) =
    let startSide = if rtl then "right" else "left"
    let endSide = if rtl then "left" else "right"
    let isY = property.EndsWith("-radius-y")
    let prop = if isY then property.Substring(0, property.Length - 2) else property
    let mapped =
      match prop with
      | "margin-inline-start" -> "margin-" + startSide
      | "margin-inline-end" -> "margin-" + endSide
      | "padding-inline-start" -> "padding-" + startSide
      | "padding-inline-end" -> "padding-" + endSide
      | "margin-block-start" -> "margin-top"
      | "margin-block-end" -> "margin-bottom"
      | "padding-block-start" -> "padding-top"
      | "padding-block-end" -> "padding-bottom"
      | "inset-inline-start" -> startSide
      | "inset-inline-end" -> endSide
      | "inset-block-start" -> "top"
      | "inset-block-end" -> "bottom"
      | "border-inline-start-width" -> "border-" + startSide + "-width"
      | "border-inline-start-style" -> "border-" + startSide + "-style"
      | "border-inline-start-color" -> "border-" + startSide + "-color"
      | "border-inline-end-width" -> "border-" + endSide + "-width"
      | "border-inline-end-style" -> "border-" + endSide + "-style"
      | "border-inline-end-color" -> "border-" + endSide + "-color"
      | "border-block-start-width" -> "border-top-width"
      | "border-block-start-style" -> "border-top-style"
      | "border-block-start-color" -> "border-top-color"
      | "border-block-end-width" -> "border-bottom-width"
      | "border-block-end-style" -> "border-bottom-style"
      | "border-block-end-color" -> "border-bottom-color"
      | "border-start-start-radius" -> "border-top-" + startSide + "-radius"
      | "border-start-end-radius" -> "border-top-" + endSide + "-radius"
      | "border-end-start-radius" -> "border-bottom-" + startSide + "-radius"
      | "border-end-end-radius" -> "border-bottom-" + endSide + "-radius"
      | _ -> prop
    if isY then mapped + "-y" else mapped

let private logicalCascadePrefix = "\u0002logical:"

let private containsLogical (expanded: MatchedDecl list) =
    expanded |> List.exists (fun d -> physicalLogicalProperty false d.Property <> d.Property)

let private cascadeWinners hasLogical (expanded: MatchedDecl list) =
    let candidates =
        if not hasLogical then expanded
        else
            expanded |> List.collect (fun d ->
                let left = physicalLogicalProperty false d.Property
                let right = physicalLogicalProperty true d.Property
                let isBoxSide =
                    left.StartsWith("margin-") || left.StartsWith("padding-")
                    || left.StartsWith("border-top-") || left.StartsWith("border-right-")
                    || left.StartsWith("border-bottom-") || left.StartsWith("border-left-")
                    || left = "left" || left = "right" || left = "top" || left = "bottom"
                if isBoxSide then
                    [{ d with Property = logicalCascadePrefix + "ltr:" + left }
                     { d with Property = logicalCascadePrefix + "rtl:" + right }]
                else [d])
    candidates
    |> List.fold (fun winners decl ->
        match Map.tryFind decl.Property winners with
        | Some current when compareCascadeDecl current decl > 0 -> winners
        | _ -> Map.add decl.Property decl winners)
        Map.empty

let private winnerValues (winners: Map<string, MatchedDecl>) = winners |> Map.map (fun _ d -> d.Value)

let private cascadeExpanded expanded =
    expanded |> cascadeWinners (containsLogical expanded) |> winnerValues

let private prepareUniversal expanded =
    let build logical =
        let winners = cascadeWinners logical expanded
        { Winners = winners; Values = winnerValues winners }
    let logical = containsLogical expanded
    let directional = build true
    { Physical = if logical then directional else build false
      Directional = directional; HasLogical = logical }

let private cascadeOnBase seed expanded =
    match seed with
    | None -> cascadeExpanded expanded
    | Some baseRules ->
        let logical = baseRules.HasLogical || containsLogical expanded
        let basis = if logical then baseRules.Directional else baseRules.Physical
        let overrides = cascadeWinners logical expanded
        Map.fold (fun values key winner ->
            match Map.tryFind key basis.Winners with
            | Some universal when compareCascadeDecl universal winner > 0 -> values
            | _ -> Map.add key winner.Value values) basis.Values overrides

/// Index and prepare declaration blocks once. Origin counts refer to top-level stylesheet items.
let indexStylesheetWithOrigins stylesheet uaRuleCount userRuleCount =
    let prepare rule = rawRuleDeclarations Author 0 -1 Specificity.zero rule |> expandDeclarations
    buildStylesheetIndex prepare prepareUniversal specificity stylesheet uaRuleCount userRuleCount

/// The index of the stylesheet laid out last. A document lays out the same stylesheet object frame
/// after frame; indexing it again made a new index each time, and the caches keyed by the index
/// (the grouped-rule index, the pseudo-element content rules) gained an entry per layout that no
/// later layout could hit.
let private lastIndexed = System.Collections.Generic.List<StyleSheet * int * int * IndexedStylesheet>()

/// indexStylesheetWithOrigins, reusing the last index when the stylesheet is the same object.
let indexStylesheetWithOriginsReused (stylesheet: StyleSheet) (uaRuleCount: int) (userRuleCount: int) : IndexedStylesheet =
    lock lastIndexed (fun () ->
        let reused =
            if lastIndexed.Count = 1 then
                let (sheet, ua, user, indexed) = lastIndexed.[0]
                if obj.ReferenceEquals(sheet, stylesheet) && ua = uaRuleCount && user = userRuleCount then Some indexed else None
            else None
        match reused with
        | Some indexed -> indexed
        | None ->
            let indexed = indexStylesheetWithOrigins stylesheet uaRuleCount userRuleCount
            lastIndexed.Clear()
            lastIndexed.Add((stylesheet, uaRuleCount, userRuleCount, indexed))
            indexed)

/// Build an indexed stylesheet with only UA-vs-author origin distinction.
let indexStylesheetWithOrigin (stylesheet: StyleSheet) (uaRuleCount: int) : IndexedStylesheet =
    indexStylesheetWithOrigins stylesheet uaRuleCount 0

/// Build an indexed stylesheet with no origin distinction (all author).
let indexStylesheet (stylesheet: StyleSheet) : IndexedStylesheet =
    indexStylesheetWithOrigin stylesheet 0

/// Apply cascade: !important wins, then origin/layer, specificity, and source order.
let cascade (decls: MatchedDecl list) : Map<string, Value> =
    cascadeExpanded (expandDeclarations decls)

/// Properties that inherit from parent
let inheritedProperties = Set.ofList (svgPaintProperties @ [
    "color"
    "-webkit-text-fill-color"
    "font-family"
    "font-size"
    "font-weight"
    "font-style"
    "line-height"
    "text-align"
    "text-align-last"
    "text-indent"
    "white-space"
    "word-break"
    "overflow-wrap"
    "text-decoration"
    "text-decoration-line"
    "text-decoration-style"
    "text-decoration-color"
    "text-decoration-thickness"
    "text-transform"
    "letter-spacing"
    "word-spacing"
    "visibility"
    "pointer-events"
    "list-style-type"
    "list-style-position"
    "list-style-image"
    // Additional CSS-inherited properties (per each property's "Inherited: yes" line)
    "font-variant"
    "font-stretch"
    "cursor"
    "quotes"
    "caption-side"
    "border-collapse"
    "border-spacing"
    "empty-cells"
    "tab-size"
    "hyphens"
    "text-shadow"
    "caret-color"
    "scrollbar-color"
    "writing-mode"
    "direction"
    "text-orientation"
    "--cellpadding"
    // Not inherited per CSS spec, but text nodes need parent's text-overflow for ellipsis rendering
    "text-overflow"
    // CSS Color Adjust §2: color-scheme propagates down the tree so descendants
    // can resolve light-dark() and UA colors against the same scheme as :root.
    "color-scheme"
])

let private hasPendingShorthandValue (v: Value) =
    match v with
    | CssParser.PendingShorthand _ | CssParser.WithUrlBase (_, CssParser.PendingShorthand _) -> true
    | _ -> false

/// True if `cascaded` can depend on a non-inherited property or shorthand expansion from `parentComputed`.
let readsNonInheritedParent (cascaded: Map<string, Value>) : bool =
    let mutable reads = false
    for KeyValue(prop, value) in cascaded do
        if not reads then
            if hasPendingShorthandValue value then
                reads <- true
            else
                match value with
                | Keyword "inherit" ->
                    if prop.StartsWith(logicalCascadePrefix, System.StringComparison.Ordinal)
                       || (not (Set.contains prop inheritedProperties)
                           && not (prop.StartsWith("--", System.StringComparison.Ordinal))) then
                        reads <- true
                | _ -> ()
    reads

/// Initial values for properties
let initialValues = Map.ofList [
    "display", Keyword "block"
    "flex-direction", Keyword "row"
    "flex-wrap", Keyword "nowrap"
    "justify-content", Keyword "flex-start"
    "align-items", Keyword "stretch"
    "align-content", Keyword "stretch"
    "gap", Length (0.0, "px")
    "flex-grow", Length (0.0, "")
    "flex-shrink", Length (1.0, "")
    "flex-basis", Keyword "auto"
    "order", Length (0.0, "")
    "align-self", Keyword "auto"
    "position", Keyword "static"
    "top", Keyword "auto"
    "right", Keyword "auto"
    "bottom", Keyword "auto"
    "left", Keyword "auto"
    "z-index", Keyword "auto"
    "float", Keyword "none"
    "clear", Keyword "none"
    "width", Keyword "auto"
    "height", Keyword "auto"
    "padding", Length (0.0, "px")
    "padding-top", Length (0.0, "px")
    "padding-right", Length (0.0, "px")
    "padding-bottom", Length (0.0, "px")
    "padding-left", Length (0.0, "px")
    "margin", Length (0.0, "px")
    "margin-top", Length (0.0, "px")
    "margin-right", Length (0.0, "px")
    "margin-bottom", Length (0.0, "px")
    "margin-left", Length (0.0, "px")
    "border-width", Length (0.0, "px")
    "border-style", Keyword "none"
    "border-color", Color (0uy, 0uy, 0uy, 255uy)
    "border-top-width", Length (0.0, "px")
    "border-right-width", Length (0.0, "px")
    "border-bottom-width", Length (0.0, "px")
    "border-left-width", Length (0.0, "px")
    "border-top-style", Keyword "none"
    "border-right-style", Keyword "none"
    "border-bottom-style", Keyword "none"
    "border-left-style", Keyword "none"
    "border-top-color", CurrentColor
    "border-right-color", CurrentColor
    "border-bottom-color", CurrentColor
    "border-left-color", CurrentColor
    "border-radius", Length (0.0, "px")
    "border-top-left-radius", Length (0.0, "px")
    "border-top-right-radius", Length (0.0, "px")
    "border-bottom-left-radius", Length (0.0, "px")
    "border-bottom-right-radius", Length (0.0, "px")
    "box-sizing", Keyword "content-box"
    "min-width", Keyword "auto"
    "max-width", Keyword "none"
    "min-height", Keyword "auto"
    "max-height", Keyword "none"
    "color", Color (0uy, 0uy, 0uy, 255uy)
    "background-color", Keyword "transparent"
    "background-image", Keyword "none"
    "background-size", Keyword "auto"
    "background-position", Keyword "0% 0%"
    "background-repeat", Keyword "repeat"
    "font-size", Length (16.0, "px")
    "font-family", Keyword "sans-serif"
    "font-weight", Keyword "normal"
    "font-style", Keyword "normal"
    "line-height", Keyword "normal"
    "text-align", Keyword "start"  // initial is 'start' (normalized to left for LTR)
    "text-align-last", Keyword "auto"
    "text-indent", Length (0.0, "px")
    "text-overflow", Keyword "clip"
    "white-space", Keyword "normal"
    "word-break", Keyword "normal"
    "overflow-wrap", Keyword "normal"
    "unicode-bidi", Keyword "normal"
    "text-decoration", Keyword "none"
    "text-transform", Keyword "none"
    "letter-spacing", Keyword "normal"
    "word-spacing", Keyword "normal"
    "box-shadow", Keyword "none"
    "text-shadow", Keyword "none"
    "opacity", Length (1.0, "")
    "visibility", Keyword "visible"
    "fill", Color (0uy, 0uy, 0uy, 255uy)
    "fill-rule", Keyword "nonzero"
    "clip-rule", Keyword "nonzero"
    "fill-opacity", Length (1.0, "")
    "stroke", Keyword "none"
    "stroke-width", Length (1.0, "")
    "stroke-opacity", Length (1.0, "")
    "stroke-linecap", Keyword "butt"
    "stroke-linejoin", Keyword "miter"
    "stroke-miterlimit", Length (4.0, "")
    "stroke-dasharray", Keyword "none"
    "stroke-dashoffset", Length (0.0, "")
    "scrollbar-gutter", Keyword "auto"
    "scrollbar-width", Keyword "auto"
    "overflow-clip-margin", Length (0.0, "px")
    "transform", Keyword "none"
    "transform-origin", Keyword "50% 50%"
    "outline-width", Length (0.0, "px")
    "outline-style", Keyword "none"
    "outline-color", CurrentColor
    "outline-offset", Length (0.0, "px")
    "animation-name", Keyword "none"
    "animation-duration", Keyword "0s"
    "animation-timing-function", Keyword "ease"
    "animation-delay", Keyword "0s"
    "animation-iteration-count", Keyword "1"
    "animation-direction", Keyword "normal"
    "animation-fill-mode", Keyword "none"
    "animation-play-state", Keyword "running"
    "animation-timeline", Keyword "auto"
    "animation-range", Keyword "normal"
]

/// HTML elements whose default display is block and that the table in `elementDefaultDisplay`
/// does not name otherwise. First the block-level elements of the HTML Rendering section
/// (flow content, sections and headings, lists, fieldset, details, frames). Then elements that are not block in the
/// HTML rendering section but keep the block default they had here, so this table changes
/// nothing for them: embedded content, whose sizing layout decides by tag (canvas, video,
/// audio, iframe, object, embed, applet, picture, marquee); and
/// the elements the UA sheet hides, which matter only to a consumer without that sheet.
let private htmlBlockDefaultElements = Set.ofList [
    "html"; "body"; "address"; "blockquote"; "center"; "dialog"; "div"; "figure"; "figcaption"
    "footer"; "form"; "header"; "hr"; "legend"; "listing"; "main"; "p"; "plaintext"; "pre"
    "search"; "xmp"
    "article"; "aside"; "h1"; "h2"; "h3"; "h4"; "h5"; "h6"; "hgroup"; "nav"; "section"
    "dir"; "dd"; "dl"; "dt"; "menu"; "ol"; "ul"
    "fieldset"; "details"; "frameset"; "frame"; "optgroup"
    "canvas"; "video"; "audio"; "iframe"; "object"; "embed"; "applet"; "picture"; "marquee"
    "head"; "title"; "meta"; "link"; "style"; "script"; "base"; "basefont"; "template"
    "noscript"; "noframes"; "noembed"; "datalist"; "param"; "source"; "track"; "option"
]

/// The display an element has before any style sheet. CSS Display §2: the initial value
/// of `display` is inline, so an HTML element the HTML rendering section gives no other
/// display is inline, and so is every unknown or custom element (`<x-label>`,
/// `<gu-island>`): HTMLUnknownElement and autonomous custom elements have no UA rule.
/// Elements of other namespaces (`isHtml` false: SVG, MathML) keep the block fallback;
/// SVG content is laid out by tag and the UA sheet names the inline MathML elements.
let elementDefaultDisplay (isHtml: bool) (tagName: string) : Value =
    match tagName.ToLower() with
    // Inline elements
    | "span" | "a" | "strong" | "em" | "b" | "i" | "u" | "s" | "code" | "small"
    | "sub" | "sup" | "label" | "abbr" | "cite" | "q" | "mark" | "time" | "data"
    | "var" | "samp" | "kbd" | "dfn" | "bdo" | "bdi" -> Keyword "inline"
    // Inline-block elements (replaced / inline-level by default).
    // svg is an inline replaced element — defaulting it to block made inline
    // icons in text break onto their own line.
    | "img" | "svg" | "button" | "input" | "select" | "textarea" -> Keyword "inline-block"
    // List items
    | "li" | "summary" -> Keyword "list-item"
    // Table elements
    | "table" -> Keyword "table"
    | "tr" -> Keyword "table-row"
    | "td" | "th" -> Keyword "table-cell"
    | "thead" -> Keyword "table-header-group"
    | "tbody" -> Keyword "table-row-group"
    | "tfoot" -> Keyword "table-footer-group"
    | "caption" -> Keyword "table-caption"
    | "col" -> Keyword "table-column"
    | "colgroup" -> Keyword "table-column-group"
    // HTML §15.3.1: slot { display: contents }.
    | "slot" when isHtml -> Keyword "contents"
    | tag when not isHtml || Set.contains tag htmlBlockDefaultElements -> Keyword "block"
    // Every other HTML element, known or not, is inline.
    | _ -> Keyword "inline"

/// Default display of an HTML element (see `elementDefaultDisplay`).
let getElementDefaultDisplay (tagName: string) : Value = elementDefaultDisplay true tagName

/// Whether the element's UA defaults are the HTML ones. No element (a pseudo-element's
/// style, ::backdrop) counts as HTML.
let private hasHtmlUaDefaults (elem: Element option) =
    match elem with
    | Some (Dom.Element (_, ns, _, _)) -> ns = Dom.HTML
    | _ -> true

/// The key of an element's UA defaults in the per-tag caches: the tag, and for an element
/// of another namespace the tag with a suffix no tag name can contain, so an SVG `text`
/// and an unknown HTML `text` do not share defaults.
let private uaDefaultsKey (isHtml: bool) (tagName: string) =
    if isHtml then tagName else tagName + " foreign"

/// Apply user-agent default styles for an element of the given namespace kind (lowest
/// priority, overridden by author/inline)
let applyUADefaultsFor (isHtml: bool) (tagName: string) (style: Map<string, Value>) : Map<string, Value> =
    let mutable s = style
    // Display
    s <- Map.add "display" (elementDefaultDisplay isHtml tagName) s
    // Tag-specific defaults
    match tagName.ToLower() with
    // Headings
    | "h1" ->
        s <- Map.add "font-size" (Length (2.0, "em")) s
        s <- Map.add "font-weight" (Keyword "bold") s
        s <- Map.add "margin-top" (Length (0.67, "em")) s
        s <- Map.add "margin-bottom" (Length (0.67, "em")) s
    | "h2" ->
        s <- Map.add "font-size" (Length (1.5, "em")) s
        s <- Map.add "font-weight" (Keyword "bold") s
        s <- Map.add "margin-top" (Length (0.83, "em")) s
        s <- Map.add "margin-bottom" (Length (0.83, "em")) s
    | "h3" ->
        s <- Map.add "font-size" (Length (1.17, "em")) s
        s <- Map.add "font-weight" (Keyword "bold") s
        s <- Map.add "margin-top" (Length (1.0, "em")) s
        s <- Map.add "margin-bottom" (Length (1.0, "em")) s
    | "h4" ->
        s <- Map.add "font-weight" (Keyword "bold") s
        s <- Map.add "margin-top" (Length (1.33, "em")) s
        s <- Map.add "margin-bottom" (Length (1.33, "em")) s
    | "h5" ->
        s <- Map.add "font-size" (Length (0.83, "em")) s
        s <- Map.add "font-weight" (Keyword "bold") s
        s <- Map.add "margin-top" (Length (1.67, "em")) s
        s <- Map.add "margin-bottom" (Length (1.67, "em")) s
    | "h6" ->
        s <- Map.add "font-size" (Length (0.67, "em")) s
        s <- Map.add "font-weight" (Keyword "bold") s
        s <- Map.add "margin-top" (Length (2.33, "em")) s
        s <- Map.add "margin-bottom" (Length (2.33, "em")) s
    // Paragraphs and block text
    | "p" | "figure" | "figcaption" ->
        s <- Map.add "margin-top" (Length (1.0, "em")) s
        s <- Map.add "margin-bottom" (Length (1.0, "em")) s
    | "blockquote" ->
        s <- Map.add "margin-top" (Length (1.0, "em")) s
        s <- Map.add "margin-bottom" (Length (1.0, "em")) s
        s <- Map.add "margin-left" (Length (40.0, "px")) s
        s <- Map.add "margin-right" (Length (40.0, "px")) s
    // Bold/italic
    | "b" | "strong" ->
        s <- Map.add "font-weight" (Keyword "bold") s
    | "i" | "em" | "cite" | "var" | "dfn" ->
        s <- Map.add "font-style" (Keyword "italic") s
    // Small
    | "big" ->
        s <- Map.add "font-size" (Keyword "larger") s
    | "small" ->
        s <- Map.add "font-size" (Keyword "smaller") s
    // Sub/Sup
    | "sub" ->
        s <- Map.add "font-size" (Length (0.83, "em")) s
        s <- Map.add "vertical-align" (Keyword "sub") s
    | "sup" ->
        s <- Map.add "font-size" (Length (0.83, "em")) s
        s <- Map.add "vertical-align" (Keyword "super") s
    // Monospace
    | "code" | "kbd" | "samp" ->
        s <- Map.add "font-family" (Keyword "monospace") s
    | "pre" ->
        s <- Map.add "font-family" (Keyword "monospace") s
        s <- Map.add "white-space" (Keyword "pre") s
        s <- Map.add "margin-top" (Length (1.0, "em")) s
        s <- Map.add "margin-bottom" (Length (1.0, "em")) s
    | "nobr" ->
        s <- Map.add "white-space" (Keyword "nowrap") s
    // Lists
    | "ul" | "ol" ->
        s <- Map.add "margin-top" (Length (1.0, "em")) s
        s <- Map.add "margin-bottom" (Length (1.0, "em")) s
        s <- Map.add "padding-left" (Length (40.0, "px")) s
    | "summary" ->
        s <- Map.add "list-style-type" (Keyword "disclosure-closed") s
    // Underline / strikethrough
    | "u" | "ins" ->
        s <- Map.add "text-decoration" (Keyword "underline") s
    | "s" | "del" | "strike" ->
        s <- Map.add "text-decoration" (Keyword "line-through") s
    // Mark
    | "mark" ->
        s <- Map.add "background-color" (Color (255uy, 255uy, 0uy, 255uy)) s
    // HR
    | "hr" ->
        s <- Map.add "margin-top" (Length (0.5, "em")) s
        s <- Map.add "margin-bottom" (Length (0.5, "em")) s
        s <- Map.add "border-top-style" (Keyword "inset") s
        s <- Map.add "border-right-style" (Keyword "inset") s
        s <- Map.add "border-bottom-style" (Keyword "inset") s
        s <- Map.add "border-left-style" (Keyword "inset") s
        s <- Map.add "border-top-width" (Length (1.0, "px")) s
        s <- Map.add "border-right-width" (Length (1.0, "px")) s
        s <- Map.add "border-bottom-width" (Length (1.0, "px")) s
        s <- Map.add "border-left-width" (Length (1.0, "px")) s
        s <- Map.add "border-top-color" (Color (128uy, 128uy, 128uy, 255uy)) s
        s <- Map.add "border-right-color" (Color (128uy, 128uy, 128uy, 255uy)) s
        s <- Map.add "border-bottom-color" (Color (128uy, 128uy, 128uy, 255uy)) s
        s <- Map.add "border-left-color" (Color (128uy, 128uy, 128uy, 255uy)) s
    // Table cells — per HTML spec, default vertical-align is middle
    | "td" | "th" ->
        s <- Map.add "padding-top" (Length (1.0, "px")) s
        s <- Map.add "padding-right" (Length (1.0, "px")) s
        s <- Map.add "padding-bottom" (Length (1.0, "px")) s
        s <- Map.add "padding-left" (Length (1.0, "px")) s
        s <- Map.add "vertical-align" (Keyword "middle") s
        if tagName = "th" then
            s <- Map.add "font-weight" (Keyword "bold") s
            s <- Map.add "text-align" (Keyword "center") s
    // Body
    | "body" ->
        s <- Map.add "margin" (Length (8.0, "px")) s
        s <- Map.add "margin-top" (Length (8.0, "px")) s
        s <- Map.add "margin-right" (Length (8.0, "px")) s
        s <- Map.add "margin-bottom" (Length (8.0, "px")) s
        s <- Map.add "margin-left" (Length (8.0, "px")) s
    | _ -> ()
    s

/// Apply the user-agent default styles of an HTML element.
let applyUADefaults (tagName: string) (style: Map<string, Value>) : Map<string, Value> =
    applyUADefaultsFor true tagName style

/// Map presentational HTML attributes to CSS property values.
/// These have lower specificity than author CSS but override UA defaults.
let applyPresentationalAttributes (elem: Element) (style: Map<string, Value>) : Map<string, Value> =
    let mutable s = style
    let attr name = htmlAttr name elem
    let tagName = Dom.Node.tagName elem
    // bgcolor -> background-color
    match attr "bgcolor" with
    | Some c ->
        match CssParser.parseColorValue c with
        | Some (r, g, b, a) -> s <- Map.add "background-color" (Color (r, g, b, a)) s
        | None -> ()
    | None -> ()
    // width attribute (for table, td, th, img, etc.)
    match attr "width" with
    | Some w ->
        if w.EndsWith("%") then
            match System.Double.TryParse(w.TrimEnd('%')) with
            | true, v -> s <- Map.add "width" (Length (v, "%")) s
            | _ -> ()
        else
            match System.Double.TryParse(w.TrimEnd('p','x')) with
            | true, v -> s <- Map.add "width" (Length (v, "px")) s
            | _ -> ()
    | None -> ()
    // height attribute
    match attr "height" with
    | Some h ->
        match System.Double.TryParse(h.TrimEnd('p','x')) with
        | true, v -> s <- Map.add "height" (Length (v, "px")) s
        | _ -> ()
    | None -> ()
    // align attribute -> text-align (for block elements) or margin auto (for tables)
    match attr "align" with
    | Some "center" ->
        if tagName = "table" then
            s <- Map.add "margin-left" (Keyword "auto") s
            s <- Map.add "margin-right" (Keyword "auto") s
        else
            s <- Map.add "text-align" (Keyword "center") s
    | Some "right" -> s <- Map.add "text-align" (Keyword "right") s
    | Some "left" -> s <- Map.add "text-align" (Keyword "left") s
    | _ -> ()
    // valign -> vertical-align
    match attr "valign" with
    | Some "top" -> s <- Map.add "vertical-align" (Keyword "top") s
    | Some "middle" -> s <- Map.add "vertical-align" (Keyword "middle") s
    | Some "bottom" -> s <- Map.add "vertical-align" (Keyword "bottom") s
    | _ -> ()
    // ol/li type -> list-style-type presentational hint
    if tagName = "ol" || tagName = "li" then
        match attr "type" with
        | Some "1" -> s <- Map.add "list-style-type" (Keyword "decimal") s
        | Some "a" -> s <- Map.add "list-style-type" (Keyword "lower-alpha") s
        | Some "A" -> s <- Map.add "list-style-type" (Keyword "upper-alpha") s
        | Some "i" -> s <- Map.add "list-style-type" (Keyword "lower-roman") s
        | Some "I" -> s <- Map.add "list-style-type" (Keyword "upper-roman") s
        | _ -> ()
    // cellspacing -> border-spacing (on table)
    match attr "cellspacing" with
    | Some sp ->
        match System.Double.TryParse(sp) with
        | true, v -> s <- Map.add "border-spacing" (Length (v, "px")) s
        | _ -> ()
    | None -> ()
    // cellpadding -> padding on cells (stored as custom property for table to use)
    match attr "cellpadding" with
    | Some cp ->
        match System.Double.TryParse(cp) with
        | true, v -> s <- Map.add "--cellpadding" (Length (v, "px")) s
        | _ -> ()
    | None -> ()
    // Apply inherited --cellpadding on td/th as padding (presentational hint level)
    if tagName = "td" || tagName = "th" then
        match Map.tryFind "--cellpadding" s with
        | Some (Length (v, _)) ->
            s <- Map.add "padding-top" (Length (v, "px")) s
            s <- Map.add "padding-right" (Length (v, "px")) s
            s <- Map.add "padding-bottom" (Length (v, "px")) s
            s <- Map.add "padding-left" (Length (v, "px")) s
        | _ -> ()
    // border attribute on table
    match attr "border" with
    | Some b ->
        match System.Double.TryParse(b) with
        | true, v when v > 0.0 ->
            s <- Map.add "border-top-width" (Length (v, "px")) s
            s <- Map.add "border-right-width" (Length (v, "px")) s
            s <- Map.add "border-bottom-width" (Length (v, "px")) s
            s <- Map.add "border-left-width" (Length (v, "px")) s
            s <- Map.add "border-top-style" (Keyword "solid") s
            s <- Map.add "border-right-style" (Keyword "solid") s
            s <- Map.add "border-bottom-style" (Keyword "solid") s
            s <- Map.add "border-left-style" (Keyword "solid") s
        | _ -> ()
    | None -> ()
    // HTML §6.12 / §15.3.1: [popover]:not(:popover-open) { display: none }
    if attr "popover" |> Option.isSome && attr " popover-open" |> Option.isNone then
        s <- Map.add "display" (Keyword "none") s
    s

let private isRegisteredCustomValueValid (ctx: Units.Context) (syntax: string) (value: Value) =
    let s = syntax.Trim().Trim('"').Trim('\'').ToLowerInvariant()
    match s with
    | "*" -> true
    | "<color>" ->
        match value with
        | Color _ | CurrentColor -> true
        | Keyword kw -> parseColorValue kw |> Option.isSome
        | _ -> false
    | "<length>" ->
        match value with
        | Length (_, "%") -> false
        | Length (n, unit) -> Units.lengthToPixels ctx n unit |> Option.isSome
        | Calc expr ->
            match Units.evalCalcTyped ctx expr with
            | Some (_, Units.CalcLengthPercentageValue) -> true
            | _ -> false
        | _ -> false
    | "<percentage>" ->
        match value with
        | Length (_, "%") -> true
        | _ -> false
    | "<length-percentage>" ->
        match value with
        | Length (n, unit) -> unit = "%" || Units.lengthToPixels ctx n unit |> Option.isSome
        | Calc expr ->
            match Units.evalCalcTyped ctx expr with
            | Some (_, Units.CalcLengthPercentageValue) -> true
            | _ -> false
        | _ -> false
    | "<number>" ->
        match value with
        | Length (_, "") -> true
        | Keyword kw ->
            match System.Double.TryParse(kw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
            | true, _ -> true
            | _ -> false
        | Calc expr ->
            match Units.evalCalcTyped ctx expr with
            | Some (_, Units.CalcNumberValue) -> true
            | _ -> false
        | _ -> false
    | "<integer>" ->
        match value with
        | Length (n, "") -> abs (n - round n) < 0.000001
        | Keyword kw ->
            match System.Int32.TryParse(kw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture) with
            | true, _ -> true
            | _ -> false
        | _ -> false
    | _ -> true

let private normalizeRegisteredCustomValue (syntax: string) (value: Value) =
    let s = syntax.Trim().Trim('"').Trim('\'')
    if s = "*" then value
    else
        match value with
        | Keyword raw -> CssParser.parseValue raw
        | _ -> value

let private registeredCustomFallback (registrations: Map<string, CustomPropertyRegistration>) (parentStyle: Map<string, Value>) name =
    match Map.tryFind name registrations with
    | Some reg when reg.Inherits ->
        Map.tryFind name parentStyle
        |> Option.orElse (reg.InitialValue |> Option.map (normalizeRegisteredCustomValue reg.Syntax))
    | Some reg -> reg.InitialValue |> Option.map (normalizeRegisteredCustomValue reg.Syntax)
    | None -> None

/// The base shared by every tag under this parent. Start with the persistent initial map
/// instead of inserting all its non-inherited properties again for every new child tag.
let private initialAndInheritedFromInitial (registrations: Map<string, CustomPropertyRegistration>) (parentStyle: Map<string, Value>) : Map<string, Value> =
    let mutable layer = initialValues
    for KeyValue(prop, value) in parentStyle do
        if (prop.StartsWith("--") && not (Map.containsKey prop registrations))
           || Set.contains prop inheritedProperties then
            layer <- Map.add prop value layer
    // Registered properties inherit only if requested; otherwise they start at initial-value.
    for KeyValue(name, reg) in registrations do
        match Map.tryFind name parentStyle, reg.InitialValue with
        | Some pv, _ when reg.Inherits ->
            layer <- Map.add name (normalizeRegisteredCustomValue reg.Syntax pv) layer
        | _, Some iv ->
            layer <- Map.add name (normalizeRegisteredCustomValue reg.Syntax iv) layer
        | _ -> ()
    layer

/// The same layer built down from the parent: a computed style holds every property of
/// `initialValues` (it was built on them), so keeping the parent's map and setting back only its
/// non-inherited properties gives the same map. A page's inherited custom properties (reddit:
/// design tokens on every element) are then shared, not inserted again for every parent. A parent
/// map without every initial property (none is computed so, but a caller may pass one) takes the
/// path from the initial values.
let private initialAndInherited (registrations: Map<string, CustomPropertyRegistration>) (parentStyle: Map<string, Value>) : Map<string, Value> =
    if parentStyle.Count < initialValues.Count then initialAndInheritedFromInitial registrations parentStyle else
    let mutable layer = parentStyle
    let mutable complete = true
    let mutable initialSeen = 0
    for KeyValue(prop, value) in parentStyle do
        if prop.StartsWith("--") then
            // Inheriting registered custom properties stay as-is; non-inheriting ones reset below.
            match Map.tryFind prop registrations with
            | Some reg when not reg.Inherits -> layer <- Map.remove prop layer
            | _ -> ()
        elif Set.contains prop inheritedProperties then
            if Map.containsKey prop initialValues then initialSeen <- initialSeen + 1
        else
            match Map.tryFind prop initialValues with
            | Some initial ->
                initialSeen <- initialSeen + 1
                if not (obj.ReferenceEquals(value, initial)) && value <> initial then layer <- Map.add prop initial layer
            | None -> layer <- Map.remove prop layer
    if initialSeen <> initialValues.Count then initialAndInheritedFromInitial registrations parentStyle else
    for KeyValue(name, reg) in registrations do
        if reg.Inherits then
            if not (Map.containsKey name parentStyle) then
                match reg.InitialValue with
                | Some iv -> layer <- Map.add name (normalizeRegisteredCustomValue reg.Syntax iv) layer
                | None -> ()
        else
            match reg.InitialValue with
            | Some iv -> layer <- Map.add name (normalizeRegisteredCustomValue reg.Syntax iv) layer
            | None -> ()
    layer

let private uaDefaultsByTag = System.Collections.Generic.Dictionary<string, Map<string, Value>>()

/// Just the tag-specific overrides. The common initial values are already in the base.
let private uaDefaults (isHtml: bool) (tagName: string) : Map<string, Value> =
    let key = uaDefaultsKey isHtml tagName
    lock uaDefaultsByTag (fun () ->
        match uaDefaultsByTag.TryGetValue key with
        | true, b -> b
        | _ ->
            let b = applyUADefaultsFor isHtml tagName Map.empty
            uaDefaultsByTag.[key] <- b
            b)

/// Per parent Map (by identity; equal computed styles are one object) and registrations: the
/// inherited layer, and the base per tag built on it. Every child of a parent shares them, so
/// an element no longer copies its parent's custom properties (react.dev: about 970).
let private keywordMayReadDynamicUnits (s: string) =
    let mutable i = 0
    let mutable hit = false
    while not hit && i < s.Length do
        let c = s.[i]
        if c = '(' || c = '%' || (c >= '0' && c <= '9') then hit <- true
        i <- i + 1
    hit

let private valueReadsLayoutBoxContext (v: Value) : bool =
    match v with
    | Length (_, "%") -> true
    | Length (_, ("cqw" | "cqh" | "cqi" | "cqb" | "cqmin" | "cqmax")) -> true
    | Length _ | Color _ | CurrentColor -> false
    | Keyword s ->
        keywordMayReadDynamicUnits s
        && (s.IndexOf('%') >= 0
            || s.IndexOf("cq", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("calc(", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("var(", System.StringComparison.OrdinalIgnoreCase) >= 0)
    | Gradient _ | Gradients _ | Calc _ | Unresolved _ | PendingShorthand _ | WithUrlBase _ -> true

let private valueReadsViewportUnits (v: Value) : bool =
    match v with
    | Length (_, u) ->
        match u with
        | "vw" | "vh" | "vmin" | "vmax" | "vi" | "vb"
        | "dvw" | "dvh" | "svw" | "svh" | "lvw" | "lvh"
        | "dvi" | "dvb" | "svi" | "svb" | "lvi" | "lvb"
        | "cqw" | "cqh" | "cqi" | "cqb" | "cqmin" | "cqmax" -> true
        | _ -> false
    | Color _ | CurrentColor -> false
    | Keyword s ->
        keywordMayReadDynamicUnits s
        && (s.IndexOf("vw", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("vh", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("vmin", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("vmax", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("vi", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("vb", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("cq", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("calc(", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("var(", System.StringComparison.OrdinalIgnoreCase) >= 0)
    | Gradient _ | Gradients _ | Calc _ | Unresolved _ | PendingShorthand _ | WithUrlBase _ -> true

let private parentLayerReadsLayoutBoxContext (parentLayer: Map<string, Value>) : bool =
    if parentLayer.IsEmpty then false
    else
        let check prop =
            match Map.tryFind prop parentLayer with
            | Some v -> valueReadsLayoutBoxContext v
            | None -> false
        check "text-indent" || check "letter-spacing" || check "word-spacing"
        || check "border-spacing" || check "line-height"

let private layerReadsViewportUnits (layer: Map<string, Value>) : bool =
    if layer.IsEmpty then false
    else
        let check prop =
            match Map.tryFind prop layer with
            | Some v -> valueReadsViewportUnits v
            | None -> false
        check "font-size" || check "line-height" || check "text-indent"
        || check "letter-spacing" || check "word-spacing" || check "border-spacing"

let private inheritedBaseCache =
    System.Collections.Generic.Dictionary<obj, obj * Map<string, Value> * System.Collections.Generic.Dictionary<string, Map<string, Value>>>(HashIdentity.Reference)

let private inheritedBaseCacheLimit = 20000

let private inheritedLayerCache =
    System.Collections.Generic.Dictionary<obj, obj * Map<string, Value> * bool * bool>(HashIdentity.Reference)

let private inheritedLayerCacheLimit = 16384

/// Forget the inherited bases. Its keys are the computed styles of one layout pass (a pass interns
/// its styles afresh, so the next pass has other parents): a layout starts it over, or it would keep
/// up to 20000 parents of passes long gone, and everything built from them.
let resetInheritedBaseCache () =
    lock inheritedBaseCache (fun () -> inheritedBaseCache.Clear())

/// Extract or reuse the canonical inherited-property + custom-property layer of `parentStyle`
/// together with cached box-context and viewport-unit dependency flags.
let private inheritedLayerInfo (registrations: Map<string, CustomPropertyRegistration>) (parentStyle: Map<string, Value>) : Map<string, Value> * bool * bool =
    lock inheritedLayerCache (fun () ->
        match inheritedLayerCache.TryGetValue (box parentStyle) with
        | true, (regs, layer, readsBox, readsViewport) when obj.ReferenceEquals(regs, registrations) ->
            (layer, readsBox, readsViewport)
        | _ ->
            if inheritedLayerCache.Count >= inheritedLayerCacheLimit then inheritedLayerCache.Clear()
            let layer = initialAndInherited registrations parentStyle
            let readsBox = parentLayerReadsLayoutBoxContext layer
            let readsViewport = layerReadsViewportUnits layer
            inheritedLayerCache.[box parentStyle] <- (box registrations, layer, readsBox, readsViewport)
            (layer, readsBox, readsViewport))

/// Extract or reuse the canonical inherited-property + custom-property layer of `parentStyle`.
let inheritedLayerOf (registrations: Map<string, CustomPropertyRegistration>) (parentStyle: Map<string, Value>) : Map<string, Value> =
    let (layer, _, _) = inheritedLayerInfo registrations parentStyle
    layer

let private recordDerivedInheritedLayer
    (registrations: Map<string, CustomPropertyRegistration>)
    (parentLayer: Map<string, Value>)
    (isHtml: bool)
    (tagName: string)
    (cascaded: Map<string, Value>)
    (shared: Map<string, Value>) =
    let alreadyCached =
        lock inheritedLayerCache (fun () ->
            match inheritedLayerCache.TryGetValue (box shared) with
            | true, (regs, _, _, _) -> obj.ReferenceEquals(regs, registrations)
            | _ -> false)
    if not alreadyCached then
        let mutable layer = parentLayer
        let syncProp (prop: string) =
            match Map.tryFind prop shared, Map.tryFind prop layer with
            | Some cv, Some lv when obj.ReferenceEquals(cv, lv) || cv = lv -> ()
            | Some cv, _ -> layer <- Map.add prop cv layer
            | None, Some _ -> layer <- Map.remove prop layer
            | None, None -> ()
        for KeyValue(prop, _) in uaDefaults isHtml tagName do
            if Set.contains prop inheritedProperties then syncProp prop
        for KeyValue(rawProp, _) in cascaded do
            let prop =
                if rawProp.StartsWith(logicalCascadePrefix, System.StringComparison.Ordinal) then
                    let stripLen = logicalCascadePrefix.Length + 4
                    if rawProp.Length > stripLen then rawProp.Substring(stripLen) else rawProp
                else rawProp
            if prop.StartsWith("--", System.StringComparison.Ordinal) then
                match Map.tryFind prop registrations with
                | Some reg when not reg.Inherits -> ()
                | _ -> syncProp prop
            elif Set.contains prop inheritedProperties then
                syncProp prop
        syncProp "font-size"
        syncProp "line-height"
        syncProp "fill"
        syncProp "stroke"
        syncProp "text-decoration-line"
        syncProp "text-decoration"
        let readsBox = parentLayerReadsLayoutBoxContext layer
        let readsViewport = layerReadsViewportUnits layer
        lock inheritedLayerCache (fun () ->
            if inheritedLayerCache.Count >= inheritedLayerCacheLimit then inheritedLayerCache.Clear()
            inheritedLayerCache.[box shared] <- (box registrations, layer, readsBox, readsViewport))

/// The computed style an element starts from: initial values, under its tag's UA defaults,
/// under what it inherits from `parentStyle`. Same precedence as adding them in that order.
let private inheritedBase (registrations: Map<string, CustomPropertyRegistration>) (parentStyle: Map<string, Value>) (layer: Map<string, Value>) (isHtml: bool) (tagName: string) : Map<string, Value> =
    let key = uaDefaultsKey isHtml tagName
    let baseKey = if parentStyle.Count >= initialValues.Count then box layer else box parentStyle
    let checkMissingInParent = parentStyle.Count < initialValues.Count
    lock inheritedBaseCache (fun () ->
        let byTag =
            match inheritedBaseCache.TryGetValue baseKey with
            | true, (regs, _, byTag) when obj.ReferenceEquals(regs, registrations) -> byTag
            | _ ->
                if inheritedBaseCache.Count >= inheritedBaseCacheLimit then inheritedBaseCache.Clear()
                let byTag = System.Collections.Generic.Dictionary<string, Map<string, Value>>()
                inheritedBaseCache.[baseKey] <- (box registrations, layer, byTag)
                byTag
        match byTag.TryGetValue key with
        | true, b -> b
        | _ ->
            let mutable b = layer
            for KeyValue(prop, value) in uaDefaults isHtml tagName do
                let inheritedFromParent =
                    Set.contains prop inheritedProperties
                    && (if checkMissingInParent then Map.containsKey prop parentStyle else Map.containsKey prop layer)
                if not inheritedFromParent then
                    b <- Map.add prop value b
            byTag.[key] <- b
            b)

let private formatCalcNumber (n: float) : string =
    if System.Double.IsNaN n then "nan"
    elif System.Double.IsInfinity n then (if n > 0.0 then "infinity" else "-infinity")
    else sprintf "%g" n

let rec private calcExprToString (expr: CalcExpr) : string =
    let wrapIfAddSub e =
        match e with
        | CalcAdd _ | CalcSub _ -> "(" + calcExprToString e + ")"
        | _ -> calcExprToString e
    let wrapIfBinOp e =
        match e with
        | CalcAdd _ | CalcSub _ | CalcMul _ | CalcDiv _ -> "(" + calcExprToString e + ")"
        | _ -> calcExprToString e
    match expr with
    | CalcNum n -> formatCalcNumber n
    | CalcLength (n, u) -> formatCalcNumber n + u
    | CalcAdd (a, b) -> calcExprToString a + " + " + calcExprToString b
    | CalcSub (a, b) -> calcExprToString a + " - " + wrapIfAddSub b
    | CalcMul (a, b) -> wrapIfAddSub a + " * " + wrapIfAddSub b
    | CalcDiv (a, b) -> wrapIfAddSub a + " / " + wrapIfBinOp b
    | CalcMin args -> "min(" + (args |> List.map calcExprToString |> String.concat ", ") + ")"
    | CalcMax args -> "max(" + (args |> List.map calcExprToString |> String.concat ", ") + ")"
    | CalcClamp (lo, v, hi) -> sprintf "clamp(%s, %s, %s)" (calcExprToString lo) (calcExprToString v) (calcExprToString hi)
    | CalcUnary (fn, arg) ->
        let fnName =
            match fn with
            | CalcAbs -> "abs" | CalcSign -> "sign" | CalcSin -> "sin"
            | CalcCos -> "cos" | CalcTan -> "tan" | CalcAsin -> "asin"
            | CalcAcos -> "acos" | CalcAtan -> "atan" | CalcSqrt -> "sqrt"
            | CalcExp -> "exp" | CalcLog -> "log"
        fnName + "(" + calcExprToString arg + ")"
    | CalcBinary (fn, a, b) ->
        let fnName =
            match fn with
            | CalcPow -> "pow" | CalcMod -> "mod" | CalcRem -> "rem"
            | CalcLogBase -> "log" | CalcAtan2 -> "atan2"
        sprintf "%s(%s, %s)" fnName (calcExprToString a) (calcExprToString b)
    | CalcVariadic (fn, args) ->
        let fnName = match fn with CalcHypot -> "hypot"
        fnName + "(" + (args |> List.map calcExprToString |> String.concat ", ") + ")"
    | CalcRound (strategy, value, step) ->
        let stratStr =
            match strategy with
            | RoundNearest -> "nearest"
            | RoundUp -> "up"
            | RoundDown -> "down"
            | RoundToZero -> "to-zero"
        match step with
        | Some s -> sprintf "round(%s, %s, %s)" stratStr (calcExprToString value) (calcExprToString s)
        | None when strategy = RoundNearest -> sprintf "round(%s)" (calcExprToString value)
        | None -> sprintf "round(%s, %s)" stratStr (calcExprToString value)

/// Convert a CSS Value to its string representation for var() substitution
let rec valueToString (v: Value) : string =
    match v with
    | Keyword s -> s
    | CurrentColor -> "currentcolor"
    | Length (n, u) -> sprintf "%g%s" n u
    | Calc expr -> "calc(" + calcExprToString expr + ")"
    | Color (r, g, b, a) -> if a < 255uy then sprintf "rgba(%d, %d, %d, %g)" r g b (float a / 255.0) else sprintf "rgb(%d, %d, %d)" r g b
    // A custom property from a style attribute is stored parsed: `--c: var(--d)` is Var, and it
    // substitutes as the reference it is, so the chain goes on (it was "unset": GitHub's frame
    // border, var(--product-border-color) set inline to var(--brand-color-border-subtle), lost its colour).
    | Unresolved tokens | PendingShorthand (_, tokens) -> (CssParser.serializeComponentValues tokens).Trim()
    | WithUrlBase (_, value) -> valueToString value
    | _ -> ""

/// Inspect a `color-scheme` keyword value and decide whether dark applies.
/// "dark" alone or "only dark" → dark. "dark light"/"light dark"/"normal"/
/// "auto" → light (we default to light for ambiguous values, matching our
/// prefers-color-scheme: light media-query policy).
let private isColorSchemeDark (cs: string) : bool =
    let tokens =
        cs.ToLowerInvariant().Split([|' '; '\t'|], System.StringSplitOptions.RemoveEmptyEntries)
        |> Array.filter (fun t -> t <> "only")
    tokens.Length > 0 && tokens |> Array.forall (fun t -> t = "dark")

/// Whether light-dark() takes its dark branch: the element's color-scheme is dark only.
let private isDarkScheme (computed: Map<string, Value>) =
    match Map.tryFind "color-scheme" computed with
    | Some (Keyword cs) -> isColorSchemeDark cs
    | _ -> false

/// The tokens a custom property substitutes: its declared token stream.
let private customPropertyTokens (value: Value) : ComponentValue list =
    match value with
    | Unresolved tokens -> tokens
    | other -> CssParser.tokenize (valueToString other) |> CssParser.parseComponentValues

/// The arguments before a function's first top-level comma, and those after it (None: no comma).
let private splitAtComma (args: ComponentValue list) =
    match List.tryFindIndex (fun cv -> cv = CvComma) args with
    | Some i -> List.take i args, Some (List.skip (i + 1) args)
    | None -> args, None

/// Substitute var() and light-dark() in a token tree (CSS Variables 1 §3, CSS Color 5 §10).
/// None when the value is invalid at computed-value time: a var() of a missing, guaranteed-
/// invalid or cyclic custom property with no fallback, so an outer var() takes its fallback.
/// `lightDark` None leaves light-dark() in place (a custom property's own value).
let rec private substituteTokens (computed: Map<string, Value>) (seen: Set<string>) (lightDark: bool option) (cvs: ComponentValue list) : ComponentValue list option =
    let out = ResizeArray<ComponentValue>()
    let mutable valid = true
    for cv in cvs do
        if valid then
            let put (tokens: ComponentValue list option) =
                match tokens with
                | Some tokens -> out.AddRange tokens
                | None -> valid <- false
            match cv with
            | CvFunction ("var", args) ->
                let nameTokens, fallback = splitAtComma args
                let fromFallback () = fallback |> Option.bind (substituteTokens computed seen lightDark)
                let name = nameTokens |> List.tryPick (fun t -> match t with CvIdent n -> Some n | _ -> None)
                match name with
                | Some name when not (Set.contains name seen) ->
                    match Map.tryFind name computed with
                    // `initial` is the guaranteed-invalid value of a custom property.
                    | None | Some (Keyword "initial") -> put (fromFallback ())
                    | Some value ->
                        match substituteTokens computed (Set.add name seen) lightDark (customPropertyTokens value) with
                        | Some tokens -> put (Some tokens)
                        | None -> put (fromFallback ())
                | _ -> put (fromFallback ())
            | CvFunction ("light-dark", args) when lightDark.IsSome ->
                let light, dark = splitAtComma args
                let chosen = if lightDark.Value then dark |> Option.defaultValue [] else light
                put (substituteTokens computed seen lightDark chosen)
            | CvFunction ("env", args) ->
                let nameTokens, fallback = splitAtComma args
                let fromFallback () = fallback |> Option.bind (substituteTokens computed seen lightDark)
                let name = nameTokens |> List.tryPick (fun t -> match t with CvIdent n -> Some n | _ -> None)
                match name with
                | Some n when n = "safe-area-inset-top" || n = "safe-area-inset-right" || n = "safe-area-inset-bottom" || n = "safe-area-inset-left" ->
                    put (Some [CvDimension (0.0, "0", "px")])
                | _ -> put (fromFallback ())
            | CvFunction (name, args) ->
                put (substituteTokens computed seen lightDark args |> Option.map (fun args -> [CvFunction (name, args)]))
            | CvBlock (opener, inner) ->
                put (substituteTokens computed seen lightDark inner |> Option.map (fun inner -> [CvBlock (opener, inner)]))
            | other -> out.Add other
    if valid then Some (List.ofSeq out) else None

/// A value with its var() / light-dark() substituted, its url()s resolved against the sheet that
/// declared it, its keywords normalized by `normalize`, and parsed. None when invalid at
/// computed-value time.
let rec private tryResolveValueWithOptions (allowEmpty: bool) (seen: Set<string>) (normalize: ComponentValue list -> ComponentValue list) (baseUrl: string option) (computed: Map<string, Value>) (v: Value) : Value option =
    match v with
    | WithUrlBase (baseUrl, value) -> tryResolveValueWithOptions allowEmpty seen normalize (Some baseUrl) computed value
    | Unresolved tokens ->
        match substituteTokens computed seen (Some (isDarkScheme computed)) tokens with
        | None -> None
        | Some tokens ->
            let trimmed = CssParser.trimComponentWhitespace tokens
            if not allowEmpty && trimmed.IsEmpty then None
            else
                let tokens =
                    match baseUrl with
                    | Some baseUrl -> CssParser.rebaseUrls (WhatwgUrl.resolveOrKeep baseUrl) trimmed
                    | None -> trimmed
                Some (CssParser.parseValueFromComponents (normalize tokens))
    | other -> Some other

let private tryResolveValue (normalize: ComponentValue list -> ComponentValue list) (baseUrl: string option) (computed: Map<string, Value>) (v: Value) : Value option =
    tryResolveValueWithOptions false Set.empty normalize baseUrl computed v

/// Apply inheritance and initial values
let private computeStyleFromLayer (ctx: Units.Context) (registrations: Map<string, CustomPropertyRegistration>) (cascaded: Map<string, Value>) (parentStyle: Map<string, Value>) (layer: Map<string, Value>) (tagName: string) (elem: Element option) : Map<string, Value> =
    // Initial values, under the UA defaults of the tag (by namespace), under what the element inherits.
    let mutable style = inheritedBase registrations parentStyle layer (hasHtmlUaDefaults elem) tagName

    // Apply presentational HTML attributes (lower priority than CSS)
    match elem with
    | Some e -> style <- applyPresentationalAttributes e style
    | None -> ()

    // Resolve a property to the inherited (parent) value, falling back to its initial.
    let inheritValue prop s =
        match Map.tryFind prop parentStyle with
        | Some pv -> Map.add prop pv s
        | None ->
            match Map.tryFind prop initialValues with
            | Some iv -> Map.add prop iv s
            | None ->
                match registeredCustomFallback registrations parentStyle prop with
                | Some fallback -> Map.add prop fallback s
                | None -> Map.remove prop s
    // Reset a property to its initial value (or drop it if we have no initial recorded).
    let initialValue prop s =
        match Map.tryFind prop initialValues with
        | Some iv -> Map.add prop iv s
        | None ->
            match Map.tryFind prop registrations with
            | Some reg ->
                match reg.InitialValue with
                | Some iv -> Map.add prop iv s
                | None -> Map.remove prop s
            | None -> Map.remove prop s

    let direction =
        match Map.tryFind "direction" cascaded with
        | Some (Keyword "rtl") -> "rtl"
        | Some (Keyword "ltr") | Some (Keyword "initial") -> "ltr"
        | _ ->
            match Map.tryFind "direction" parentStyle with
            | Some (Keyword "rtl") -> "rtl"
            | _ -> "ltr"
    let selectedPrefix = logicalCascadePrefix + direction + ":"
    let cascaded =
        cascaded |> Map.fold (fun acc prop value ->
            if prop.StartsWith(selectedPrefix) then
                Map.remove prop acc |> Map.add (prop.Substring(selectedPrefix.Length)) value
            elif prop.StartsWith(logicalCascadePrefix) then Map.remove prop acc
            else acc) cascaded

    // Apply cascaded values (highest priority), resolving CSS-wide keywords (CSS Cascade §7.3).
    // 'revert'/'revert-layer' are approximated by keeping the pre-author value (UA defaults +
    // inheritance) already in `style`, since author rules are the only origin we cascade here.
    for KeyValue(prop, value) in cascaded do
        style <-
            match value with
            | Keyword "inherit" -> inheritValue prop style
            | CurrentColor when prop = "color" -> inheritValue prop style
            | Keyword s when prop = "color" && s.Equals("currentcolor", System.StringComparison.OrdinalIgnoreCase) -> inheritValue prop style
            | Keyword "initial" -> initialValue prop style
            | Keyword "unset" ->
                if Set.contains prop inheritedProperties || (prop.StartsWith("--") && Map.tryFind prop registrations |> Option.map (fun r -> r.Inherits) |> Option.defaultValue false) then inheritValue prop style
                else initialValue prop style
            | Keyword "revert" | Keyword "revert-layer" -> style
            // A universal rule commonly redeclares the same custom properties on every
            // descendant. Keep their inherited map paths when the declaration already won
            // on the parent; a different token stream still replaces the inherited value.
            | _ when prop.StartsWith("--", System.StringComparison.Ordinal) ->
                match Map.tryFind prop style with
                | Some inherited when obj.ReferenceEquals(inherited, value) -> style
                | _ -> Map.add prop value style
            | _ -> Map.add prop value style

    // Registered custom properties are invalid at computed-value time if their
    // assigned token stream does not match the descriptor syntax. Fall back to
    // the inherited value (when registered as inheriting) or initial-value.
    if not registrations.IsEmpty then
        let hasSubstText (s: string) =
            s.IndexOf("var(", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("light-dark(", System.StringComparison.OrdinalIgnoreCase) >= 0
            || s.IndexOf("env(", System.StringComparison.OrdinalIgnoreCase) >= 0
        let isUnresolvedValue = function
            | Unresolved _ | WithUrlBase (_, Unresolved _) -> true
            | Keyword s -> hasSubstText s
            | WithUrlBase (_, Keyword s) -> hasSubstText s
            | _ -> false
        let toResolvableValue = function
            | Keyword s when hasSubstText s ->
                Unresolved (CssParser.tokenize s |> CssParser.parseComponentValues)
            | WithUrlBase (baseUrl, Keyword s) when hasSubstText s ->
                WithUrlBase (baseUrl, Unresolved (CssParser.tokenize s |> CssParser.parseComponentValues))
            | v -> v
        let validatePass wantUnresolved =
            for KeyValue(name, _) in cascaded do
                if name.StartsWith("--", System.StringComparison.Ordinal) then
                    match Map.tryFind name registrations, Map.tryFind name style with
                    | Some reg, Some value when isUnresolvedValue value = wantUnresolved ->
                        let resolvedOpt =
                            if wantUnresolved then
                                tryResolveValueWithOptions true (Set.singleton name) id None style (toResolvableValue value)
                            else
                                Some value
                        let isValid, finalValue =
                            match resolvedOpt with
                            | Some resolved ->
                                let normalized = normalizeRegisteredCustomValue reg.Syntax resolved
                                isRegisteredCustomValueValid ctx reg.Syntax normalized, normalized
                            | None -> false, value
                        if isValid then
                            if not (obj.ReferenceEquals(finalValue, value)) && finalValue <> value then
                                style <- Map.add name finalValue style
                        else
                            match registeredCustomFallback registrations parentStyle name with
                            | Some fallback ->
                                if not (obj.ReferenceEquals(fallback, value)) && fallback <> value then
                                    style <- Map.add name fallback style
                            | None -> style <- Map.remove name style
                    | _ -> ()
        validatePass false
        validatePass true

    // Non-custom properties whose substitution failed at computed-value time revert to inherited/initial.
    for KeyValue(prop, _) in cascaded do
        if not (prop.StartsWith("--", System.StringComparison.Ordinal)) then
            match Map.tryFind prop style with
            | Some ((Unresolved _ | WithUrlBase (_, Unresolved _)) as value) ->
                match tryResolveValueWithOptions false Set.empty (CssParser.normalizeComponents prop) None style value with
                | None ->
                    style <-
                        if Set.contains prop inheritedProperties then inheritValue prop style
                        else initialValue prop style
                | Some _ -> ()
            | _ -> ()

    // Ancestor text decorations do NOT propagate into atomic inline-level, floated, or
    // out-of-flow descendants (CSS Text Decoration 3 §3). Reset inherited text-decoration
    // unless explicitly declared on the element itself.
    if not (Map.containsKey "text-decoration-line" cascaded || Map.containsKey "text-decoration" cascaded) then
        let resolvedKw prop =
            match Map.tryFind prop style with
            | Some ((Unresolved _ | WithUrlBase _) as v) ->
                match tryResolveValueWithOptions false Set.empty (CssParser.normalizeComponents prop) None style v with
                | Some (Keyword s) -> Some s
                | _ -> None
            | Some (Keyword s) -> Some s
            | _ -> None
        let blocksTextDecorationPropagation =
            match resolvedKw "display" with
            | Some ("inline-block" | "inline-flex" | "inline-grid" | "inline-table"
                   | "inline flow-root" | "inline flex" | "inline grid" | "inline table") -> true
            | _ ->
                match resolvedKw "position" with
                | Some ("absolute" | "fixed") -> true
                | _ ->
                    match resolvedKw "float" with
                    | Some ("left" | "right") -> true
                    | _ -> false
        if blocksTextDecorationPropagation then
            style <-
                style
                |> Map.add "text-decoration-line" (Keyword "none")
                |> Map.add "text-decoration" (Keyword "none")

    // Resolve relative font-weight keywords (bolder/lighter) against the parent's
    // computed weight (CSS Fonts §2.2.1 bucketed mapping). Store the resolved absolute
    // number so it propagates correctly to descendants down the inheritance chain.
    let weightNumber (v: Value option) =
        match v with
        | Some (Keyword "bold") -> 700
        | Some (Keyword "normal") -> 400
        | Some (Length (w, _)) -> int w
        | Some (Keyword s) -> (match System.Int32.TryParse s with | true, n -> n | _ -> 400)
        | _ -> 400
    match Map.tryFind "font-weight" style with
    | Some (Keyword "bolder") ->
        let pw = weightNumber (Map.tryFind "font-weight" parentStyle)
        let r = if pw < 400 then 400 elif pw < 600 then 700 else 900
        style <- Map.add "font-weight" (Length (float r, "")) style
    | Some (Keyword "lighter") ->
        let pw = weightNumber (Map.tryFind "font-weight" parentStyle)
        let r = if pw < 600 then 100 elif pw < 800 then 400 else 700
        style <- Map.add "font-weight" (Length (float r, "")) style
    | _ -> ()

    style

/// Apply inheritance and initial values
let computeStyleWithRegistrations ctx registrations cascaded parentStyle tagName elem =
    computeStyleFromLayer ctx registrations cascaded parentStyle (inheritedLayerOf registrations parentStyle) tagName elem

let computeStyle (cascaded: Map<string, Value>) (parentStyle: Map<string, Value>) (tagName: string) (elem: Element option) : Map<string, Value> =
    computeStyleWithRegistrations Units.Context.defaults Map.empty cascaded parentStyle tagName elem

/// A value with var() substituted (keywords as the custom property wrote them).
let resolveVar (computed: Map<string, Value>) (v: Value) : Value =
    tryResolveValue id None computed v |> Option.defaultValue (Keyword "unset")

/// A property's value with var() substituted and its keywords normalized for the property.
let resolveVarFor (property: string) (computed: Map<string, Value>) (v: Value) : Value =
    tryResolveValue (CssParser.normalizeComponents property) None computed v |> Option.defaultValue (Keyword "unset")

/// Properties whose computed value is a length, so a unitless 0 serializes as 0px.
let private isZeroLengthProperty (name: string) =
    match name with
    | "border-top-width" | "border-right-width" | "border-bottom-width" | "border-left-width"
    | "outline-width" | "outline-offset" | "column-rule-width"
    | "padding-top" | "padding-right" | "padding-bottom" | "padding-left"
    | "margin-top" | "margin-right" | "margin-bottom" | "margin-left"
    | "letter-spacing" | "word-spacing" | "text-indent" -> true
    | _ -> false

let computedValueText (computed: Map<string, Value>) (name: string) =
    match Map.tryFind name computed with
    | Some value when name.StartsWith("--") ->
        // A custom property's value with its var()s substituted (light-dark() stays).
        let tokens = customPropertyTokens value
        if not (CssParser.hasSubstitution tokens) then valueToString value
        else
            match substituteTokens computed (Set.singleton name) None tokens with
            | Some tokens -> (CssParser.serializeComponentValues tokens).Trim()
            | None -> ""
    | Some ((WithUrlBase _ | Unresolved _) as value) -> resolveVarFor name computed value |> valueToString
    | Some value ->
        let text = valueToString value
        // CSSOM serializes the transparent color as rgba(0, 0, 0, 0).
        if text = "transparent" && name.EndsWith("color") then "rgba(0, 0, 0, 0)"
        // A computed length is absolute: `border: 0` gives 0px, not the unitless 0.
        elif text = "0" && isZeroLengthProperty name then "0px"
        else text
    | None -> ""

/// Parse a single grid track size token (e.g. "1fr", "100px", "auto", "50%")
let rec private parseGridTrack (t: string) : Style.GridTrackSize =
    let t = t.Trim()
    if t = "auto" then Style.GridAuto
    elif t = "min-content" then Style.GridMinContent
    elif t = "max-content" then Style.GridMaxContent
    elif t.StartsWith("minmax(") && t.EndsWith(")") then
        let inner = t.Substring(7, t.Length - 8)
        let commaIdx = inner.IndexOf(',')
        if commaIdx > 0 then
            let minStr = inner.Substring(0, commaIdx).Trim()
            let maxStr = inner.Substring(commaIdx + 1).Trim()
            Style.GridMinMax(parseGridTrack minStr, parseGridTrack maxStr)
        else Style.GridAuto
    elif t.EndsWith("fr") then
        match System.Double.TryParse(t.Substring(0, t.Length - 2)) with
        | (true, v) -> Style.GridFr v
        | _ -> Style.GridAuto
    elif t.EndsWith("px") then
        match System.Double.TryParse(t.Substring(0, t.Length - 2)) with
        | (true, v) -> Style.GridPx v
        | _ -> Style.GridAuto
    elif t.EndsWith("%") then
        match System.Double.TryParse(t.Substring(0, t.Length - 1)) with
        | (true, v) -> Style.GridPercent v
        | _ -> Style.GridAuto
    else
        // Unitless zero is a fixed length, including inside minmax() and repeat().
        // An auto minimum would reserve room for the item's unbreakable content.
        match System.Double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | true, 0.0 -> Style.GridPx 0.0
        | _ -> Style.GridAuto

let private gridWhitespace c =
    c = ' ' || c = '\t' || c = '\n' || c = '\r' || c = '\u000C'

let private gridTrackTokenEnd (s: string) start stop =
    let mutable i = start
    let mutable depth = 0
    while i < stop && (depth > 0 || (not (gridWhitespace s.[i]) && s.[i] <> '[')) do
        if s.[i] = '(' then depth <- depth + 1
        elif s.[i] = ')' then depth <- depth - 1
        i <- i + 1
    i

/// Parse the normalized list inside a repeat(), respecting functions in track sizes.
let private parseTrackTokens (s: string) : Style.GridTrackSize list =
    let result = ResizeArray<Style.GridTrackSize>()
    let mutable i = 0
    while i < s.Length do
        if gridWhitespace s.[i] then i <- i + 1
        else
            let stop = gridTrackTokenEnd s i s.Length
            result.Add(parseGridTrack (s.Substring(i, stop - i)))
            i <- stop
    result |> Seq.toList

/// Parse grid track list, handling repeat() function and space-separated values
/// e.g. "repeat(3, 1fr)" → [GridFr 1; GridFr 1; GridFr 1]
///      "220px 1fr" → [GridPx 220; GridFr 1]
///      "repeat(auto-fill, minmax(260px, 1fr))" → [GridAutoFill [GridMinMax(GridPx 260, GridFr 1)]]
/// A track list as the track parser reads it: named lines ([full-start content-start]) dropped,
/// and lengths in other units (rem, em, vw, ...) turned into px. MDN's
/// [full-start sidebar-start] minmax(15rem,1fr) [sidebar-end] 2rem ... was read as twelve auto
/// tracks, which put its article in a third column off the page.
let private normalizeGridTrackText (ctx: Units.Context) (s: string) : string =
    let sb = System.Text.StringBuilder()
    let mutable i = 0
    let isDigit (c: char) = c >= '0' && c <= '9'
    let isLetter (c: char) = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
    let mathStart (j: int) =
        // calc( / min( / max( / clamp( at j, not minmax( (a track function, kept).
        let rest = s.Substring(j)
        let atWordStart = j = 0 || not (isLetter s.[j - 1] || s.[j - 1] = '-')
        atWordStart
        && (rest.StartsWith("calc(") || rest.StartsWith("min(") || rest.StartsWith("max(") || rest.StartsWith("clamp("))
    while i < s.Length do
        let c = s.[i]
        if mathStart i then
            // A math function as a whole track size (MDN: max(1rem, calc(50vw - 720px + 1rem))): its
            // value in px, or kept as written when it does not resolve (a percentage).
            let openParen = s.IndexOf('(', i)
            let mutable depth = 1
            let mutable j = openParen + 1
            while j < s.Length && depth > 0 do
                if s.[j] = '(' then depth <- depth + 1
                elif s.[j] = ')' then depth <- depth - 1
                j <- j + 1
            let text = s.Substring(i, j - i)
            match Units.resolve { ctx with ContainingWidth = None } (CssParser.parseValue text) with
            | Some px -> sb.Append(px.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("px") |> ignore
            | None -> sb.Append(text) |> ignore
            i <- j
        elif c = '[' then
            // A named-line group: skip to its ']'.
            while i < s.Length && s.[i] <> ']' do i <- i + 1
            i <- i + 1
            sb.Append(' ') |> ignore
        elif (isDigit c || (c = '.' && i + 1 < s.Length && isDigit s.[i + 1]))
             && (i = 0 || not (isLetter s.[i - 1] || isDigit s.[i - 1] || s.[i - 1] = '-' || s.[i - 1] = '.')) then
            let start = i
            while i < s.Length && (isDigit s.[i] || s.[i] = '.') do i <- i + 1
            let numText = s.Substring(start, i - start)
            let unitStart = i
            while i < s.Length && isLetter s.[i] do i <- i + 1
            let unit = s.Substring(unitStart, i - unitStart).ToLowerInvariant()
            let converted =
                match unit with
                | "" | "px" | "fr" -> None
                | _ ->
                    match System.Double.TryParse(numText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
                    | (true, v) -> Units.resolve { ctx with ContainingWidth = None } (Length (v, unit))
                    | _ -> None
            match converted with
            | Some px -> sb.Append(px.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("px") |> ignore
            | None -> sb.Append(s.Substring(start, i - start)) |> ignore
        else
            sb.Append(c) |> ignore
            i <- i + 1
    sb.ToString().Trim()

/// First occurrence of each named line. An integer repeat contributes every
/// copy's tracks, but no copy can introduce a name absent from its first copy.
let private gridLineNames (s: string) : Map<string, int> =
    let mutable names = Map.empty
    let mutable line = 1
    let mutable knownLine = true
    let rec scan first stop =
        let mutable i = first
        while i < stop && knownLine do
            if gridWhitespace s.[i] then
                i <- i + 1
            elif s.[i] = '[' then
                let close = s.IndexOf(']', i + 1)
                if close < 0 || close >= stop then
                    i <- stop
                else
                    i <- i + 1
                    while i < close do
                        if gridWhitespace s.[i] then i <- i + 1
                        else
                            let start = i
                            while i < close && not (gridWhitespace s.[i]) do i <- i + 1
                            let name = s.Substring(start, i - start)
                            if not (Map.containsKey name names) then names <- Map.add name line names
                    i <- close + 1
            else
                let start = i
                i <- gridTrackTokenEnd s start stop
                if i - start >= 8 && s.Substring(start, 7) = "repeat(" then
                    let countStart = start + 7
                    let comma = s.IndexOf(',', countStart)
                    if comma < 0 || comma >= i - 1 then knownLine <- false
                    else
                        match System.Int32.TryParse(s.Substring(countStart, comma - countStart).Trim()) with
                        | (true, count) when count > 0 ->
                            let firstLine = line
                            scan (comma + 1) (i - 1)
                            line <- firstLine + (line - firstLine) * count
                        // Auto-repeat line numbers depend on the used track count.
                        | _ -> knownLine <- false
                else
                    line <- line + 1
    scan 0 s.Length
    names

/// A single grid placement name supplies both edges, e.g. grid-column:
/// content resolves against content-start / content-end.
let private gridPlacementNames (s: string) : string option * string option =
    let isName (p: string) =
        let p = p.Trim()
        p.Length > 0 && not (p.StartsWith("span")) && p <> "auto"
        && not (System.Char.IsDigit p.[0]) && not (p.StartsWith("-") && p.Length > 1 && System.Char.IsDigit p.[1])
    let parts = s.Split('/') |> Array.map (fun p -> p.Trim())
    match parts with
    | [| one |] when isName one -> (Some one, Some one)
    | [| a; b |] -> ((if isName a then Some a else None), (if isName b then Some b else None))
    | _ -> (None, None)

let private parseGridTrackList (s: string) : Style.GridTrackSize list =
    let result = ResizeArray<Style.GridTrackSize>()
    let mutable i = 0
    while i < s.Length do
        if gridWhitespace s.[i] then i <- i + 1
        else
            let stop = gridTrackTokenEnd s i s.Length
            if stop - i >= 8 && s.Substring(i, 7) = "repeat(" then
                let repeatStart = i + 7
                let comma = s.IndexOf(',', repeatStart)
                if comma >= 0 && comma < stop - 1 then
                    let count = s.Substring(repeatStart, comma - repeatStart).Trim()
                    let tracks = parseTrackTokens (s.Substring(comma + 1, stop - comma - 2))
                    match count with
                    | "auto-fill" -> result.Add(Style.GridAutoFill tracks)
                    | "auto-fit" -> result.Add(Style.GridAutoFit tracks)
                    | _ ->
                        match System.Int32.TryParse count with
                        | (true, n) ->
                            for _ in 1 .. n do
                                for track in tracks do result.Add(track)
                        | _ -> ()
            else
                result.Add(parseGridTrack (s.Substring(i, stop - i)))
            i <- stop
    result |> Seq.toList

/// Parse `animation-timeline`: auto | none | scroll([scroller] [axis]) | view([axis] [inset]) | <name>
let private parseAnimationTimeline (raw: string) : Style.AnimationTimeline =
    let s = raw.Trim().ToLowerInvariant()
    let parseAxis (toks: string list) =
        toks |> List.tryPick (function
            | "block" -> Some Style.AxisBlock
            | "inline" -> Some Style.AxisInline
            | "x" -> Some Style.AxisX
            | "y" -> Some Style.AxisY
            | _ -> None)
        |> Option.defaultValue Style.AxisBlock
    if s = "auto" then Style.TimelineAuto
    elif s = "none" then Style.TimelineNone
    elif s.StartsWith("scroll(") && s.EndsWith(")") then
        let toks = s.Substring(7, s.Length - 8).Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries) |> Array.toList
        let scroller =
            toks |> List.tryPick (function
                | "root" -> Some Style.ScrollerRoot
                | "nearest" -> Some Style.ScrollerNearest
                | "self" -> Some Style.ScrollerSelf
                | _ -> None)
            |> Option.defaultValue Style.ScrollerNearest
        Style.TimelineScroll(scroller, parseAxis toks)
    elif s.StartsWith("view(") && s.EndsWith(")") then
        let toks = s.Substring(5, s.Length - 6).Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries) |> Array.toList
        Style.TimelineView(parseAxis toks)
    elif s.Length > 0 then Style.TimelineNamed (raw.Trim())
    else Style.TimelineAuto

/// Parse one animation-range endpoint (a length, percentage, or normal).
let private parseRangeBound (tok: string) : Style.RangeBound =
    let t = tok.Trim().ToLowerInvariant()
    if t = "normal" || t = "" then Style.RangeNormal
    elif t.EndsWith("%") then
        match System.Double.TryParse(t.Substring(0, t.Length - 1)) with
        | (true, v) -> Style.RangePercent v | _ -> Style.RangeNormal
    elif t.EndsWith("px") then
        match System.Double.TryParse(t.Substring(0, t.Length - 2)) with
        | (true, v) -> Style.RangeLengthPx v | _ -> Style.RangeNormal
    else
        match System.Double.TryParse(t) with
        | (true, v) -> Style.RangeLengthPx v | _ -> Style.RangeNormal

/// Parse `animation-range: <start> [<end>]`. Named-range keywords (entry/exit/…)
/// are dropped, keeping the length/percentage parts (best-effort).
let private parseAnimationRange (raw: string) : Style.RangeBound * Style.RangeBound =
    let isNamed (t: string) = List.contains t ["cover";"contain";"entry";"exit";"entry-crossing";"exit-crossing"]
    let bounds =
        raw.Trim().Split([|' '|], System.StringSplitOptions.RemoveEmptyEntries)
        |> Array.filter (fun t -> not (isNamed (t.ToLowerInvariant())))
        |> Array.toList
    match bounds with
    | [] -> (Style.RangeNormal, Style.RangeNormal)
    | [a] -> (parseRangeBound a, Style.RangeNormal)
    | a :: b :: _ -> (parseRangeBound a, parseRangeBound b)

let private extractAllUrls = CssScan.urlArguments

let private splitTopLevelCommas (s: string) =
    let parts = ResizeArray<string>()
    let sb = System.Text.StringBuilder()
    let mutable depth = 0
    for ch in s do
        match ch with
        | '(' -> depth <- depth + 1; sb.Append(ch) |> ignore
        | ')' -> depth <- depth - 1; sb.Append(ch) |> ignore
        | ',' when depth = 0 -> parts.Add(sb.ToString()); sb.Clear() |> ignore
        | _ -> sb.Append(ch) |> ignore
    if sb.Length > 0 then parts.Add(sb.ToString())
    parts |> Seq.toList

/// Parse "50px", "10em", "100%", etc. into Length (value, unit); a bare number is px.
let private parseLengthString (s: string) : Value option =
    let s = s.Trim()
    if s = "0" then Some (Length (0.0, "px"))
    else
        // Extract numeric part and unit
        let mutable i = 0
        while i < s.Length && (System.Char.IsDigit(s.[i]) || s.[i] = '.' || s.[i] = '-') do
            i <- i + 1
        if i > 0 && i < s.Length then
            match System.Double.TryParse(s.Substring(0, i)) with
            | (true, v) -> Some (Length (v, s.Substring(i)))
            | _ -> None
        elif i > 0 && i = s.Length then
            // Just a number, assume px
            match System.Double.TryParse(s) with
            | (true, v) -> Some (Length (v, "px"))
            | _ -> None
        else
            None

/// An element's font-size in px. `ctx.FontSize` is the parent's: em, % and larger / smaller in
/// font-size are relative to it (CSS Fonts 4 §2.5).
let private resolveFontSizePx (ctx: Units.Context) (value: Value option) : float =
    match value with
    | Some (Keyword "larger") -> ctx.FontSize * 1.2
    | Some (Keyword "smaller") -> ctx.FontSize / 1.2
    | Some (Keyword s) ->
        match s.ToLowerInvariant() with
        | "xx-small" -> 9.0
        | "x-small" -> 10.0
        | "small" -> 13.0
        | "medium" -> 16.0
        | "large" -> 18.0
        | "x-large" -> 24.0
        | "xx-large" -> 32.0
        | "xxx-large" -> 48.0
        | _ ->
            let v = parseLengthString s |> Option.defaultValue (Keyword s)
            Units.resolveWithPercentageBase (Some ctx.FontSize) ctx v
            |> Option.defaultValue ctx.FontSize |> max 0.0
    | Some (Length (v, "")) when v <> 0.0 && ctx.QuirksMode = 0 ->
        ctx.FontSize
    | Some v ->
        Units.resolveWithPercentageBase (Some ctx.FontSize) ctx v
        |> Option.defaultValue ctx.FontSize |> max 0.0
    | None -> ctx.FontSize

let private gridTemplateTracks (ctx: Units.Context) fontSize parseLength value =
    match value with
    | Some (Keyword s) when s.Trim() <> "subgrid" ->
        let tracks = parseGridTrackList (normalizeGridTrackText { ctx with FontSize = fontSize } s)
        if tracks.IsEmpty then None else Some tracks
    | Some (Length (v, "%")) -> Some [Style.GridPercent v]
    | Some v -> parseLength v |> Option.map (fun px -> [Style.GridPx px])
    | None -> None

let private gridTemplateLineNames value =
    match value with
    | Some (Keyword s) when s.Contains("[") -> gridLineNames s
    | _ -> Map.empty

let private gridPlacementLineNames value =
    match value with
    | Some (Keyword s) -> gridPlacementNames s
    | _ -> None, None

let private isSubgrid value =
    match value with
    | Some (Keyword s) -> s.Trim() = "subgrid"
    | _ -> false

let private gridAutoFlowValue value =
    match value with
    | Some (Keyword s) ->
        match splitTopLevelWhitespace s with
        | ["row"] -> Some Style.GridRow
        | ["column"] -> Some Style.GridColumn
        | ["dense"] | ["row"; "dense"] | ["dense"; "row"] -> Some Style.GridRowDense
        | ["column"; "dense"] | ["dense"; "column"] -> Some Style.GridColumnDense
        | _ -> None
    | _ -> None

let private gridAutoTrack parseLength value =
    match value with
    | Some (Keyword "auto") -> Some Style.GridAuto
    | Some (Keyword s) when s.EndsWith("px") ->
        match System.Double.TryParse(s.Substring(0, s.Length - 2)) with
        | (true, v) -> Some (Style.GridPx v)
        | _ -> None
    | Some (Length (v, "%")) -> Some (Style.GridPercent v)
    | Some v -> parseLength v |> Option.map Style.GridPx
    | None -> None

let private parseGridPlacement value =
    let parseNumber (s: string) =
        match System.Int32.TryParse(s) with
        | (true, n) -> Some n
        | _ -> None
    let parseLine (s: string) =
        if s.StartsWith("span") then None, parseNumber (s.Substring(4).Trim())
        else parseNumber s, None
    match value with
    | Some (Keyword s) ->
        let slash = s.IndexOf('/')
        if slash < 0 then
            let start, span = parseLine s
            if start.IsNone && span.IsNone then None
            else Some { Style.GridPlacement.Start = start; End = None; Span = span }
        elif s.IndexOf('/', slash + 1) >= 0 then None
        else
            let start, startSpan = parseLine (s.Substring(0, slash).Trim())
            let finish, endSpan = parseLine (s.Substring(slash + 1).Trim())
            Some { Style.GridPlacement.Start = start; End = finish; Span = endSpan |> Option.orElse startSpan }
    // A standalone CSS number arrives as a unitless Length, unlike the
    // compound keyword form containing a slash, name, or span.
    | Some (Length (n, "")) when n <> 0.0 && n >= float System.Int32.MinValue && n <= float System.Int32.MaxValue && floor n = n ->
        Some { Style.GridPlacement.Start = Some (int n); End = None; Span = None }
    | _ -> None

let private gridTemplateAreasValue value =
    match value with
    | Some (Keyword text) when text <> "none" ->
        match parseGridTemplateAreas (CssParser.tokenize text) with
        | Some bounds when not (Map.isEmpty bounds) ->
            Some (bounds |> Map.map (fun _ (rs, cs, re, ce, _) -> rs, cs, re, ce))
        | _ -> None
    | _ -> None

let private gridAreaValue value =
    match value with
    | Some (Keyword s) when s <> "auto" && s <> "none" -> Some s
    | _ -> None

let private contentValue value =
    // CSS Content Level 3: strip trailing `/ <alt-text>` outside quotes and parens
    // (e.g. `var(--fa)/""` or `attr(data-x)/""`) before parsing the content item.
    let stripContentAltText (s: string) : string =
        let mutable inQuote = '\000'
        let mutable parenDepth = 0
        let mutable cutAt = -1
        let mutable i = 0
        while i < s.Length && cutAt < 0 do
            let ch = s.[i]
            if inQuote <> '\000' then
                if ch = '\\' then
                    i <- i + 1
                elif ch = inQuote then
                    inQuote <- '\000'
            else
                match ch with
                | '(' -> parenDepth <- parenDepth + 1
                | ')' -> parenDepth <- max 0 (parenDepth - 1)
                | '"' | '\'' -> inQuote <- ch
                | '/' when parenDepth = 0 && i > 0 -> cutAt <- i
                | _ -> ()
            i <- i + 1
        if cutAt >= 0 then s.Substring(0, cutAt).Trim() else s

    let parseContentPart (s: string) : Style.ContentValue option =
        let s = stripContentAltText (s.Trim())
        match s with
        | "none" -> Some Style.ContentNone
        | "normal" -> Some Style.ContentNormal
        | "open-quote" -> Some Style.ContentOpenQuote
        | "close-quote" -> Some Style.ContentCloseQuote
        | "unset" | "initial" | "inherit" | "revert" | "revert-layer" -> None
        | _ when s.Length >= 2 && s.StartsWith("\"") && s.EndsWith("\"") ->
            Some (Style.ContentString (s.Substring(1, s.Length - 2)))
        | _ when s.Length >= 2 && s.StartsWith("'") && s.EndsWith("'") ->
            Some (Style.ContentString (s.Substring(1, s.Length - 2)))
        | _ when s.StartsWith("attr(") && s.EndsWith(")") ->
            let attrName = s.Substring(5, s.Length - 6).Trim()
            Some (Style.ContentAttr attrName)
        | _ when s.StartsWith("counter(") && s.EndsWith(")") ->
            let counterName = s.Substring(8, s.Length - 9).Trim()
            Some (Style.ContentCounter counterName)
        | _ when s.StartsWith("url(") && s.EndsWith(")") ->
            let inner = s.Substring(4, s.Length - 5).Trim()
            let url =
                if inner.StartsWith("\"") && inner.EndsWith("\"") then
                    inner.Substring(1, inner.Length - 2)
                elif inner.StartsWith("'") && inner.EndsWith("'") then
                    inner.Substring(1, inner.Length - 2)
                else inner
            Some (Style.ContentUrl url)
        | "" -> None
        | _ ->
            // The parser strips quotes from strings, so any remaining nonempty value is text.
            Some (Style.ContentString s)

    match value with
    | Some (Keyword s) -> parseContentPart s
    | _ -> None

let private animationValue (get: string -> Value option) : Style.Animation list option =
    let parseDuration value =
        match value with
        | Some (Keyword s) when s.EndsWith("ms") ->
            match System.Double.TryParse(s.Substring(0, s.Length - 2)) with
            | (true, v) -> v
            | _ -> 0.0
        | Some (Keyword s) when s.EndsWith("s") ->
            match System.Double.TryParse(s.Substring(0, s.Length - 1)) with
            | (true, v) -> v * 1000.0
            | _ -> 0.0
        | _ -> 0.0

    match get "animation-name" with
    | Some (Keyword name) when name <> "none" ->
        let duration = parseDuration (get "animation-duration")
        let timing =
            match get "animation-timing-function" with
            | Some (Keyword "linear") -> Style.Linear
            | Some (Keyword "ease") -> Style.Ease
            | Some (Keyword "ease-in") -> Style.EaseIn
            | Some (Keyword "ease-out") -> Style.EaseOut
            | Some (Keyword "ease-in-out") -> Style.EaseInOut
            | _ -> Style.Ease
        let delay = parseDuration (get "animation-delay")
        let iterationCount =
            match get "animation-iteration-count" with
            | Some (Keyword "infinite") -> None
            | Some (Length (n, _)) -> Some n
            | Some (Keyword s) ->
                match System.Double.TryParse(s) with
                | (true, n) -> Some n
                | _ -> Some 1.0
            | _ -> Some 1.0
        let direction =
            match get "animation-direction" with
            | Some (Keyword "reverse") -> Style.AnimationReverse
            | Some (Keyword "alternate") -> Style.AnimationAlternate
            | Some (Keyword "alternate-reverse") -> Style.AnimationAlternateReverse
            | _ -> Style.AnimationNormal
        let fillMode =
            match get "animation-fill-mode" with
            | Some (Keyword "forwards") -> Style.AnimationForwards
            | Some (Keyword "backwards") -> Style.AnimationBackwards
            | Some (Keyword "both") -> Style.AnimationBoth
            | _ -> Style.AnimationNone
        let playState =
            match get "animation-play-state" with
            | Some (Keyword "paused") -> Style.AnimationPaused
            | _ -> Style.AnimationRunning
        let timeline =
            match get "animation-timeline" with
            | Some (Keyword kw) -> parseAnimationTimeline kw
            | _ -> Style.TimelineAuto
        let rangeStart, rangeEnd =
            match get "animation-range" with
            | Some (Keyword kw) -> parseAnimationRange kw
            | _ -> Style.RangeNormal, Style.RangeNormal

        Some [{
            Name = name
            Duration = duration
            Timing = timing
            Delay = delay
            IterationCount = iterationCount
            Direction = direction
            FillMode = fillMode
            PlayState = playState
            Timeline = timeline
            RangeStart = rangeStart
            RangeEnd = rangeEnd
        }]
    | _ -> None

/// Convert CSS Value to Style properties with unit resolution
let valueToStyle (ctx: Units.Context) (computed: Map<string, Value>) : Style.Style =
    let get (key: string) : Value option =
        match Map.tryFind key computed with
        | Some ((WithUrlBase _ | Unresolved _) as v) -> Some (resolveVarFor key computed v)
        | Some v -> Some v
        | None -> None

    let ctx =
        match ctx.PositionedContainingSize, get "position" with
        | ValueSome (width, height), Some (Keyword "absolute") ->
            { ctx with ContainingWidth = width; ContainingHeight = height }
        | _ -> ctx

    let parseLengthFromString (s: string) : Value option = parseLengthString s

    // Compute element's own font-size first (em in font-size is relative to PARENT)
    let fontSize = resolveFontSizePx ctx (get "font-size")

    let lineHeight =
        // line-height: unitless values are multipliers, values with units are pixels
        match get "line-height" with
        | Some (Keyword "normal") | None -> None
        | Some (Length (v, "")) -> Some v  // Unitless: it IS the multiplier
        | Some (Length (v, "%")) -> Some (v / 100.0)  // Percentage of font-size
        | Some value ->
            // Has units (px, em, pt, lh, etc.) - resolve to pixels, convert to multiplier.
            // `lh` inside line-height itself resolves against the inherited/current context
            // to avoid a self-referential computed value.
            let resolved =
                match value with
                | Keyword s -> parseLengthFromString s |> Option.defaultValue value
                | other -> other
            match Units.resolveWithPercentageBase (Some fontSize) { ctx with FontSize = fontSize } resolved with
            | Some px when fontSize > 0.0 -> Some (px / fontSize)
            | _ -> None

    let lineHeightPx =
        fontSize * (lineHeight |> Option.defaultValue 1.15)

    // For all other properties, em/cap/ic/lh units are relative to the element's
    // own computed font-size/line-height.
    let selfCtx = { ctx with FontSize = fontSize; LineHeight = lineHeightPx }

    let parseLength value =
        // Convert Keyword strings to proper Length values first
        let value = match value with
                    | Keyword s -> parseLengthFromString s |> Option.defaultValue value
                    | other -> other
        Units.resolve selfCtx value

    // For height/min-height/max-height: percentages resolve against containing block height
    let parseHeightLength value =
        let value = match value with
                    | Keyword s -> parseLengthFromString s |> Option.defaultValue value
                    | other -> other
        match selfCtx.ContainingHeight with
        | Some ch ->
            // Use containing height for percentage resolution
            Units.resolveWithPercentageBase (Some ch) selfCtx value
        | None ->
            // No containing height — only resolve non-percentage values
            match value with
            | Length (_, "%") -> None  // Can't resolve % height without containing height
            | Calc _ -> Units.resolveWithPercentageBase None selfCtx value
            | _ -> Units.resolve selfCtx value

    let parseOverflowClipMargin value =
        let parseBox token =
            match token with
            | "border-box" -> Some Style.ClipBorderBox
            | "padding-box" -> Some Style.ClipPaddingBox
            | "content-box" -> Some Style.ClipContentBox
            | _ -> None
        let parseLen token =
            parseLengthFromString token
            |> Option.bind (Units.resolve selfCtx)
            |> Option.bind (fun px -> if px >= 0.0 then Some px else None)

        let tokens =
            match value with
            | Keyword s -> s.Split([| ' '; '\t'; '\r'; '\n' |], System.StringSplitOptions.RemoveEmptyEntries) |> Array.toList
            | Length _ -> [valueToString value]
            | _ -> []

        let mutable visualBox = None
        let mutable length = None
        let mutable valid = not tokens.IsEmpty
        for token in tokens do
            match parseBox token, parseLen token with
            | Some box, _ when visualBox.IsNone -> visualBox <- Some box
            | None, Some px when length.IsNone -> length <- Some px
            | _ -> valid <- false

        if valid then Some (visualBox |> Option.defaultValue Style.ClipPaddingBox, length |> Option.defaultValue 0.0)
        else None

    let parseHexColor (hex: string) : DrawOp.Color option =
        let hex = hex.TrimStart('#')
        try
            match hex.Length with
            | 3 ->
                // #RGB -> #RRGGBB
                let r = System.Convert.ToByte(hex.Substring(0, 1) + hex.Substring(0, 1), 16)
                let g = System.Convert.ToByte(hex.Substring(1, 1) + hex.Substring(1, 1), 16)
                let b = System.Convert.ToByte(hex.Substring(2, 1) + hex.Substring(2, 1), 16)
                Some (DrawOp.Color.rgb r g b)
            | 4 ->
                // #RGBA -> #RRGGBBAA
                let r = System.Convert.ToByte(hex.Substring(0, 1) + hex.Substring(0, 1), 16)
                let g = System.Convert.ToByte(hex.Substring(1, 1) + hex.Substring(1, 1), 16)
                let b = System.Convert.ToByte(hex.Substring(2, 1) + hex.Substring(2, 1), 16)
                let a = System.Convert.ToByte(hex.Substring(3, 1) + hex.Substring(3, 1), 16)
                Some (DrawOp.Color.rgba r g b a)
            | 6 ->
                // #RRGGBB
                let r = System.Convert.ToByte(hex.Substring(0, 2), 16)
                let g = System.Convert.ToByte(hex.Substring(2, 2), 16)
                let b = System.Convert.ToByte(hex.Substring(4, 2), 16)
                Some (DrawOp.Color.rgb r g b)
            | 8 ->
                // #RRGGBBAA
                let r = System.Convert.ToByte(hex.Substring(0, 2), 16)
                let g = System.Convert.ToByte(hex.Substring(2, 2), 16)
                let b = System.Convert.ToByte(hex.Substring(4, 2), 16)
                let a = System.Convert.ToByte(hex.Substring(6, 2), 16)
                Some (DrawOp.Color.rgba r g b a)
            | _ -> None
        with
        | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
        | _ -> None

    let parseColor = function
        | Color (r, g, b, a) ->
            if a = 0uy then None  // Fully transparent
            else Some (DrawOp.Color.rgba r g b a)
        | Keyword kw ->
            if kw = "transparent" then None
            elif kw.StartsWith("#") then
                parseHexColor kw |> Option.bind (fun c -> if c.A = 0uy then None else Some c)
            else
                // Check named colors
                match Map.tryFind kw CssParser.namedColors with
                | Some (r, g, b, a) ->
                    if a = 0uy then None
                    else Some (DrawOp.Color.rgba r g b a)
                | None -> None
        | _ -> None

    // Parse color with currentColor support (resolves to the text color)
    let parseColorWithCurrent (textColor: DrawOp.Color) (value: Value) =
        match value with
        | CurrentColor -> Some textColor
        | Keyword s when s.Equals("currentcolor", System.StringComparison.OrdinalIgnoreCase) -> Some textColor
        | other -> parseColor other

    let display =
        match get "display" with
        | Some (Keyword "none") -> DisplayNone
        | Some (Keyword "block") -> Block
        | Some (Keyword "inline") -> Inline
        | Some (Keyword "inline-block") -> InlineBlock
        | Some (Keyword "flex") -> Flex
        | Some (Keyword "inline-flex") -> InlineFlex
        | Some (Keyword "grid") -> Grid
        | Some (Keyword "inline-grid") -> InlineGrid
        | Some (Keyword "flow-root") -> FlowRoot
        | Some (Keyword "table") -> Table
        | Some (Keyword "inline-table") -> InlineTable
        | Some (Keyword "table-row") -> TableRow
        | Some (Keyword "table-cell") -> TableCell
        | Some (Keyword "table-row-group")
        | Some (Keyword "table-header-group")
        | Some (Keyword "table-footer-group") -> TableRowGroup
        | Some (Keyword "table-column") -> TableColumn
        | Some (Keyword "table-column-group") -> TableColumnGroup
        | Some (Keyword "table-caption") -> TableCaption
        | Some (Keyword "list-item") -> ListItem
        | Some (Keyword "run-in") -> RunIn
        | Some (Keyword "contents") -> Contents
        // Two-value display syntax (<outside> <inside>), CSS Display 3 §2.
        | Some (Keyword "block flow") -> Block
        | Some (Keyword "inline flow") -> Inline
        | Some (Keyword "block flow-root") -> FlowRoot
        | Some (Keyword "inline flow-root") -> InlineBlock
        | Some (Keyword "block flex") -> Flex
        | Some (Keyword "inline flex") -> InlineFlex
        | Some (Keyword "block grid") -> Grid
        | Some (Keyword "inline grid") -> InlineGrid
        | Some (Keyword "block table") -> Table
        | Some (Keyword "inline table") -> InlineTable
        | _ -> Block

    // CSS Display §2.7 blockification: a floated or absolutely/fixed-positioned box has its
    // computed display blockified (inline-level → block-level), so e.g. `span{float:left}` or
    // an abspos inline becomes a block-level container. (The flex/grid-item case needs the
    // parent's display and is handled at layout time.)
    let display =
        let isFloated = match get "float" with Some (Keyword ("left" | "right")) -> true | _ -> false
        let isOutOfFlow = match get "position" with Some (Keyword ("absolute" | "fixed")) -> true | _ -> false
        if isFloated || isOutOfFlow then
            match display with
            | Inline | InlineBlock -> Block
            | InlineFlex -> Flex
            | InlineGrid -> Grid
            | InlineTable -> Table
            | RunIn -> Block
            | Contents -> Contents
            | other -> other
        else display

    let sideLengths shorthand top right bottom left : BoxModel.Sides<float> =
        let t = top |> Option.bind parseLength
        let r = right |> Option.bind parseLength
        let b = bottom |> Option.bind parseLength
        let l = left |> Option.bind parseLength
        let fallback =
            if t.IsSome && r.IsSome && b.IsSome && l.IsSome then 0.
            else get shorthand |> Option.bind parseLength |> Option.defaultValue 0.
        { Top = Option.defaultValue fallback t; Right = Option.defaultValue fallback r
          Bottom = Option.defaultValue fallback b; Left = Option.defaultValue fallback l }
    let padding = sideLengths "padding" (get "padding-top") (get "padding-right") (get "padding-bottom") (get "padding-left")
    let mt, mr, mb, ml = get "margin-top", get "margin-right", get "margin-bottom", get "margin-left"
    let isAutoMargin = function Some (Keyword "auto") -> true | _ -> false
    let marginLeftAuto = isAutoMargin ml
    let marginRightAuto = isAutoMargin mr
    let marginTopAuto = isAutoMargin mt
    let marginBottomAuto = isAutoMargin mb
    // An auto side is 0 here (layout resolves it through the *Auto flags), not "unset": the
    // fallback to the margin shorthand would bring back an overridden value (body{margin:0 auto}
    // keeping the UA's 8px).
    let zeroIfAuto v = if isAutoMargin v then Some (Length (0.0, "px")) else v
    let margin = sideLengths "margin" (zeroIfAuto mt) (zeroIfAuto mr) (zeroIfAuto mb) (zeroIfAuto ml)

    // Parse per-side borders
    let parseBorderStyle value =
        match value with
        | Some (Keyword "solid") -> BoxModel.Solid
        | Some (Keyword "dashed") -> BoxModel.Dashed
        | Some (Keyword "dotted") -> BoxModel.Dotted
        | Some (Keyword "double") -> BoxModel.Double
        | Some (Keyword "groove") -> BoxModel.Groove
        | Some (Keyword "ridge") -> BoxModel.Ridge
        | Some (Keyword "inset") -> BoxModel.Inset
        | Some (Keyword "outset") -> BoxModel.Outset
        | Some (Keyword "hidden") -> BoxModel.Hidden
        | _ -> BoxModel.NoBorder

    // Border-width keyword (thin/medium/thick) or length.
    let parseBorderWidth value =
        match value with
        | Some (Keyword "thin") -> Some 1.0
        | Some (Keyword "medium") -> Some 3.0
        | Some (Keyword "thick") -> Some 5.0
        | Some v -> parseLength v
        | None -> None

    // Compute text color first (needed for currentColor support in border/outline)
    let resolvedColor = get "color"
    // parseColor reads a zero-alpha color (the parser turns transparent into one) as "no colour";
    // text in it is invisible, not black.
    let baseTextColor =
        match resolvedColor with
        | Some (Color (r, g, b, 0uy)) -> DrawOp.Color.rgba r g b 0uy
        | _ -> resolvedColor |> Option.bind parseColor |> Option.defaultValue DrawOp.Color.black
    let textColor =
        match get "-webkit-text-fill-color" with
        | Some (Color (r, g, b, 0uy)) -> DrawOp.Color.rgba r g b 0uy
        | Some CurrentColor -> baseTextColor
        | Some (Keyword s) when s.Equals("currentcolor", System.StringComparison.OrdinalIgnoreCase) -> baseTextColor
        | Some v -> parseColor v |> Option.defaultValue baseTextColor
        | None -> baseTextColor

    // The layers of a <shadow> list (box-shadow, text-shadow), read from the value's component
    // tree: per comma-separated layer, `inset`, its lengths in px and its color (currentcolor
    // when omitted). None when a layer is not a shadow (the whole value is then invalid).
    let shadowLayers (text: string) : (bool * float list * DrawOp.Color) list option =
        let layer (cvs: ComponentValue list) =
            let mutable inset = false
            let mutable valid = true
            let lengths = ResizeArray<float>()
            let colorParts = ResizeArray<ComponentValue>()
            for cv in cvs do
                match cv with
                | CvWhitespace -> ()
                | CvIdent "inset" -> inset <- true
                | _ ->
                    match CssParser.componentLength cv with
                    | Some (Length (_, "%")) -> valid <- false
                    | Some length ->
                        match Units.resolve selfCtx length with
                        | Some px -> lengths.Add px
                        | None -> valid <- false
                    | None -> colorParts.Add cv
            let color =
                if colorParts.Count = 0 then Some textColor
                else
                    match CssParser.parseValueFromComponents (List.ofSeq colorParts) with
                    | Color (r, g, b, a) -> Some (DrawOp.Color.rgba r g b a)
                    | CurrentColor -> Some textColor
                    | _ -> None
            match color with
            | Some color when valid && lengths.Count >= 2 -> Some (inset, List.ofSeq lengths, color)
            | _ -> None
        let layers = CssParser.functionArguments (CssParser.componentsOfText text) |> List.map layer
        if List.isEmpty layers || layers |> List.exists Option.isNone then None
        else Some (layers |> List.choose id)

    // Used border-width is 0 when border-style is none/hidden (CSS Backgrounds 3 §4.2);
    // otherwise it defaults to the initial value 'medium' (3px) when unspecified.
    let mkBorder widthKey styleKey colorKey : BoxModel.Border =
        let style = get styleKey |> parseBorderStyle
        let width =
            match style with
            | BoxModel.NoBorder | BoxModel.Hidden -> 0.0
            | _ -> get widthKey |> parseBorderWidth |> Option.defaultValue 3.0
        // parseColor reads transparent as "no colour" (None); a border then keeps its width and
        // draws nothing, it does not fall back to currentColor (Wikipedia's quiet buttons:
        // border-color: var(--border-color-transparent, transparent) drew a grey frame).
        let isTransparent (v: Value) =
            match v with
            | Color (_, _, _, a) -> a = 0uy
            | Keyword kw -> kw = "transparent"
            | _ -> false
        { Width = width
          Style = style
          Color =
            match get colorKey with
            | None -> textColor
            | Some v ->
                match parseColorWithCurrent textColor v with
                | Some c -> c
                | None when isTransparent v -> DrawOp.Color.rgba 0uy 0uy 0uy 0uy
                | None -> textColor }

    let border : BoxModel.Sides<BoxModel.Border> = {
        Top = mkBorder "border-top-width" "border-top-style" "border-top-color"
        Right = mkBorder "border-right-width" "border-right-style" "border-right-color"
        Bottom = mkBorder "border-bottom-width" "border-bottom-style" "border-bottom-color"
        Left = mkBorder "border-left-width" "border-left-style" "border-left-color"
    }

    // Box sizing
    let boxSizing =
        match get "box-sizing" with
        | Some (Keyword "border-box") -> BoxModel.BorderBox
        | _ -> BoxModel.ContentBox

    // Constraints
    let minWidth = get "min-width" |> Option.bind parseLength
    let maxWidth = get "max-width" |> Option.bind parseLength
    let minHeight = get "min-height" |> Option.bind parseHeightLength
    let maxHeight = get "max-height" |> Option.bind parseHeightLength

    let boxModel : BoxModel.BoxModel = {
        Padding = padding
        Border = border
        Margin = margin
        MarginLeftAuto = marginLeftAuto
        MarginRightAuto = marginRightAuto
        MarginTopAuto = marginTopAuto
        MarginBottomAuto = marginBottomAuto
        BoxSizing = boxSizing
        MinWidth = minWidth
        MaxWidth = maxWidth
        MinHeight = minHeight
        MaxHeight = maxHeight
    }

    let parseBackgroundSizeComponent value =
        match value with
        | Keyword "auto" -> Some Style.SizeAuto
        | Length (pct, "%") -> Some (Style.SizePercent pct)
        | Length _ -> Units.resolve selfCtx value |> Option.map Style.SizePx
        | Calc expr ->
            match Units.deferCalcPercentage selfCtx expr with
            | Some deferred -> Some (Style.SizeCalc deferred)
            | None ->
                match Units.evalCalcTyped selfCtx expr with
                | Some (px, Units.CalcLengthPercentageValue) -> Some (Style.SizePx (max 0.0 px))
                | _ -> None
        | _ -> None

    let singleBackgroundSize value =
        parseBackgroundSizeComponent value
        |> Option.map (fun width -> Style.ExplicitSize(width, Style.SizeAuto))

    let parseBackgroundSize (layer: string) =
        match layer.Trim() with
        | "cover" -> Some Style.Cover
        | "contain" -> Some Style.Contain
        | "auto" -> Some Style.AutoSize
        | text ->
            match splitTopLevelWhitespace text with
            | [width] -> singleBackgroundSize (CssParser.parseValue width)
            | [width; height] ->
                let componentOf token = parseBackgroundSizeComponent (CssParser.parseValue token)
                match componentOf width, componentOf height with
                | Some w, Some h -> Some (Style.ExplicitSize(w, h))
                | _ -> None
            | _ -> None

    let parseBackgroundBoxKeyword (s: string) : Style.BackgroundClip option =
        match s.Trim() with
        | "border-box" -> Some Style.ClipBorderBox
        | "padding-box" -> Some Style.ClipPaddingBox
        | "content-box" -> Some Style.ClipContentBox
        | _ -> None

    let parseBackgroundClipKeyword (s: string) : Style.BackgroundClip option =
        match s.Trim().ToLowerInvariant() with
        | "text" -> Some Style.ClipText
        | _ -> parseBackgroundBoxKeyword s

    let width, height = get "width", get "height"
    let image = get "background-image"
    let backgroundValue = match image with Some _ -> image | None -> get "background"
    let urls = match image with Some (Keyword s) -> extractAllUrls s | _ -> []
    let borderImage, borderSource = get "border-image", get "border-image-source"
    let bgRepeat = get "background-repeat"
    // Keep keywords and explicit sizes in the same list so layer indices stay aligned.
    let backgroundSizes =
        match get "background-size" with
        | Some (Keyword "auto") -> [Style.AutoSize]
        | Some (Keyword s) -> splitTopLevelCommas s |> List.choose parseBackgroundSize
        | Some value -> singleBackgroundSize value |> Option.toList
        | None -> []
    let positionValues =
        match get "background-position" with
        | Some (Keyword s) -> parseBackgroundPositionValues s
        // A single length ("background-position: 0", TodoMVC's toggle circle) parses as a Length,
        // not a Keyword: it is the x offset with y centered, not the initial value.
        | Some (Length (v, unit)) ->
            parseBackgroundPositionValues (v.ToString(System.Globalization.CultureInfo.InvariantCulture) + (if unit = "" && v = 0.0 then "" else unit))
        | _ -> []
    let positions = percentPositions positionValues
    let gridColumns = get "grid-template-columns"
    let gridRows = get "grid-template-rows"
    // The placement longhands joined as "start / end" for the placement parsers.
    let gridPlacementOf (startName: string) (endName: string) =
        let lineText value =
            match value with
            | Some (Keyword t) -> t.Trim()
            | Some (Length (n, "")) when floor n = n -> string (int64 n)
            | _ -> "auto"
        match get startName, get endName with
        | None, None -> None
        | start, finish ->
            let a, b = lineText start, lineText finish
            Some (Keyword (if b = "auto" then a else a + " / " + b))
    let gridColumn = gridPlacementOf "grid-column-start" "grid-column-end"
    let gridRow = gridPlacementOf "grid-row-start" "grid-row-end"
    let columnStart, columnEnd = gridPlacementLineNames gridColumn
    let rowStart, rowEnd = gridPlacementLineNames gridRow
    let scrollbarColor =
        match get "scrollbar-color" with
        | Some (Keyword s) when s <> "auto" ->
            let parseScrollbarColor = function
                | Color (r, g, b, a) -> Some (DrawOp.Color.rgba r g b a)
                | other -> parseColor other
            match splitTopLevelWhitespace s with
            | [thumb; track] ->
                match parseScrollbarColor (CssParser.parseValue thumb), parseScrollbarColor (CssParser.parseValue track) with
                | Some a, Some b -> Some (a, b)
                | _ -> None
            | _ -> None
        | _ -> None
    let splitRadius value =
        match value with
        | Some (Length (v, "%")) -> struct (None, ValueSome v)
        | _ -> struct (Option.bind parseLength value, ValueNone)
    let cornerRadius name verticalName =
        let struct (x, xp) = splitRadius (get name)
        let struct (y, yp) =
            match get verticalName with
            | None -> struct (None, xp)
            | value -> splitRadius value
        struct (x, y, struct (xp, yp))
    let struct (tl, tly, tlp) = cornerRadius "border-top-left-radius" "border-top-left-radius-y"
    let struct (tr, try_, trp) = cornerRadius "border-top-right-radius" "border-top-right-radius-y"
    let struct (br, bry, brp) = cornerRadius "border-bottom-right-radius" "border-bottom-right-radius-y"
    let struct (bl, bly, blp) = cornerRadius "border-bottom-left-radius" "border-bottom-left-radius-y"
    let noPercentage = struct (ValueNone, ValueNone)
    let radiusPercentages =
        if tlp = noPercentage && trp = noPercentage && brp = noPercentage && blp = noPercentage then None
        else Some (struct (tlp, trp, brp, blp))
    let parseWidthKeyword = function
        | Some (Keyword "min-content") -> Some Style.MinContent
        | Some (Keyword "max-content") -> Some Style.MaxContent
        | Some (Keyword "fit-content") -> Some Style.FitContent
        | _ -> None
    {
        Display = display
        Width = width |> Option.bind parseLength
        WidthKeyword = parseWidthKeyword width
        MinWidthKeyword = parseWidthKeyword (get "min-width")
        MaxWidthKeyword = parseWidthKeyword (get "max-width")
        Height = height |> Option.bind parseHeightLength
        HeightKeyword = parseWidthKeyword height
        BoxModel = boxModel
        Color = textColor
        BackgroundColor = get "background-color" |> Option.bind (parseColorWithCurrent textColor)
        BackgroundImages = urls
        BackgroundLayers =
            let convertStop (s: GradientStop) : Style.GradientColorStop =
                let (r, g, b, a) = s.Color
                { Color = DrawOp.Color.rgba r g b a; Position = s.Position; PositionPx = s.PositionPx; InterpolationHint = s.InterpolationHint }
            let sizeOfKeyword = function
                | "closest-side" -> Style.ClosestSide
                | "closest-corner" -> Style.ClosestCorner
                | "farthest-side" -> Style.FarthestSide
                | _ -> Style.FarthestCorner
            let convertGradientLayer (g: GradientValue) : Style.Gradient =
                match g with
                | LinearGradientValue (angle, stops, repeating) ->
                    Style.LinearGradient (Style.Angle angle, stops |> List.map convertStop, repeating)
                | RadialGradientValue (isCircle, atX, atY, sizeKw, radiusPx, stops, repeating) ->
                    let shape : Style.RadialShape = if isCircle then Style.RadialShape.Circle else Style.RadialShape.Ellipse
                    Style.RadialGradient (shape, sizeOfKeyword sizeKw, Some (atX, atY), radiusPx, stops |> List.map convertStop, repeating)
                | ConicGradientValue (fromAngle, atX, atY, stops, repeating) ->
                    Style.ConicGradient (fromAngle, atX, atY, stops |> List.map convertStop, repeating)
            match backgroundValue with
            | Some (Gradient g) -> [Style.BackgroundGradient (convertGradientLayer g)]
            | Some (Gradients gs) -> gs |> List.map (convertGradientLayer >> Style.BackgroundGradient)
            | Some (Keyword s) ->
                splitTopLevelCommas s
                |> List.choose (fun layer ->
                    let text = layer.Trim()
                    if text = "" || text = "none" then None
                    else
                        match CssScan.firstUrlArgument text with
                        | Some url -> Some (Style.BackgroundUrl url)
                        | None ->
                            CssParser.parseGradientLayer text |> Option.map (convertGradientLayer >> Style.BackgroundGradient))
            | _ -> []
        BackgroundImage = List.tryHead urls
        BorderImageSource =
            // `border-image-source` longhand, else the url in the `border-image` shorthand.
            let urlOf v = match v with Some (Keyword s) -> CssScan.firstUrlArgument s | _ -> None
            match urlOf borderSource with Some u -> Some u | None -> urlOf borderImage
        BorderImageGradient =
            let convertStop (s: GradientStop) : Style.GradientColorStop =
                let (r, g, b, a) = s.Color
                { Color = DrawOp.Color.rgba r g b a; Position = s.Position; PositionPx = s.PositionPx; InterpolationHint = s.InterpolationHint }
            let sizeOfKeyword = function
                | "closest-side" -> Style.ClosestSide
                | "closest-corner" -> Style.ClosestCorner
                | "farthest-side" -> Style.FarthestSide
                | _ -> Style.FarthestCorner
            let convertGradientLayer (g: GradientValue) : Style.Gradient =
                match g with
                | LinearGradientValue (angle, stops, repeating) ->
                    Style.LinearGradient (Style.Angle angle, stops |> List.map convertStop, repeating)
                | RadialGradientValue (isCircle, atX, atY, sizeKw, radiusPx, stops, repeating) ->
                    let shape : Style.RadialShape = if isCircle then Style.RadialShape.Circle else Style.RadialShape.Ellipse
                    Style.RadialGradient (shape, sizeOfKeyword sizeKw, Some (atX, atY), radiusPx, stops |> List.map convertStop, repeating)
                | ConicGradientValue (fromAngle, atX, atY, stops, repeating) ->
                    Style.ConicGradient (fromAngle, atX, atY, stops |> List.map convertStop, repeating)
            let extractGradientFunction (s: string) =
                let text = s.Trim()
                let lower = text.ToLowerInvariant()
                let prefixes =
                    [ "repeating-linear-gradient("
                      "linear-gradient("
                      "repeating-radial-gradient("
                      "radial-gradient("
                      "repeating-conic-gradient("
                      "conic-gradient(" ]
                let starts =
                    prefixes
                    |> List.choose (fun prefix ->
                        let i = lower.IndexOf(prefix, System.StringComparison.Ordinal)
                        if i >= 0 then Some i else None)
                match starts with
                | [] -> None
                | _ ->
                    let start = starts |> List.min
                    let mutable depth = 0
                    let mutable closeIdx = -1
                    let mutable i = start
                    while i < text.Length && closeIdx < 0 do
                        if text.[i] = '(' then depth <- depth + 1
                        elif text.[i] = ')' then
                            depth <- depth - 1
                            if depth = 0 then closeIdx <- i
                        i <- i + 1
                    if closeIdx >= start then Some (text.Substring(start, closeIdx - start + 1)) else None
            let gradientOf v =
                match v with
                | Some (Gradient g) -> Some (convertGradientLayer g)
                | Some (Keyword s) ->
                    extractGradientFunction s
                    |> Option.bind CssParser.parseGradientLayer
                    |> Option.map convertGradientLayer
                | _ -> None
            match gradientOf borderSource with
            | Some g -> Some g
            | None -> gradientOf borderImage
        BorderImageSlice =
            // The slice run = number/% tokens (+ optional `fill`) before any `/`.
            let asStr v = match v with Some (Keyword s) -> Some s | Some (Length (n, u)) -> Some (sprintf "%g%s" n u) | _ -> None
            let fromShorthand (s: string) =
                // Drop the url() FIRST (a resolved file:/// url contains '/'), THEN take the part
                // before the top-level `/` (slice precedes width/outset), then pull number(%)
                // tokens (robust to "30fill" gluing) and the optional `fill` keyword.
                let noUrl = CssScan.stripUrlFunctions s
                let cleaned = match noUrl.IndexOf('/') with -1 -> noUrl | i -> noUrl.Substring(0, i)
                let nums =
                    CssScan.numberTokens cleaned
                let parts = nums @ (if cleaned.Contains("fill") then ["fill"] else [])
                if parts.IsEmpty then None else Some (String.concat " " parts)
            match asStr (get "border-image-slice") with
            | Some s -> Some s
            | None -> match borderImage with Some (Keyword s) -> fromShorthand s | _ -> None
        BorderImageWidth =
            let asStr v = match v with Some (Keyword s) -> Some s | Some (Length (n, u)) -> Some (sprintf "%g%s" n u) | _ -> None
            let fromShorthand (s: string) =
                let noUrl = CssScan.stripUrlFunctions s
                let parts = noUrl.Split([| '/' |], System.StringSplitOptions.None)
                if parts.Length > 1 then
                    let modes = set ["stretch"; "repeat"; "round"; "space"]
                    let text =
                        parts.[1].Split([| ' '; '\t'; '\r'; '\n' |], System.StringSplitOptions.RemoveEmptyEntries)
                        |> Array.filter (fun t -> not (Set.contains t modes))
                        |> String.concat " "
                    if text = "" then None else Some text
                else None
            match asStr (get "border-image-width") with
            | Some s -> Some s
            | None -> match borderImage with Some (Keyword s) -> fromShorthand s | _ -> None
        BorderImageOutset =
            let asStr v = match v with Some (Keyword s) -> Some s | Some (Length (n, u)) -> Some (sprintf "%g%s" n u) | _ -> None
            let fromShorthand (s: string) =
                let noUrl = CssScan.stripUrlFunctions s
                let parts = noUrl.Split([| '/' |], System.StringSplitOptions.None)
                if parts.Length > 2 then
                    let modes = set ["stretch"; "repeat"; "round"; "space"]
                    let text =
                        parts.[2].Split([| ' '; '\t'; '\r'; '\n' |], System.StringSplitOptions.RemoveEmptyEntries)
                        |> Array.filter (fun t -> not (Set.contains t modes))
                        |> String.concat " "
                    if text = "" then None else Some text
                else None
            match asStr (get "border-image-outset") with
            | Some s -> Some s
            | None -> match borderImage with Some (Keyword s) -> fromShorthand s | _ -> None
        BorderImageRepeat =
            let repeatOf (s: string) =
                let noUrl = CssScan.stripUrlFunctions s
                let modes =
                    noUrl.Split([| ' '; '/'; ',' |], System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.filter (fun t -> t = "stretch" || t = "repeat" || t = "round" || t = "space")
                    |> Array.truncate 2
                if modes.Length = 0 then None else Some (String.concat " " modes)
            match get "border-image-repeat" with
            | Some (Keyword s) -> Some s
            | _ -> match borderImage with Some (Keyword s) -> repeatOf s | _ -> None
        BackgroundGradients =
            // Convert a CssParser gradient layer to a Style gradient.
            let convertStop (s: GradientStop) : Style.GradientColorStop =
                let (r, g, b, a) = s.Color
                { Color = DrawOp.Color.rgba r g b a; Position = s.Position; PositionPx = s.PositionPx; InterpolationHint = s.InterpolationHint }
            let sizeOfKeyword = function
                | "closest-side" -> Style.ClosestSide
                | "closest-corner" -> Style.ClosestCorner
                | "farthest-side" -> Style.FarthestSide
                | _ -> Style.FarthestCorner
            let convertLayer (g: GradientValue) : Style.Gradient =
                match g with
                | LinearGradientValue (angle, stops, repeating) ->
                    Style.LinearGradient (Style.Angle angle, stops |> List.map convertStop, repeating)
                | RadialGradientValue (isCircle, atX, atY, sizeKw, radiusPx, stops, repeating) ->
                    let shape : Style.RadialShape = if isCircle then Style.RadialShape.Circle else Style.RadialShape.Ellipse
                    Style.RadialGradient (shape, sizeOfKeyword sizeKw, Some (atX, atY), radiusPx, stops |> List.map convertStop, repeating)
                | ConicGradientValue (fromAngle, atX, atY, stops, repeating) ->
                    Style.ConicGradient (fromAngle, atX, atY, stops |> List.map convertStop, repeating)
            match backgroundValue with
            | Some (Gradients gs) -> gs |> List.map convertLayer
            | Some (Gradient g) -> [convertLayer g]
            | _ -> []
        BackgroundSize = List.tryHead backgroundSizes
        BackgroundSizes = backgroundSizes
        BackgroundRepeats =
            let parseOneRepeat (p: string) : Style.BackgroundRepeat option =
                match p.Trim() with
                | "repeat" -> Some Style.Repeat
                | "repeat-x" -> Some Style.RepeatX
                | "repeat-y" -> Some Style.RepeatY
                | "no-repeat" -> Some Style.NoRepeat
                | "space" -> Some Style.RepeatSpace
                | "round" -> Some Style.RepeatRound
                | _ -> None
            match bgRepeat with
            | Some (Keyword s) -> s.Split(',') |> Array.choose parseOneRepeat |> Array.toList
            | _ -> []
        BackgroundPositions = positions
        BackgroundPosition = List.tryHead positions
        BackgroundPositionValues = positionValues
        BackgroundPositionValue = List.tryHead positionValues
        BackgroundRepeat =
            match bgRepeat with
            | Some (Keyword "repeat") -> Some Style.Repeat
            | Some (Keyword "repeat-x") -> Some Style.RepeatX
            | Some (Keyword "repeat-y") -> Some Style.RepeatY
            | Some (Keyword "no-repeat") -> Some Style.NoRepeat
            | Some (Keyword "space") -> Some Style.RepeatSpace
            | Some (Keyword "round") -> Some Style.RepeatRound
            | _ -> None
        BackgroundClip =
            match get "background-clip" with
            | Some (Keyword s) -> splitTopLevelCommas s |> List.tryHead |> Option.bind parseBackgroundClipKeyword
            | _ -> None
        BackgroundClips =
            match get "background-clip" with
            | Some (Keyword s) -> splitTopLevelCommas s |> List.choose parseBackgroundClipKeyword
            | _ -> []
        BackgroundOrigin =
            match get "background-origin" with
            | Some (Keyword s) -> splitTopLevelCommas s |> List.tryHead |> Option.bind parseBackgroundBoxKeyword
            | _ -> None
        BackgroundOrigins =
            match get "background-origin" with
            | Some (Keyword s) -> splitTopLevelCommas s |> List.choose parseBackgroundBoxKeyword
            | _ -> []
        BackgroundAttachment =
            match get "background-attachment" with
            | Some (Keyword "scroll") -> Some Style.AttachScroll
            | Some (Keyword "fixed") -> Some Style.AttachFixed
            | Some (Keyword "local") -> Some Style.AttachLocal
            | _ -> None
        BorderRadius = get "border-radius" |> Option.bind parseLength
        BorderTopLeftRadius = tl
        BorderTopRightRadius = tr
        BorderBottomLeftRadius = bl
        BorderBottomRightRadius = br
        BorderRadiusY = get "border-radius-y" |> Option.bind parseLength
        BorderTopLeftRadiusY = tly
        BorderTopRightRadiusY = try_
        BorderBottomLeftRadiusY = bly
        BorderBottomRightRadiusY = bry
        BorderRadiusPercentages = radiusPercentages
        FontSize = fontSize
        FontFamily =
            let rawValue = get "font-family"
            match rawValue with
            | Some (Keyword f) when not (f.Equals("unset", System.StringComparison.OrdinalIgnoreCase)) ->
                // Parse comma-separated fallback chain: "Helvetica, Arial, sans-serif"
                let families =
                    f.Split(',')
                    |> Array.map (fun s -> s.Trim().Trim('"').Trim('\''))  // Remove quotes and whitespace
                    |> Array.filter (fun s -> s.Length > 0)
                    |> Array.toList
                if families.IsEmpty then ["sans-serif"] else families
            | _ -> ["sans-serif"]
        FontWeight =
            match get "font-weight" with
            | Some (Keyword "bold") -> Style.Bold
            | Some (Keyword "normal") -> Style.Normal
            | Some (Length (w, _)) when w >= 100.0 && w <= 900.0 -> Style.Weight (int w)
            | Some (Calc expr) ->
                match Units.evalCalcTyped ctx expr with
                | Some (w, Units.CalcNumberValue) when w >= 1.0 -> Style.Weight (int (round (max 1.0 (min 1000.0 w))))
                | _ -> Style.Normal
            | _ -> Style.Normal
        FontStyle =
            match get "font-style" with
            | Some (Keyword "italic") -> Style.Italic
            | Some (Keyword "oblique") -> Style.Oblique
            | _ -> Style.NormalStyle
        LineHeight = lineHeight
        TextAlign =
            // Resolve logical start/end against the inline base direction (`direction`):
            // in LTR start=left/end=right, in RTL start=right/end=left. Normalizing here
            // covers every consumer.
            let isRtl = (match get "direction" with Some (Keyword "rtl") -> true | _ -> false)
            match get "text-align" with
            | Some (Keyword "start") -> Some (if isRtl then "right" else "left")
            | Some (Keyword "end") -> Some (if isRtl then "left" else "right")
            | Some (Keyword a) -> Some a
            | _ -> None
        TextAlignLast =
            match get "text-align-last" with
            | Some (Keyword a) -> Some a
            | _ -> None
        TextIndent = get "text-indent" |> Option.bind parseLength
        TextOverflow =
            match get "text-overflow" with
            | Some (Keyword "ellipsis") -> Some Style.TextOverflowEllipsis
            | Some (Keyword "clip") -> Some Style.TextOverflowClip
            | _ -> None
        WhiteSpace =
            match get "white-space" with
            | Some (Keyword ws) -> Some ws
            | _ -> None
        WordBreak =
            match get "word-break" with
            | Some (Keyword wb) when wb <> "normal" -> Some wb
            | _ -> None
        OverflowWrap =
            match get "overflow-wrap" with
            | Some (Keyword ow) when ow <> "normal" -> Some ow
            | _ -> None
        TextDecoration =
            // Parse text-decoration-line
            let line =
                match get "text-decoration", get "text-decoration-line" with
                | _, Some (Keyword "underline") -> Style.Underline
                | _, Some (Keyword "line-through") -> Style.LineThrough
                | _, Some (Keyword "overline") -> Style.Overline
                | _, Some (Keyword "none") -> Style.NoDecoration
                | Some (Keyword "underline"), _ -> Style.Underline
                | Some (Keyword "line-through"), _ -> Style.LineThrough
                | Some (Keyword "overline"), _ -> Style.Overline
                | _ -> Style.NoDecoration

            // Parse text-decoration-style
            let decoStyle =
                match get "text-decoration-style" with
                | Some (Keyword "dashed") -> Style.DecoDashed
                | Some (Keyword "dotted") -> Style.DecoDotted
                | Some (Keyword "double") -> Style.DecoDouble
                | Some (Keyword "wavy") -> Style.DecoWavy
                | _ -> Style.DecoSolid

            // Parse text-decoration-color
            let decoColor =
                match get "text-decoration-color" with
                | Some CurrentColor -> Some textColor
                | Some v -> parseColor v
                | _ -> None

            // Parse text-decoration-thickness
            let thickness = get "text-decoration-thickness" |> Option.bind parseLength

            { Line = line; Style = decoStyle; Color = decoColor; Thickness = thickness }
        TextTransform =
            match get "text-transform" with
            | Some (Keyword "uppercase") -> Style.Uppercase
            | Some (Keyword "lowercase") -> Style.Lowercase
            | Some (Keyword "capitalize") -> Style.Capitalize
            | _ -> Style.NoTransform
        LetterSpacing = get "letter-spacing" |> Option.bind parseLength
        WordSpacing = get "word-spacing" |> Option.bind parseLength

        // Flexbox container properties
        FlexDirection =
            match get "flex-direction" with
            | Some (Keyword "row") -> Some Style.Row
            | Some (Keyword "column") -> Some Style.Column
            | Some (Keyword "row-reverse") -> Some Style.RowReverse
            | Some (Keyword "column-reverse") -> Some Style.ColumnReverse
            | _ -> None
        FlexWrap =
            match get "flex-wrap" with
            | Some (Keyword "nowrap") -> Some Style.NoWrap
            | Some (Keyword "wrap") -> Some Style.Wrap
            | Some (Keyword "wrap-reverse") -> Some Style.WrapReverse
            | _ -> None
        JustifyContent =
            match get "justify-content" with
            // CSS Box Alignment allows bare `start`/`end` (and self-/safe- variants);
            // map them to the flex-relative values for our row/column resolution.
            | Some (Keyword ("flex-start" | "start" | "self-start" | "left")) -> Some Style.JustifyFlexStart
            | Some (Keyword ("flex-end" | "end" | "self-end" | "right")) -> Some Style.JustifyFlexEnd
            | Some (Keyword "center") -> Some Style.JustifyCenter
            | Some (Keyword "space-between") -> Some Style.SpaceBetween
            | Some (Keyword "space-around") -> Some Style.SpaceAround
            | Some (Keyword "space-evenly") -> Some Style.SpaceEvenly
            | _ -> None
        AlignItems =
            match get "align-items" with
            | Some (Keyword ("flex-start" | "start" | "self-start")) -> Some Style.AlignFlexStart
            | Some (Keyword ("flex-end" | "end" | "self-end")) -> Some Style.AlignFlexEnd
            | Some (Keyword "center") -> Some Style.AlignCenter
            | Some (Keyword "stretch") -> Some Style.AlignStretch
            | Some (Keyword "baseline") -> Some Style.AlignBaseline
            | _ -> None
        JustifyItems =
            match get "justify-items" with
            | Some (Keyword ("flex-start" | "start" | "self-start" | "left")) -> Some Style.AlignFlexStart
            | Some (Keyword ("flex-end" | "end" | "self-end" | "right")) -> Some Style.AlignFlexEnd
            | Some (Keyword "center") -> Some Style.AlignCenter
            | Some (Keyword "stretch") -> Some Style.AlignStretch
            | _ -> None
        AlignContent =
            match get "align-content" with
            | Some (Keyword "flex-start") -> Some Style.AlignContentFlexStart
            | Some (Keyword "flex-end") -> Some Style.AlignContentFlexEnd
            | Some (Keyword "center") -> Some Style.AlignContentCenter
            | Some (Keyword "space-between") -> Some Style.AlignContentSpaceBetween
            | Some (Keyword "space-around") -> Some Style.AlignContentSpaceAround
            | Some (Keyword "space-evenly") -> Some Style.AlignContentSpaceEvenly
            | Some (Keyword "stretch") -> Some Style.AlignContentStretch
            | _ -> None
        // gap shorthand expands to row-gap and column-gap, so read from those
        Gap = get "gap" |> Option.bind parseLength
        RowGap = get "row-gap" |> Option.bind parseLength
        ColumnGap = get "column-gap" |> Option.bind parseLength

        // Flexbox item properties
        FlexGrow =
            match get "flex-grow" with
            | Some (Length (v, _)) -> Some v
            | Some (Keyword s) ->
                match System.Double.TryParse(s) with
                | (true, v) -> Some v
                | _ -> None
            | _ -> None
        FlexShrink =
            match get "flex-shrink" with
            | Some (Length (v, _)) -> Some v
            | Some (Keyword s) ->
                match System.Double.TryParse(s) with
                | (true, v) -> Some v
                | _ -> None
            | _ -> None
        FlexBasis =
            // Flex children can be measured with an indefinite or placeholder
            // containing width. Resolve percentages only in the flex container.
            match get "flex-basis" with
            | Some (Length (p, "%")) when p >= 0.0 -> Some (Style.FlexBasis.Percentage p)
            | Some (Calc expr) ->
                match Units.evalCalcTypedWithPercentageBase None selfCtx expr with
                | Some (px, Units.CalcLengthPercentageValue) -> Some (Style.FlexBasis.Pixels (max 0.0 px))
                | None -> Units.deferCalcPercentage selfCtx expr |> Option.map Style.FlexBasis.Calculation
                | _ -> None
            | Some (Length (n, unit)) when n >= 0.0 ->
                Units.lengthToPixelsWithPercentageBase None selfCtx n unit |> Option.map Style.FlexBasis.Pixels
            | _ -> None
        AlignSelf =
            match get "align-self" with
            | Some (Keyword "auto") -> None
            | Some (Keyword ("flex-start" | "start" | "self-start")) -> Some Style.AlignFlexStart
            | Some (Keyword ("flex-end" | "end" | "self-end")) -> Some Style.AlignFlexEnd
            | Some (Keyword "center") -> Some Style.AlignCenter
            | Some (Keyword "stretch") -> Some Style.AlignStretch
            | Some (Keyword "baseline") -> Some Style.AlignBaseline
            | _ -> None
        JustifySelf =
            match get "justify-self" with
            | Some (Keyword "auto") -> None
            | Some (Keyword ("flex-start" | "start" | "self-start" | "left")) -> Some Style.AlignFlexStart
            | Some (Keyword ("flex-end" | "end" | "self-end" | "right")) -> Some Style.AlignFlexEnd
            | Some (Keyword "center") -> Some Style.AlignCenter
            | Some (Keyword "stretch") -> Some Style.AlignStretch
            | _ -> None
        Order =
            match get "order" with
            | Some (Length (v, _)) -> Some (int v)
            | Some (Calc expr) ->
                match Units.evalCalcTyped selfCtx expr with
                | Some (v, Units.CalcNumberValue) -> Some (int (System.Math.Round v))
                | _ -> None
            | Some (Keyword s) ->
                match System.Int32.TryParse(s) with
                | (true, v) -> Some v
                | _ -> None
            | _ -> None

        GridTemplateColumns = gridTemplateTracks ctx fontSize parseLength gridColumns
        GridTemplateRows = gridTemplateTracks ctx fontSize parseLength gridRows
        GridColumnLineNames = gridTemplateLineNames gridColumns
        GridRowLineNames = gridTemplateLineNames gridRows
        GridColumnStartName = columnStart
        GridColumnEndName = columnEnd
        GridRowStartName = rowStart
        GridRowEndName = rowEnd
        SubgridColumns = isSubgrid gridColumns
        SubgridRows = isSubgrid gridRows
        GridAutoFlow = gridAutoFlowValue (get "grid-auto-flow")
        GridAutoRows = gridAutoTrack parseLength (get "grid-auto-rows")
        GridAutoColumns = gridAutoTrack parseLength (get "grid-auto-columns")
        GridColumn = parseGridPlacement gridColumn
        GridRow = parseGridPlacement gridRow
        GridTemplateAreas = gridTemplateAreasValue (get "grid-template-areas")
        GridArea = gridAreaValue (get "grid-area")

        // Multi-column layout
        ColumnCount =
            match get "column-count" with
            | Some (Keyword "auto") -> None
            | Some (Keyword s) ->
                match System.Int32.TryParse(s) with
                | (true, n) -> Some n
                | _ -> None
            | Some (Length (n, _)) -> Some (int n)
            | _ -> None
        ColumnWidth =
            get "column-width" |> Option.bind parseLength
        ColumnRuleWidth =
            get "column-rule-width" |> Option.bind parseLength
        ColumnRuleStyle =
            match get "column-rule-style" with
            | Some (Keyword s) when s = "solid" || s = "dashed" || s = "dotted" || s = "double" || s = "none" -> Some s
            | _ -> None
        ColumnRuleColor =
            match get "column-rule-color" with
            | Some v -> parseColor v
            | _ -> None

        // Container queries
        ContainerType =
            match get "container-type" with
            | Some (Keyword s) when s = "inline-size" || s = "size" || s = "normal" -> Some s
            | _ -> None
        ContainerName =
            match get "container-name" with
            | Some (Keyword s) when s <> "none" -> Some s
            | _ -> None

        // CSS Positioning
        Position =
            match get "position" with
            | Some (Keyword "static") -> Style.Static
            | Some (Keyword "relative") -> Style.Relative
            | Some (Keyword "absolute") -> Style.Absolute
            | Some (Keyword "fixed") -> Style.Fixed
            | Some (Keyword "sticky") -> Style.Sticky
            | _ -> Style.Static
        // Per CSS: top/bottom percentages resolve against the containing block's
        // height; left/right percentages resolve against its width.
        Top = get "top" |> Option.bind parseHeightLength
        Right = get "right" |> Option.bind parseLength
        Bottom = get "bottom" |> Option.bind parseHeightLength
        Left = get "left" |> Option.bind parseLength
        ZIndex =
            match get "z-index" with
            | Some (Length (z, _)) -> Some (int (max -2147483648.0 (min 2147483647.0 z)))
            | Some (Calc expr) ->
                match Units.evalCalcTyped selfCtx expr with
                | Some (z, Units.CalcNumberValue) -> Some (int (max -2147483648.0 (min 2147483647.0 (System.Math.Round z))))
                | _ -> None
            | Some (Keyword s) -> cssInteger s
            | _ -> None

        // Overflow
        OverflowX =
            match get "overflow-x" with
            | Some (Keyword "visible") -> Some Style.Visible
            | Some (Keyword "hidden") -> Some Style.Hidden
            | Some (Keyword "scroll") -> Some Style.Scroll
            | Some (Keyword "auto") -> Some Style.Auto
            | Some (Keyword "clip") -> Some Style.Clip
            | _ ->
                // Fallback to "overflow" for both axes
                match get "overflow" with
                | Some (Keyword "visible") -> Some Style.Visible
                | Some (Keyword "hidden") -> Some Style.Hidden
                | Some (Keyword "scroll") -> Some Style.Scroll
                | Some (Keyword "auto") -> Some Style.Auto
                | Some (Keyword "clip") -> Some Style.Clip
                | _ -> None
        OverflowY =
            match get "overflow-y" with
            | Some (Keyword "visible") -> Some Style.Visible
            | Some (Keyword "hidden") -> Some Style.Hidden
            | Some (Keyword "scroll") -> Some Style.Scroll
            | Some (Keyword "auto") -> Some Style.Auto
            | Some (Keyword "clip") -> Some Style.Clip
            | _ ->
                // Fallback to "overflow" for both axes
                match get "overflow" with
                | Some (Keyword "visible") -> Some Style.Visible
                | Some (Keyword "hidden") -> Some Style.Hidden
                | Some (Keyword "scroll") -> Some Style.Scroll
                | Some (Keyword "auto") -> Some Style.Auto
                | Some (Keyword "clip") -> Some Style.Clip
                | _ -> None
        ScrollbarWidth =
            match get "scrollbar-width" with
            | Some (Keyword "none") -> 0.0
            | Some (Keyword "thin") -> 10.0
            | _ ->
                // A non-auto standard scrollbar color overrides legacy customization.
                match get scrollbarDisplayProperty, scrollbarColor with
                | Some (Keyword "none"), None -> 0.0
                | _ -> Style.ClassicScrollbarWidth
        ScrollbarColor = scrollbarColor
        ScrollbarGutter =
            match get "scrollbar-gutter" with
            | Some (Keyword "auto") -> Some Style.ScrollbarGutterAuto
            | Some (Keyword s) ->
                let tokens = s.Split([|' '; '\t'; '\r'; '\n'|], System.StringSplitOptions.RemoveEmptyEntries) |> Array.toList
                match tokens with
                | ["stable"] -> Some (Style.ScrollbarGutterStable false)
                | ["stable"; "both-edges"] | ["both-edges"; "stable"] -> Some (Style.ScrollbarGutterStable true)
                | _ -> None
            | _ -> None
        OverflowClipMargin =
            get "overflow-clip-margin"
            |> Option.bind parseOverflowClipMargin
            |> Option.map snd
        OverflowClipBox =
            get "overflow-clip-margin"
            |> Option.bind parseOverflowClipMargin
            |> Option.map fst
        ClipRect =
            match get "clip" with
            | Some (Keyword text) ->
                // rect(<top>, <right>, <bottom>, <left>), the commas optional (CSS 2 §11.1.2);
                // an edge is a length or auto.
                let edge (cvs: ComponentValue list) =
                    match cvs with
                    | [ CvIdent "auto" ] -> Some None
                    | [ cv ] ->
                        match CssParser.componentLength cv with
                        | Some (Length (_, "%")) | None -> None
                        | Some length -> Units.resolve selfCtx length |> Option.map Some
                    | _ -> None
                let edges (args: ComponentValue list) =
                    match CssParser.functionArguments args with
                    | [ single ] -> single |> List.filter (fun cv -> match cv with CvWhitespace -> false | _ -> true) |> List.map (fun cv -> [ cv ])
                    | groups -> groups
                match CssParser.trimComponentWhitespace (CssParser.componentsOfText text) with
                | [ CvFunction ("rect", args) ] ->
                    match edges args |> List.map edge with
                    | [ Some t; Some r; Some b; Some l ] -> Some { Top = t; Right = r; Bottom = b; Left = l }
                    | _ -> None
                | _ -> None
            | _ -> None

        // Float Layout
        Float =
            match get "float" with
            | Some (Keyword "none") -> Style.FloatNone
            | Some (Keyword "left") -> Style.FloatLeft
            | Some (Keyword "right") -> Style.FloatRight
            | _ -> Style.FloatNone
        Clear =
            match get "clear" with
            | Some (Keyword "none") -> Style.ClearNone
            | Some (Keyword "left") -> Style.ClearLeft
            | Some (Keyword "right") -> Style.ClearRight
            | Some (Keyword "both") -> Style.ClearBoth
            | _ -> Style.ClearNone

        // Visual Effects
        BoxShadow =
            match get "box-shadow" with
            | Some (Keyword "none") -> None
            | Some (Keyword shadowText) ->
                // <shadow> = <color>? && [<length>{2} <length [0,inf]>? <length>?] && inset?
                match shadowLayers shadowText with
                | Some layers when layers |> List.forall (fun (_, lengths, _) -> lengths.Length <= 4) ->
                    layers
                    |> List.map (fun (inset, lengths, color) ->
                        let blur = if lengths.Length > 2 then max 0.0 lengths.[2] else 0.0
                        let spread = if lengths.Length > 3 then lengths.[3] else 0.0
                        ({ OffsetX = lengths.[0]; OffsetY = lengths.[1]; BlurRadius = blur; SpreadRadius = spread
                           Color = color; Inset = inset } : Style.BoxShadow))
                    |> Some
                | _ -> None
            | _ -> None

        TextShadow =
            match get "text-shadow" with
            | Some (Keyword "none") -> None
            | Some (Keyword shadowText) ->
                // <shadow-t> = <color>? && [<length>{2} <length [0,inf]>?]; no inset.
                match shadowLayers shadowText with
                | Some layers when layers |> List.forall (fun (inset, lengths, _) -> not inset && lengths.Length <= 3) ->
                    layers
                    |> List.map (fun (_, lengths, color) ->
                        ({ OffsetX = lengths.[0]; OffsetY = lengths.[1]
                           BlurRadius = (if lengths.Length > 2 then max 0.0 lengths.[2] else 0.0)
                           Color = color } : Style.TextShadow))
                    |> Some
                | _ -> None
            | _ -> None

        Opacity =
            match get "opacity" with
            | Some (Length (v, "%")) -> Some (max 0.0 (min 1.0 (v / 100.0)))
            | Some (Length (v, _)) -> Some (max 0.0 (min 1.0 v))
            | Some (Calc expr) ->
                match Units.evalCalcTyped ctx expr with
                | Some (v, Units.CalcNumberValue) -> Some (max 0.0 (min 1.0 v))
                | _ -> None
            | Some (Keyword s) ->
                match System.Double.TryParse(s) with
                | (true, v) -> Some (max 0.0 (min 1.0 v))
                | _ -> None
            | _ -> None

        Visibility =
            match get "visibility" with
            | Some (Keyword "visible") -> Some Style.VisibilityVisible
            | Some (Keyword "hidden") -> Some Style.VisibilityHidden
            | Some (Keyword "collapse") -> Some Style.VisibilityCollapse
            | _ -> None

        Transform =
            let px (cv: ComponentValue) = CssParser.componentLength cv |> Option.bind (Units.resolve ctx)
            let scaleNum (cv: ComponentValue) =
                match CssParser.componentNumberOrFraction cv with
                | Some v -> Some v
                | None ->
                    match cv with
                    | CvFunction _ ->
                        match CssParser.parseValueFromComponents [ cv ] with
                        | Calc expr ->
                            match Units.evalCalcTyped ctx expr with
                            | Some (v, Units.CalcNumberValue) -> Some v
                            | _ -> None
                        | Length (v, "%") -> Some (v / 100.0)
                        | _ -> None
                    | _ -> None
            // A translation; a percentage is of the element's own box, resolved at layout.
            let translation (x: ComponentValue option) (y: ComponentValue option) : Style.TransformFunction list option =
                let axis (cv: ComponentValue option) =
                    match cv with
                    | None -> Some (0.0, 0.0, false)
                    | Some cv ->
                        match CssParser.componentLength cv with
                        | Some (Length (percent, "%")) -> Some (percent, 0.0, true)
                        | Some length -> Units.resolve ctx length |> Option.map (fun v -> (0.0, v, false))
                        | None -> None
                match axis x, axis y with
                | Some (xp, xv, xIsPercent), Some (yp, yv, yIsPercent) ->
                    if xIsPercent || yIsPercent then
                        if xv = 0.0 && yv = 0.0 then Some [ Style.TranslatePercent(xp, yp) ]
                        else Some [ Style.TranslatePercent(xp, yp); Style.Translate(xv, yv) ]
                    else Some [ Style.Translate(xv, yv) ]
                | _ -> None
            let single f v = f v |> Option.map (fun t -> [ t ])
            let nonSpaceComponents (v: Value) =
                CssParser.componentsOfText (valueToString v)
                |> List.filter (function CvWhitespace -> false | _ -> true)
            let translateOps =
                match get "translate" with
                | None | Some (Keyword "none") -> []
                | Some v ->
                    match nonSpaceComponents v with
                    | [ x ] -> translation (Some x) None |> Option.defaultValue []
                    | [ x; y ] -> translation (Some x) (Some y) |> Option.defaultValue []
                    | [ x; y; z ] ->
                        match px z, translation (Some x) (Some y) with
                        | Some z, Some [ Style.Translate(tx, ty) ] -> [ Style.Translate3d(tx, ty, z) ]
                        | Some z, Some fs when z = 0.0 -> fs
                        | Some z, Some fs -> fs @ [ Style.Translate3d(0.0, 0.0, z) ]
                        | _ -> []
                    | _ -> []
            let rotateOps =
                match get "rotate" with
                | None | Some (Keyword "none") -> []
                | Some v ->
                    let angleAxis axis deg =
                        match axis with
                        | "x" | "y" -> [ Style.Rotate 0.0 ]
                        | "z" -> [ Style.Rotate deg ]
                        | _ -> []
                    match nonSpaceComponents v with
                    | [ a ] -> single (CssParser.componentAngleDegrees >> Option.map Style.Rotate) a |> Option.defaultValue []
                    | [ CvIdent axis; a ] ->
                        CssParser.componentAngleDegrees a
                        |> Option.map (angleAxis (axis.ToLowerInvariant()))
                        |> Option.defaultValue []
                    | [ a; CvIdent axis ] ->
                        CssParser.componentAngleDegrees a
                        |> Option.map (angleAxis (axis.ToLowerInvariant()))
                        |> Option.defaultValue []
                    | [ x; y; z; a ] ->
                        match CssParser.componentNumber x, CssParser.componentNumber y, CssParser.componentNumber z,
                              CssParser.componentAngleDegrees a with
                        | Some x, Some y, Some z, Some deg ->
                            if x = 0.0 && y = 0.0 && z <> 0.0 then [ Style.Rotate(if z > 0.0 then deg else -deg) ]
                            else [ Style.Rotate 0.0 ]
                        | _ -> []
                    | _ -> []
            let scaleOps =
                match get "scale" with
                | None | Some (Keyword "none") -> []
                | Some v ->
                    match nonSpaceComponents v with
                    | [ s ] -> scaleNum s |> Option.map (fun s -> [ Style.Scale(s, s) ]) |> Option.defaultValue []
                    | [ x; y ] ->
                        match scaleNum x, scaleNum y with
                        | Some x, Some y -> [ Style.Scale(x, y) ]
                        | _ -> []
                    | [ x; y; z ] ->
                        match scaleNum x, scaleNum y, scaleNum z with
                        | Some x, Some y, Some z -> [ Style.Scale3d(x, y, z) ]
                        | _ -> []
                    | _ -> []
            let transformOps =
                match get "transform" with
                | Some (Keyword "none") | None -> []
                | Some (Keyword transformText) ->
                    // A <transform-list> (CSS Transforms 1 §13, 2 §12): each function node of the
                    // value's component tree. An unknown function or a bad argument makes the whole
                    // value invalid.
                    let numbers (args: ComponentValue list list) =
                        let values = args |> List.choose (fun arg -> match arg with [ cv ] -> CssParser.componentNumber cv | _ -> None)
                        if values.Length = args.Length then Some (List.toArray values) else None
                    let transformFunction (name: string) (args: ComponentValue list list) : Style.TransformFunction list option =
                        match name, args with
                        | "translate", [ [ x ] ] | "translatex", [ [ x ] ] -> translation (Some x) None
                        | "translate", [ [ x ]; [ y ] ] -> translation (Some x) (Some y)
                        | "translatey", [ [ y ] ] -> translation None (Some y)
                        | "translatez", [ [ z ] ] -> px z |> Option.map (fun z -> [ Style.Translate3d(0.0, 0.0, z) ])
                        | "translate3d", [ [ x ]; [ y ]; [ z ] ] ->
                            match px z with
                            | None -> None
                            | Some z ->
                                match translation (Some x) (Some y) with
                                | Some [ Style.Translate(x, y) ] -> Some [ Style.Translate3d(x, y, z) ]
                                | Some fs when z = 0.0 -> Some fs
                                | Some fs -> Some (fs @ [ Style.Translate3d(0.0, 0.0, z) ])
                                | None -> None
                        | ("rotate" | "rotatez"), [ [ a ] ] -> single (CssParser.componentAngleDegrees >> Option.map Style.Rotate) a
                        // A rotation out of the plane has no 2D effect we draw; it is still a transform.
                        | ("rotatex" | "rotatey"), [ [ a ] ] ->
                            CssParser.componentAngleDegrees a |> Option.map (fun _ -> [ Style.Rotate 0.0 ])
                        | "rotate3d", [ [ x ]; [ y ]; [ z ]; [ a ] ] ->
                            match CssParser.componentNumber x, CssParser.componentNumber y, CssParser.componentNumber z,
                                  CssParser.componentAngleDegrees a with
                            | Some x, Some y, Some z, Some deg ->
                                if x = 0.0 && y = 0.0 && z <> 0.0 then Some [ Style.Rotate(if z > 0.0 then deg else -deg) ]
                                else Some [ Style.Rotate 0.0 ]
                            | _ -> None
                        | "scale", [ [ s ] ] ->
                            scaleNum s |> Option.map (fun s -> [ Style.Scale(s, s) ])
                        | "scale", [ [ x ]; [ y ] ] ->
                            match scaleNum x, scaleNum y with
                            | Some x, Some y -> Some [ Style.Scale(x, y) ]
                            | _ -> None
                        | "scalex", [ [ x ] ] -> scaleNum x |> Option.map (fun x -> [ Style.Scale(x, 1.0) ])
                        | "scaley", [ [ y ] ] -> scaleNum y |> Option.map (fun y -> [ Style.Scale(1.0, y) ])
                        | "scalez", [ [ z ] ] -> scaleNum z |> Option.map (fun z -> [ Style.Scale3d(1.0, 1.0, z) ])
                        | "scale3d", [ [ x ]; [ y ]; [ z ] ] ->
                            match scaleNum x, scaleNum y, scaleNum z with
                            | Some x, Some y, Some z -> Some [ Style.Scale3d(x, y, z) ]
                            | _ -> None
                        | "skew", [ [ x ] ] | "skewx", [ [ x ] ] ->
                            CssParser.componentAngleDegrees x |> Option.map (fun x -> [ Style.Skew(x, 0.0) ])
                        | "skew", [ [ x ]; [ y ] ] ->
                            match CssParser.componentAngleDegrees x, CssParser.componentAngleDegrees y with
                            | Some x, Some y -> Some [ Style.Skew(x, y) ]
                            | _ -> None
                        | "skewy", [ [ y ] ] -> CssParser.componentAngleDegrees y |> Option.map (fun y -> [ Style.Skew(0.0, y) ])
                        | "perspective", [ [ CvIdent "none" ] ] -> Some []
                        | "perspective", [ [ d ] ] -> px d |> Option.map (fun d -> [ Style.Perspective d ])
                        | "matrix", _ ->
                            match numbers args with
                            | Some m when m.Length = 6 -> Some [ Style.Matrix(m.[0], m.[1], m.[2], m.[3], m.[4], m.[5]) ]
                            | _ -> None
                        // Its 2D part: a b c d e f are m11 m12 m21 m22 m41 m42.
                        | "matrix3d", _ ->
                            match numbers args with
                            | Some m when m.Length = 16 -> Some [ Style.Matrix(m.[0], m.[1], m.[4], m.[5], m.[12], m.[13]) ]
                            | _ -> None
                        | _ -> None
                    let rec functions (cvs: ComponentValue list) (acc: Style.TransformFunction list) =
                        match cvs with
                        | [] -> Some acc
                        | CvWhitespace :: rest -> functions rest acc
                        | CvFunction (name, args) :: rest ->
                            match transformFunction name (CssParser.functionArguments args) with
                            | Some fs -> functions rest (acc @ fs)
                            | None -> None
                        | _ -> None
                    match functions (CssParser.componentsOfText transformText) [] with
                    | Some [] | None -> []
                    | Some fs -> fs
                | _ -> []
            let combinedTransforms = translateOps @ rotateOps @ scaleOps @ transformOps
            if combinedTransforms.IsEmpty then None else Some combinedTransforms

        TransformOrigin =
            let center = Style.OriginPercent 50.0
            let horizontal = function
                | "left" -> Some (Style.OriginPercent 0.0)
                | "right" -> Some (Style.OriginPercent 100.0)
                | "center" -> Some center
                | _ -> None
            let vertical = function
                | "top" -> Some (Style.OriginPercent 0.0)
                | "bottom" -> Some (Style.OriginPercent 100.0)
                | "center" -> Some center
                | _ -> None
            let measure token =
                match parseLengthFromString token with
                | Some (Length (v, "%")) -> Some (Style.OriginPercent v)
                | Some length -> Units.resolve selfCtx length |> Option.map Style.OriginPixels
                | None -> None
            let pair x y =
                match (horizontal x |> Option.orElseWith (fun () -> measure x)),
                      (vertical y |> Option.orElseWith (fun () -> measure y)) with
                | Some ox, Some oy -> Some (ox, oy)
                | _ ->
                    match horizontal y, vertical x with
                    | Some ox, Some oy -> Some (ox, oy)
                    | _ -> None
            match get "transform-origin" with
            | None | Some (Keyword "50% 50%") -> None
            | Some origin ->
                match splitTopLevelWhitespace (valueToString origin) with
                | [x] ->
                    match horizontal x |> Option.orElseWith (fun () -> measure x) with
                    | Some ox -> Some (ox, center)
                    | None -> vertical x |> Option.map (fun oy -> center, oy)
                | [x; y] -> pair x y
                | [x; y; z] ->
                    // Only the horizontal and vertical components affect 2D transforms.
                    match measure z with
                    | Some (Style.OriginPixels _) -> pair x y
                    | _ -> None
                | _ -> None

        Filter =
            match get "filter" with
            | Some (Keyword "none") -> None
            | Some (Keyword filterText) ->
                // A <filter-value-list> (Filter Effects 1 §5): each function node of the value's
                // component tree; an omitted amount is the function's default.
                let amount (args: ComponentValue list list) (defaultValue: float) =
                    match args with
                    | [] -> Some defaultValue
                    | [ [ cv ] ] -> CssParser.componentNumberOrFraction cv
                    | _ -> None
                let filterFunction (name: string) (args: ComponentValue list list) : Style.FilterFunction list option =
                    let one f defaultValue = amount args defaultValue |> Option.map (fun v -> [ f v ])
                    match name with
                    | "grayscale" -> one Style.Grayscale 1.0
                    | "sepia" -> one Style.Sepia 1.0
                    | "brightness" -> one Style.Brightness 1.0
                    | "contrast" -> one Style.Contrast 1.0
                    | "saturate" -> one Style.Saturate 1.0
                    | "invert" -> one Style.Invert 1.0
                    | "opacity" -> one Style.Opacity 1.0
                    | "blur" ->
                        match args with
                        | [] -> Some [ Style.Blur 0.0 ]
                        | [ [ cv ] ] ->
                            CssParser.componentLength cv |> Option.bind (Units.resolve ctx) |> Option.map (fun v -> [ Style.Blur v ])
                        | _ -> None
                    | "hue-rotate" ->
                        match args with
                        | [] -> Some [ Style.HueRotate 0.0 ]
                        | [ [ cv ] ] -> CssParser.componentAngleDegrees cv |> Option.map (fun v -> [ Style.HueRotate v ])
                        | _ -> None
                    // Valid, not drawn.
                    | "drop-shadow" -> Some []
                    | _ -> None
                let rec functions (cvs: ComponentValue list) (acc: Style.FilterFunction list) =
                    match cvs with
                    | [] -> Some acc
                    | CvWhitespace :: rest -> functions rest acc
                    | CvUrl _ :: rest -> functions rest acc
                    | CvFunction (name, args) :: rest ->
                        match filterFunction name (CssParser.functionArguments args) with
                        | Some fs -> functions rest (acc @ fs)
                        | None -> None
                    | _ -> None
                match functions (CssParser.componentsOfText filterText) [] with
                | Some [] | None -> None
                | Some fs -> Some fs
            | _ -> None

        BackdropFilter =
            match get "backdrop-filter" with
            | Some (Keyword "none") -> None
            | Some (Keyword _) -> Some []  // Stub: parse but no rendering
            | _ -> None

        MixBlendMode =
            match get "mix-blend-mode" with
            | Some (Keyword s) when List.contains s ["normal"; "multiply"; "screen"; "overlay"; "darken"; "lighten"; "color-dodge"; "color-burn"; "hard-light"; "soft-light"; "difference"; "exclusion"; "hue"; "saturation"; "color"; "luminosity"] -> Some s
            | _ -> None
        PlaceholderColor = None

        // CSS Transitions
        Transition =
            match get "transition" with
            | Some (Keyword "none") -> None
            | Some (Keyword transitionText) ->
                // <single-transition># (CSS Transitions 1 §2.5), read from the component tree:
                // in each layer the first time is the duration, the second the delay; one
                // easing function; one property name (all when omitted).
                let time (cv: ComponentValue) =
                    match cv with
                    | CvDimension (v, _, "s") -> Some (v * 1000.0)
                    | CvDimension (v, _, "ms") -> Some v
                    | _ -> None
                let easing (cv: ComponentValue) =
                    match cv with
                    | CvIdent "linear" -> Some Style.Linear
                    | CvIdent "ease" -> Some Style.Ease
                    | CvIdent "ease-in" -> Some Style.EaseIn
                    | CvIdent "ease-out" -> Some Style.EaseOut
                    | CvIdent "ease-in-out" -> Some Style.EaseInOut
                    | CvFunction ("cubic-bezier", args) ->
                        match CssParser.functionArguments args |> List.map (fun arg -> match arg with [ n ] -> CssParser.componentNumber n | _ -> None) with
                        | [ Some x1; Some y1; Some x2; Some y2 ] -> Some (Style.CubicBezier(x1, y1, x2, y2))
                        | _ -> None
                    // Step and piecewise-linear easings are not drawn as such: linear.
                    | CvIdent ("step-start" | "step-end") | CvFunction (("steps" | "linear"), _) -> Some Style.Linear
                    | _ -> None
                let single (cvs: ComponentValue list) : Style.Transition option =
                    let times = ResizeArray<float>()
                    let mutable timing = None
                    let mutable property = None
                    let mutable valid = true
                    for cv in cvs do
                        match cv with
                        | CvWhitespace -> ()
                        | _ ->
                            match time cv with
                            | Some t -> times.Add t
                            | None ->
                                match easing cv, cv with
                                | Some e, _ when timing.IsNone -> timing <- Some e
                                | None, CvIdent name when property.IsNone -> property <- Some name
                                | _ -> valid <- false
                    if not valid || times.Count > 2 then None
                    else
                        Some { Property = property |> Option.defaultValue "all"
                               Duration = (if times.Count > 0 then max 0.0 times.[0] else 0.0)
                               Timing = timing |> Option.defaultValue Style.Ease
                               Delay = (if times.Count > 1 then times.[1] else 0.0) }
                let layers = CssParser.functionArguments (CssParser.componentsOfText transitionText) |> List.map single
                if List.isEmpty layers || layers |> List.exists Option.isNone then None
                else Some (layers |> List.choose id)
            | _ -> None

        // Table Properties
        BorderCollapse =
            match get "border-collapse" with
            | Some (Keyword "separate") -> Some Style.Separate
            | Some (Keyword "collapse") -> Some Style.Collapse
            | _ -> None

        BorderSpacing =
            match get "border-spacing" with
            | Some (Length (v, _)) ->
                Some { Style.Horizontal = v; Style.Vertical = v }
            | Some (Keyword spacingStr) ->
                // Parse "5px" or "5px 10px"
                let parts = spacingStr.Split(' ')
                let parseSpacing (s: string) =
                    let cleaned = s.Replace("px", "").Trim()
                    match System.Double.TryParse(cleaned: string) with
                    | (true, v) -> v
                    | _ -> 0.0

                if parts.Length >= 2 then
                    Some {
                        Style.Horizontal = parseSpacing parts.[0]
                        Style.Vertical = parseSpacing parts.[1]
                    }
                elif parts.Length = 1 then
                    let spacing = parseSpacing parts.[0]
                    Some {
                        Style.Horizontal = spacing
                        Style.Vertical = spacing
                    }
                else
                    None
            | _ -> None

        TableLayout =
            match get "table-layout" with
            | Some (Keyword "auto") -> Some Style.TableAuto
            | Some (Keyword "fixed") -> Some Style.TableFixed
            | _ -> None

        VerticalAlign =
            match get "vertical-align" with
            | Some (Keyword "top") -> Some Style.Top
            | Some (Keyword "middle") -> Some Style.Middle
            | Some (Keyword "bottom") -> Some Style.Bottom
            | Some (Keyword "text-top") -> Some Style.TextTop
            | Some (Keyword "text-bottom") -> Some Style.TextBottom
            | Some (Keyword "baseline") -> Some Style.Baseline
            | Some (Keyword ("sub")) -> Some Style.Sub
            | Some (Keyword ("super" | "sup")) -> Some Style.Super
            | Some (Length (v, u)) -> Some (Style.VLength (v, u))
            | Some (Keyword s) ->
                // Percentage of line-height (rare); resolve against font-size as a fallback.
                if s.EndsWith("%") then
                    match System.Double.TryParse(s.Substring(0, s.Length - 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
                    | (true, p) -> Some (Style.VLength (p, "%"))
                    | _ -> None
                else None
            | _ -> None

        EmptyCells =
            match get "empty-cells" with
            | Some (Keyword "show") -> Some Style.Show
            | Some (Keyword "hide") -> Some Style.Hide
            | _ -> None

        CaptionSide =
            match get "caption-side" with
            | Some (Keyword "top") -> Some Style.CaptionTop
            | Some (Keyword "bottom") -> Some Style.CaptionBottom
            | _ -> None

        // Pseudo-element content
        Content = contentValue (get "content")

        // Outline (doesn't affect layout, rendered outside border)
        OutlineWidth = get "outline-width" |> Option.bind parseLength
        OutlineStyle =
            match get "outline-style" with
            | Some (Keyword s) when s <> "none" -> Some s
            | _ -> None
        OutlineColor =
            match get "outline-color" with
            | Some (Color (r, g, b, a)) -> Some (DrawOp.Color.rgba r g b a)
            | Some CurrentColor -> Some textColor  // Use the computed text color
            | _ -> None
        OutlineOffset = get "outline-offset" |> Option.bind parseLength

        // CSS Animations
        Animation = animationValue get

        // List styles
        ListStyleType =
            match get "list-style-type" with
            | Some (Keyword "disc") -> Some Style.Disc
            | Some (Keyword "circle") -> Some Style.Circle
            | Some (Keyword "square") -> Some Style.Square
            | Some (Keyword "none") -> Some Style.NoMarker
            | Some (Keyword "decimal") -> Some Style.Decimal
            | Some (Keyword "decimal-leading-zero") -> Some Style.DecimalLeadingZero
            | Some (Keyword "lower-alpha") -> Some Style.LowerAlpha
            | Some (Keyword "upper-alpha") -> Some Style.UpperAlpha
            | Some (Keyword "lower-roman") -> Some Style.LowerRoman
            | Some (Keyword "upper-roman") -> Some Style.UpperRoman
            | Some (Keyword "disclosure-closed") -> Some Style.DisclosureClosed
            | Some (Keyword "disclosure-open") -> Some Style.DisclosureOpen
            | _ -> None

        ListStylePosition =
            match get "list-style-position" with
            | Some (Keyword "inside") -> Some Style.Inside
            | Some (Keyword "outside") -> Some Style.Outside
            | _ -> None

        // Image/replaced element properties
        ObjectFit =
            match get "object-fit" with
            | Some (Keyword "fill") -> Some Style.ObjFill
            | Some (Keyword "contain") -> Some Style.ObjContain
            | Some (Keyword "cover") -> Some Style.ObjCover
            | Some (Keyword "none") -> Some Style.ObjNone
            | Some (Keyword "scale-down") -> Some Style.ObjScaleDown
            | _ -> None

        ObjectPosition =
            match get "object-position" with
            | Some (Keyword "center") -> Some (50.0, 50.0)
            | Some (Keyword "top") -> Some (50.0, 0.0)
            | Some (Keyword "bottom") -> Some (50.0, 100.0)
            | Some (Keyword "left") -> Some (0.0, 50.0)
            | Some (Keyword "right") -> Some (100.0, 50.0)
            | Some (Length (x, "%")) -> Some (x, 50.0)
            | _ -> None

        AspectRatio =
            match get "aspect-ratio" with
            | Some (Keyword "auto") -> None
            | Some (Length (ratio, "")) when ratio > 0.0 && ratio < System.Double.PositiveInfinity ->
                Some (ratio, 1.0)  // Single number like "1.5"
            | Some (Keyword s) when s.Contains("/") ->
                let parts = s.Split('/')
                if parts.Length = 2 then
                    match System.Double.TryParse(parts.[0].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture),
                          System.Double.TryParse(parts.[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
                    | (true, w), (true, h) when w > 0.0 && h > 0.0 && w < System.Double.PositiveInfinity && h < System.Double.PositiveInfinity -> Some (w, h)
                    | _ -> None
                else None
            | _ -> None

        Cursor = get "cursor" |> Option.bind (function Keyword k -> Some k | _ -> None)

        Resize =
            match get "resize" with
            | Some (Keyword r) when r = "none" || r = "both" || r = "horizontal" || r = "vertical" -> Some r
            | _ -> None

        TabSize =
            match get "tab-size" with
            | Some (Length (n, _)) -> Some (int n)
            | Some (Keyword s) ->
                match System.Int32.TryParse(s) with
                | (true, n) -> Some n
                | _ -> None
            | _ -> None

        UserSelect =
            match get "user-select" with
            | Some (Keyword s) when s = "auto" || s = "text" || s = "none" || s = "all" -> Some s
            | _ -> None

        PointerEvents =
            match get "pointer-events" with
            | Some (Keyword s) when Set.contains s supportedKeywordValues.["pointer-events"] -> Some s
            | _ -> None

        CaretColor =
            match get "caret-color" with
            | Some (Keyword "auto") -> None
            | Some v -> parseColor v
            | _ -> None

        AccentColor =
            match get "accent-color" with
            | Some (Keyword "auto") -> None
            | Some v -> parseColor v
            | _ -> None

        TouchAction =
            match get "touch-action" with
            | Some (Keyword s) when s = "auto" || s = "none" || s = "pan-x" || s = "pan-y" || s = "manipulation" -> Some s
            | _ -> None

        ScrollBehavior =
            match get "scroll-behavior" with
            | Some (Keyword s) when s = "auto" || s = "smooth" -> Some s
            | _ -> None

        OverscrollBehavior =
            match get "overscroll-behavior" with
            | Some (Keyword s) when s = "auto" || s = "contain" || s = "none" -> Some s
            | _ -> None

        Hyphens =
            match get "hyphens" with
            | Some (Keyword s) when s = "none" || s = "manual" || s = "auto" -> Some s
            | _ -> None

        Orphans =
            match get "orphans" with
            | Some (Length (n, _)) -> Some (int n)
            | Some (Keyword s) ->
                match System.Int32.TryParse(s) with
                | (true, n) -> Some n
                | _ -> None
            | _ -> None

        Widows =
            match get "widows" with
            | Some (Length (n, _)) -> Some (int n)
            | Some (Keyword s) ->
                match System.Int32.TryParse(s) with
                | (true, n) -> Some n
                | _ -> None
            | _ -> None

        Quotes =
            match get "quotes" with
            | Some (Keyword "none") -> Some "none"
            | Some (Keyword s) -> Some s
            | _ -> None

        ContentVisibility =
            match get "content-visibility" with
            | Some (Keyword s) when s = "visible" || s = "auto" || s = "hidden" -> Some s
            | _ -> None

        Direction =
            match get "direction" with
            | Some (Keyword s) when s = "ltr" || s = "rtl" -> Some s
            | _ -> None

        WritingMode =
            match get "writing-mode" with
            | Some (Keyword s) when s = "horizontal-tb" || s = "vertical-rl" || s = "vertical-lr" -> Some s
            | _ -> None

        TextOrientation =
            match get "text-orientation" with
            | Some (Keyword s) when s = "mixed" || s = "upright" || s = "sideways" -> Some s
            | _ -> None

        UnicodeBidi =
            match get "unicode-bidi" with
            | Some (Keyword s) when s = "normal" || s = "embed" || s = "isolate" || s = "bidi-override" || s = "isolate-override" || s = "plaintext" -> Some s
            | _ -> None

        Isolation =
            match get "isolation" with
            | Some (Keyword s) when s = "auto" || s = "isolate" -> Some s
            | _ -> None

        WillChange =
            match get "will-change" with
            | Some (Keyword s) -> Some s
            | _ -> None

        BackfaceVisibility =
            match get "backface-visibility" with
            | Some (Keyword s) when s = "visible" || s = "hidden" -> Some s
            | _ -> None

        ColorScheme =
            match get "color-scheme" with
            | Some (Keyword s) when s = "light" || s = "dark" || s = "normal" -> Some s
            | _ -> None

        Appearance =
            match get "appearance" with
            | Some (Keyword s) when s = "none" || s = "auto" -> Some s
            | _ -> None
    }

/// The longhands of a shorthand that held var() (PendingShorthand): substitute the
/// element's custom properties into the shorthand's text and expand it. A value that is invalid
/// after substitution makes the longhand unset (inherited, or its initial value).
let private resolveComputedPaint (parentComputed: Map<string, Value>) (computed: Map<string, Value>) : Map<string, Value> =
    let isCurrentColor = function
        | CurrentColor -> true
        | Keyword s -> s.Equals("currentcolor", System.StringComparison.OrdinalIgnoreCase)
        | _ -> false
    let computedPaint prop style =
        let inheritedColor () =
            Map.tryFind prop parentComputed |> Option.defaultValue initialValues.[prop]
        let substitute v =
            let value =
                match tryResolveValue (CssParser.normalizeComponents prop) None style v with
                | None | Some (Keyword "inherit") | Some (Keyword "unset") ->
                    inheritedColor ()
                | Some (Keyword "initial") -> initialValues.[prop]
                | Some resolved when prop = "color" && isCurrentColor resolved ->
                    inheritedColor ()
                | Some resolved -> resolved
            Map.add prop value style
        match Map.tryFind prop style with
        | Some ((WithUrlBase _ | Unresolved _) as v) -> substitute v
        | Some v when prop = "color" && isCurrentColor v -> Map.add prop (inheritedColor ()) style
        | _ -> style
    computed |> computedPaint "color" |> computedPaint "fill" |> computedPaint "stroke"

let resolvePendingShorthands (parentComputed: Map<string, Value>) (computed: Map<string, Value>) : Map<string, Value> =
    // A child inherits the computed paint, not a var() that can be rebound by
    // the child's custom properties. Invalid substitution falls back to the parent.
    let computed = resolveComputedPaint parentComputed computed
    let pendingShorthand = function
        | PendingShorthand (shorthand, tokens) -> Some (shorthand, tokens, None)
        | WithUrlBase (baseUrl, PendingShorthand (shorthand, tokens)) -> Some (shorthand, tokens, Some baseUrl)
        | _ -> None
    let pending = computed |> Map.filter (fun _ v -> (pendingShorthand v).IsSome)
    if pending.IsEmpty then computed
    else
        let expansions = System.Collections.Generic.Dictionary<string, MatchedDecl list>()
        let mutable result = computed
        for KeyValue(prop, value) in pending do
            let shorthand, tokens, baseUrl = (pendingShorthand value).Value
            // A per-element cache: one expansion per shorthand declaration.
            let key = shorthand + "\u0000" + (baseUrl |> Option.defaultValue "") + "\u0000" + CssParser.serializeComponentValues tokens
            let longhands =
                match expansions.TryGetValue key with
                | true, ds -> ds
                | _ ->
                    let ds =
                        match tryResolveValue (CssParser.normalizeComponents shorthand) baseUrl computed (Unresolved tokens) with
                        | None -> []
                        | Some value ->
                            let decl = { Property = shorthand; Value = value; Specificity = (0, 0, 0, 0)
                                         Order = 0; Important = false; LayerOrder = -1; Origin = Author }
                            expandShorthandWithReset decl |> List.collect expandShorthand
                    expansions.[key] <- ds
                    ds
            let unset () =
                if Set.contains prop inheritedProperties then Map.tryFind prop parentComputed
                else Map.tryFind prop initialValues
            let resolved =
                match longhands |> List.tryFind (fun d ->
                    physicalLogicalProperty (Map.tryFind "direction" computed = Some (Keyword "rtl")) d.Property = prop) with
                | Some d ->
                    match d.Value with
                    | Keyword "initial" -> Map.tryFind prop initialValues
                    | Keyword "inherit" -> Map.tryFind prop parentComputed
                    | v -> Some v
                | None -> unset ()
            result <-
                match resolved with
                | Some v -> Map.add prop v result
                | None -> Map.remove prop result
        result

let resolvePendingShorthandsFor (cascaded: Map<string, Value>) (parentComputed: Map<string, Value>) (computed: Map<string, Value>) : Map<string, Value> =
    let mutable hasPending = false
    for KeyValue(_, v) in cascaded do
        if not hasPending && hasPendingShorthandValue v then hasPending <- true
    if not hasPending then resolveComputedPaint parentComputed computed
    else resolvePendingShorthands parentComputed computed

/// CSS Fonts 4 §2.5: the computed value of `font-size` is an absolute length, and that is what
/// descendants inherit. Left as specified (`1.8em`, `150%`), every descendant re-resolved it
/// against its parent's already scaled size: h1 > span > span drew at 16 * 1.8^4 px.
/// `ctx.FontSize` is the parent's font size.
let canonicalizeFontSize (ctx: Units.Context) (computed: Map<string, Value>) : Map<string, Value> =
    match Map.tryFind "font-size" computed with
    | None
    | Some (Length (_, "px")) -> computed
    | Some raw ->
        let px = resolveFontSizePx ctx (Some (resolveVar computed raw))
        Map.add "font-size" (Length (px, "px")) computed

/// Compute final style for element (returns computed values map)
/// CSS2.1 §10.8.1: a `line-height` given as a `<length>` or `<percentage>` computes to an
/// absolute length at the element where it is specified, and that absolute value is what
/// descendants inherit. Only a unitless `<number>` inherits as a factor (re-resolved per
/// element). We canonicalize %/font-relative line-heights to an absolute `px` in the computed
/// map so inheritance carries the absolute, matching browsers. `normal`, unitless, and `px`
/// are left untouched.
let canonicalizeLineHeight (ctx: Units.Context) (computed: Map<string, Value>) : Map<string, Value> =
    match Map.tryFind "line-height" computed with
    | None -> computed
    | Some raw ->
        let lh = match raw with
                 | Unresolved _ | WithUrlBase _ -> resolveVarFor "line-height" computed raw
                 | Keyword s -> CssParser.parseValue s
                 | other -> other
        match lh with
        | Keyword _ -> computed                 // normal / unrecognized — keep
        | Length (_, "") -> computed            // unitless factor — keep
        | Length (_, "px") -> computed          // already absolute
        | Calc expr ->
            let fs = resolveFontSizePx ctx (Map.tryFind "font-size" computed |> Option.map (resolveVar computed))
            match Units.evalCalcTypedWithPercentageBase (Some fs) { ctx with FontSize = fs } expr with
            | Some (v, Units.CalcNumberValue) -> Map.add "line-height" (Length (v, "")) computed
            | Some (px, Units.CalcLengthPercentageValue) -> Map.add "line-height" (Length (px, "px")) computed
            | _ -> computed
        | _ ->
            // Element's own font-size (em in font-size is vs parent = ctx.FontSize).
            let fs = resolveFontSizePx ctx (Map.tryFind "font-size" computed |> Option.map (resolveVar computed))
            let absPx = Units.resolveWithPercentageBase (Some fs) { ctx with FontSize = fs } lh
            match absPx with
            | Some px -> Map.add "line-height" (Length (px, "px")) computed
            | None -> computed

let computeElementStyle (ctx: Units.Context) (stylesheet: StyleSheet) (elem: Element) (parentComputed: Map<string, Value>) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) : Map<string, Value> =
    // Only elements are selector subjects. Anonymous text starts with an empty
    // cascade, so its computed style has inherited values and otherwise initials.
    let cascaded =
        match elem with
        | Dom.Element _ ->
            let sheetDecls = matchRules stylesheet elem interactiveState siblingCtx matchCtx ctx.ViewportWidth ctx.ViewportHeight
            cascade (sheetDecls @ elementDeclarations elem)
        | _ -> Map.empty

    // 4. Apply inheritance and initial values
    let tagName = Dom.Node.tagName elem
    let registrations = extractCustomPropertyRegistrations stylesheet
    computeStyleWithRegistrations ctx registrations cascaded parentComputed tagName (Some elem)
    |> resolvePendingShorthands parentComputed |> canonicalizeFontSize ctx |> canonicalizeLineHeight ctx

/// Compute style with unit resolution
let computeElementStyleResolved (ctx: Units.Context) (stylesheet: StyleSheet) (elem: Element) (parentComputed: Map<string, Value>) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) : Style.Style * Map<string, Value> =
    let computed = computeElementStyle ctx stylesheet elem parentComputed interactiveState siblingCtx matchCtx
    let style = valueToStyle ctx computed
    (style, computed)

let private internComputedStyle cache ctx computed =
    styleCacheIntern cache ctx computed (fun () ->
        match cache.ByInputs with
        | TracedInputs (wRef, _) ->
            let w = wRef.Value
            w.Conversions <- w.Conversions + 1
        | PlainInputs _ -> ()
        valueToStyle ctx computed)

/// Compute style with caching for style sharing (reduces memory by deduplicating identical styles)
let computeElementStyleCached (ctx: Units.Context) (stylesheet: StyleSheet) (elem: Element) (parentComputed: Map<string, Value>) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) (cache: StyleCache) : Style.Style * Map<string, Value> =
    let computed = computeElementStyle ctx stylesheet elem parentComputed interactiveState siblingCtx matchCtx
    let (shared, style) = internComputedStyle cache ctx computed
    (style, shared)

/// Compute style with dirty tracking (only recomputes if element changed)
let computeElementStyleTracked (ctx: Units.Context) (stylesheet: StyleSheet) (elem: Element) (parentComputed: Map<string, Value>) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) (state: StyleState) (path: int list) : Style.Style * Map<string, Value> =
    let key = makeElementKey elem path
    match state.TryGetCached(key) with
    | Some style ->
        // Return cached style (computed map not available, return empty - caller should cache if needed)
        (style, Map.empty)
    | None ->
        let computed = computeElementStyle ctx stylesheet elem parentComputed interactiveState siblingCtx matchCtx
        let style = valueToStyle ctx computed
        state.Update(key, style)
        (style, computed)

/// Compute style with both caching and dirty tracking
let computeElementStyleOptimized (ctx: Units.Context) (stylesheet: StyleSheet) (elem: Element) (parentComputed: Map<string, Value>) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) (cache: StyleCache) (state: StyleState) (path: int list) : Style.Style * Map<string, Value> =
    let key = makeElementKey elem path
    match state.TryGetCached(key) with
    | Some style ->
        (style, Map.empty)
    | None ->
        let computed = computeElementStyle ctx stylesheet elem parentComputed interactiveState siblingCtx matchCtx
        let (shared, style) = internComputedStyle cache ctx computed
        state.Update(key, style)
        (style, shared)

let private matchesPseudoElement pseudoElem matchesSubject selector =
    match pseudoElementSubject pseudoElem selector with
    | Some subject -> matchesSubject subject
    | None -> false

/// Extract pseudo-element style for ::before or ::after
/// The pseudo-element's style and its computed values (a percentage inset stays a
/// percentage there, for layout to resolve against the containing block).
let computePseudoElementStyleResolved (ctx: Units.Context) (stylesheet: StyleSheet) (parentComputed: Map<string, Value>) (pseudoElem: CssParser.PseudoElement) (matchesSubject: Selector -> bool) : (Style.Style * Map<string, Value>) option =
    // Match rules where selector has the target pseudo-element
    let pseudoDecls =
        flattenRules ctx.ViewportWidth ctx.ViewportHeight stylesheet
        |> List.mapi (fun ruleIdx rule ->
            rule.Selectors
            |> List.tryPick (fun selector ->
                if matchesPseudoElement pseudoElem matchesSubject selector then
                    let spec = specificity selector
                    Some (rule.Declarations |> List.mapi (fun declIdx decl ->
                        {
                            Property = decl.Property
                            Value = decl.Value
                            Specificity = spec
                            Order = ruleIdx * 1000 + declIdx
                            Important = decl.Important
                            LayerOrder = -1
                            Origin = Author
                        }))
                else None)
            |> Option.defaultValue [])
        |> List.concat

    if List.isEmpty pseudoDecls then
        None
    else
        let cascaded = cascade pseudoDecls
        // Pseudo-elements are inline by default (like span)
        let computed = computeStyle cascaded parentComputed "span" None |> resolvePendingShorthands parentComputed
        let style = valueToStyle ctx computed
        // Only generate pseudo-element if content property is set
        match style.Content with
        | Some Style.ContentNone | None -> None
        | Some _ -> Some (style, computed)

let computePseudoElementStyle (ctx: Units.Context) (stylesheet: StyleSheet) (elem: Element) (parentComputed: Map<string, Value>) (pseudoElem: CssParser.PseudoElement) : Style.Style option =
    computePseudoElementStyleResolved ctx stylesheet parentComputed pseudoElem (matches elem None None None) |> Option.map fst

type private PseudoCandidateRule = {
    Rule: CssParser.Rule
    Selectors: (CssParser.Selector * CssParser.Selector) list
    OrderBase: int
    LayerOrder: int
}

type private PseudoElementIndex = {
    ContentSubjects: System.Collections.Generic.Dictionary<SelectorKey, CssParser.Selector[]>
    ById: System.Collections.Generic.Dictionary<string, PseudoCandidateRule[]>
    ByClass: System.Collections.Generic.Dictionary<string, PseudoCandidateRule[]>
    ByTag: System.Collections.Generic.Dictionary<string, PseudoCandidateRule[]>
    ByAttr: System.Collections.Generic.Dictionary<string, PseudoCandidateRule[]>
    ByRoot: PseudoCandidateRule[]
    Universal: PseudoCandidateRule[]
    HasContentUniversal: bool
    HasContentAttr: bool
    HasContentRoot: bool
    HasByAttr: bool
}

let private pseudoElementIndexCache =
    System.Collections.Generic.Dictionary<obj, ((CssParser.PseudoElement * float * float * MediaEnvironment) * PseudoElementIndex) list>(HashIdentity.Reference)

let mutable private pseudoBeforeL1 : (obj * float * float * int * PseudoElementIndex) option = None
let mutable private pseudoAfterL1 : (obj * float * float * int * PseudoElementIndex) option = None

/// Pre-filtered index of ONLY the rules touching `pseudoElem` (top-level and grouped alike),
/// plus a subject index restricted to rules that declare `content`.
let private pseudoElementIndexFor (indexed: IndexedStylesheet) (pseudoElem: CssParser.PseudoElement) (viewportWidth: float) (viewportHeight: float) =
    let envVer = mediaEnvironmentVersion
    let l1Hit =
        match pseudoElem with
        | CssParser.Before ->
            match pseudoBeforeL1 with
            | Some (idxObj, vw, vh, ev, pIdx)
                when obj.ReferenceEquals(idxObj, box indexed) && vw = viewportWidth && vh = viewportHeight && ev = envVer ->
                Some pIdx
            | _ -> None
        | CssParser.After ->
            match pseudoAfterL1 with
            | Some (idxObj, vw, vh, ev, pIdx)
                when obj.ReferenceEquals(idxObj, box indexed) && vw = viewportWidth && vh = viewportHeight && ev = envVer ->
                Some pIdx
            | _ -> None
        | _ -> None
    match l1Hit with
    | Some pIdx -> pIdx
    | None ->
    let key = (pseudoElem, viewportWidth, viewportHeight, currentMediaEnvironment)
    let index = lock pseudoElementIndexCache (fun () ->
        let built =
            match pseudoElementIndexCache.TryGetValue (box indexed) with
            | true, built -> built
            | _ -> []
        match built |> List.tryFind (fun (builtFor, _) -> builtFor = key) with
        | Some (_, index) -> index
        | None ->
            let itemOrderStride = 100000
            let ruleOrderStride = 1000
            let grouped = groupedRuleIndexFor indexed viewportWidth viewportHeight itemOrderStride ruleOrderStride
            let contentByKey = System.Collections.Generic.Dictionary<SelectorKey, ResizeArray<CssParser.Selector>>()
            let seenContentSubj = System.Collections.Generic.HashSet<CssParser.Selector>()
            let byIdRa = System.Collections.Generic.Dictionary<string, ResizeArray<PseudoCandidateRule>>(System.StringComparer.Ordinal)
            let byClassRa = System.Collections.Generic.Dictionary<string, ResizeArray<PseudoCandidateRule>>(System.StringComparer.Ordinal)
            let byTagRa = System.Collections.Generic.Dictionary<string, ResizeArray<PseudoCandidateRule>>(System.StringComparer.Ordinal)
            let byAttrRa = System.Collections.Generic.Dictionary<string, ResizeArray<PseudoCandidateRule>>(System.StringComparer.Ordinal)
            let byRootRa = ResizeArray<PseudoCandidateRule>()
            let universalRa = ResizeArray<PseudoCandidateRule>()
            let addBucket (dict: System.Collections.Generic.Dictionary<string, ResizeArray<PseudoCandidateRule>>) (k: string) (item: PseudoCandidateRule) =
                match dict.TryGetValue k with
                | true, ra -> ra.Add item
                | _ ->
                    let ra = ResizeArray<PseudoCandidateRule>()
                    ra.Add item
                    dict.[k] <- ra
            let toDict (src: System.Collections.Generic.Dictionary<string, ResizeArray<PseudoCandidateRule>>) =
                let dst = System.Collections.Generic.Dictionary<string, PseudoCandidateRule[]>(System.StringComparer.Ordinal)
                for KeyValue(k, ra) in src do dst.[k] <- ra.ToArray()
                dst
            let visitRule orderBase layerOrder (rule: CssParser.Rule) =
                let pseudoPairs = ResizeArray<CssParser.Selector * CssParser.Selector>()
                let hasContent = rule.Declarations |> List.exists (fun d -> d.Property = "content")
                for sel in rule.Selectors do
                    match pseudoElementSubject pseudoElem sel with
                    | Some subj ->
                        pseudoPairs.Add(sel, subj)
                        if hasContent && seenContentSubj.Add subj then
                            for sk in getSelectorKeys sel do
                                match contentByKey.TryGetValue sk with
                                | true, ra -> ra.Add subj
                                | _ ->
                                    let ra = ResizeArray<CssParser.Selector>()
                                    ra.Add subj
                                    contentByKey.[sk] <- ra
                    | None -> ()
                if pseudoPairs.Count > 0 then
                    let cand = {
                        Rule = rule
                        Selectors = List.ofSeq pseudoPairs
                        OrderBase = orderBase
                        LayerOrder = layerOrder
                    }
                    let seenKeys = System.Collections.Generic.HashSet<SelectorKey>()
                    for sel, _ in cand.Selectors do
                        for sk in getSelectorKeys sel do
                            if seenKeys.Add sk then
                                match sk with
                                | IdKey id -> addBucket byIdRa id cand
                                | ClassKey cls -> addBucket byClassRa cls cand
                                | TagKey tag -> addBucket byTagRa tag cand
                                | AttrKey attr -> addBucket byAttrRa attr cand
                                | RootKey -> byRootRa.Add cand
                                | UniversalKey -> universalRa.Add cand
            for i = 0 to indexed.PseudoRules.Length - 1 do
                let ir = indexed.PseudoRules.[i]
                visitRule (ir.OrderSlot * ruleOrderStride) -1 ir.Rule
            for i = 0 to grouped.PseudoPositions.Length - 1 do
                let g = grouped.Rules.[grouped.PseudoPositions.[i]]
                visitRule g.OrderBase (Option.defaultValue -1 g.LayerOrder) g.Rule
            let contentSubjects = System.Collections.Generic.Dictionary<SelectorKey, CssParser.Selector[]>()
            let mutable hasContentUniversal = false
            let mutable hasContentAttr = false
            let mutable hasContentRoot = false
            for KeyValue(sk, ra) in contentByKey do
                contentSubjects.[sk] <- ra.ToArray()
                match sk with
                | UniversalKey -> hasContentUniversal <- true
                | AttrKey _ -> hasContentAttr <- true
                | RootKey -> hasContentRoot <- true
                | _ -> ()
            let index = {
                ContentSubjects = contentSubjects
                ById = toDict byIdRa
                ByClass = toDict byClassRa
                ByTag = toDict byTagRa
                ByAttr = toDict byAttrRa
                ByRoot = byRootRa.ToArray()
                Universal = universalRa.ToArray()
                HasContentUniversal = hasContentUniversal
                HasContentAttr = hasContentAttr
                HasContentRoot = hasContentRoot
                HasByAttr = byAttrRa.Count > 0
            }
            if pseudoElementIndexCache.Count >= 64 && not (pseudoElementIndexCache.ContainsKey(box indexed)) then
                pseudoElementIndexCache.Clear()
            pseudoElementIndexCache.[box indexed] <- (key, index) :: List.truncate 7 built
            index)
    match pseudoElem with
    | CssParser.Before -> pseudoBeforeL1 <- Some (box indexed, viewportWidth, viewportHeight, envVer, index)
    | CssParser.After -> pseudoAfterL1 <- Some (box indexed, viewportWidth, viewportHeight, envVer, index)
    | _ -> ()
    index

/// The style of an element's ::backdrop (CSS Position 4 §2.1: the box under an element in the
/// top layer). Unlike ::before and ::after it needs no `content`, and it inherits from nothing
/// (its parent style is the initial one). None when no rule gives the element one.
let computeBackdropStyle (ctx: Units.Context) (indexed: IndexedStylesheet) (elem: Element) : Style.Style option =
    let seen = System.Collections.Generic.HashSet<int>()
    let topLevel = ResizeArray<IndexedRule>()
    for r in indexed.PseudoRules do
        if seen.Add r.RuleIndex then topLevel.Add r
    let topLevelSorted = List.ofSeq topLevel |> List.sortBy (fun r -> r.RuleIndex)
    let grouped = groupedRuleIndexFor indexed ctx.ViewportWidth ctx.ViewportHeight 100000 1000
    let rules = ResizeArray<CssParser.Rule>()
    for r in topLevelSorted do rules.Add r.Rule
    for pos in grouped.PseudoPositions do rules.Add grouped.Rules.[pos].Rule
    let declarations =
        rules
        |> Seq.mapi (fun ruleIdx (rule: CssParser.Rule) ->
            rule.Selectors
            |> List.tryPick (fun selector ->
                if matchesPseudoElement CssParser.Backdrop (matches elem None None None) selector then
                    let spec = specificity selector
                    Some (rule.Declarations |> List.mapi (fun declIdx decl ->
                        { Property = decl.Property; Value = decl.Value; Specificity = spec
                          Order = ruleIdx * 1000 + declIdx; Important = decl.Important; LayerOrder = -1; Origin = Author }))
                else None)
            |> Option.defaultValue [])
        |> List.concat
    if List.isEmpty declarations then None
    else
        let computed = computeStyle (cascade declarations) initialValues "div" None |> resolvePendingShorthands initialValues
        Some (valueToStyle ctx computed)

/// The declarations of the rules giving `elem` the pseudo-element (in cascade order), or None
/// when `requireContent` and none declares `content` (a ::before / ::after without it has no box).
let private pseudoElementDeclsIndexed (requireContent: bool) (ctx: Units.Context) (indexed: IndexedStylesheet) (elem: Element) (pseudoElem: CssParser.PseudoElement) (matchesSubject: Selector -> bool) : MatchedDecl list option =
    let pIdx = pseudoElementIndexFor indexed pseudoElem ctx.ViewportWidth ctx.ViewportHeight
    let elemAttrs =
        match elem with
        | Dom.Element (_, _, attrs, _) -> attrs
        | _ -> []
    let elemId = htmlAttr "id" elem
    let elemClassStr = htmlAttr "class" elem
    let classes =
        match elemClassStr with
        | Some cls when cls <> "" -> classTokens cls
        | _ -> [||]
    let rawTag = Dom.Node.tagName elem
    let mutable tagUpper = false
    for i = 0 to rawTag.Length - 1 do
        let c = rawTag.[i]
        if c >= 'A' && c <= 'Z' then tagUpper <- true
    let elemTag = if tagUpper then rawTag.ToLowerInvariant() else rawTag
    let isRoot = elemTag = "html"
    let hasContentForKey sk =
        match pIdx.ContentSubjects.TryGetValue sk with
        | true, subjects ->
            let mutable hit = false
            let mutable i = 0
            while not hit && i < subjects.Length do
                if matchesSubject subjects.[i] then hit <- true
                i <- i + 1
            hit
        | _ -> false
    let canHaveContent =
        not requireContent ||
        (pIdx.ContentSubjects.Count > 0 &&
         ((pIdx.HasContentUniversal && hasContentForKey UniversalKey)
          || hasContentForKey (TagKey elemTag)
          || (isRoot && pIdx.HasContentRoot && hasContentForKey RootKey)
          || (match elemId with Some id -> hasContentForKey (IdKey id) | None -> false)
          || (classes.Length > 0 && (classes |> Array.exists (fun c -> hasContentForKey (ClassKey c))))
          || (pIdx.HasContentAttr && (elemAttrs |> List.exists (fun (k, _) -> hasContentForKey (AttrKey (k.ToLowerInvariant())))))))
    if not canHaveContent then None else
    let seenOrders = System.Collections.Generic.HashSet<int>()
    let out = ResizeArray<MatchedDecl>()
    let mutable foundContent = false
    let evalBucket (bucket: PseudoCandidateRule[]) =
        for i = 0 to bucket.Length - 1 do
            let cand = bucket.[i]
            if seenOrders.Add cand.OrderBase then
                let matched =
                    cand.Selectors |> List.tryFind (fun (_, subj) -> matchesSubject subj)
                match matched with
                | Some (fullSel, _) ->
                    let spec = specificity fullSel
                    for d in preparedRuleDeclarations indexed Author cand.OrderBase cand.LayerOrder spec cand.Rule do
                        if d.Property = "content" then foundContent <- true
                        out.Add d
                | None -> ()
    match elemId with
    | Some id ->
        match pIdx.ById.TryGetValue id with
        | true, bucket -> evalBucket bucket
        | _ -> ()
    | None -> ()
    if classes.Length > 0 then
        for i = 0 to classes.Length - 1 do
            match pIdx.ByClass.TryGetValue classes.[i] with
            | true, bucket -> evalBucket bucket
            | _ -> ()
    match pIdx.ByTag.TryGetValue elemTag with
    | true, bucket -> evalBucket bucket
    | _ -> ()
    if pIdx.HasByAttr then
        for attrName, _ in elemAttrs do
            match pIdx.ByAttr.TryGetValue (attrName.ToLowerInvariant()) with
            | true, bucket -> evalBucket bucket
            | _ -> ()
    if isRoot && pIdx.ByRoot.Length > 0 then
        evalBucket pIdx.ByRoot
    if pIdx.Universal.Length > 0 then
        evalBucket pIdx.Universal
    if requireContent && not foundContent then None
    elif out.Count = 0 then None
    else Some (List.ofSeq out)

type private PseudoStyleCacheEntry = {
    Indexed: obj
    Pseudo: CssParser.PseudoElement
    ParentMap: Map<string, Value>
    UsesFullParent: bool
    Ctx: Units.Context
    Decls: MatchedDecl list
    Result: (Style.Style * Map<string, Value>) option
}

let private pseudoStyleCache =
    System.Collections.Generic.Dictionary<int, PseudoStyleCacheEntry list>()

let computePseudoElementStyleIndexedResolved (ctx: Units.Context) (indexed: IndexedStylesheet) (elem: Element) (parentComputed: Map<string, Value>) (pseudoElem: CssParser.PseudoElement) (matchesSubject: Selector -> bool) : (Style.Style * Map<string, Value>) option =
    match pseudoElementDeclsIndexed true ctx indexed elem pseudoElem matchesSubject with
    | None -> None
    | Some pseudoDecls ->
        let usesFullParent =
            pseudoDecls |> List.exists (fun d ->
                match d.Value with
                | Keyword "inherit" | Keyword "unset" | Keyword "revert" -> true
                | _ -> false)
        let parentKey =
            if usesFullParent then parentComputed
            else inheritedLayerOf indexed.CustomProperties parentComputed
        let firstOrder = match pseudoDecls with d :: _ -> d.Order | [] -> 0
        let h =
            ((((((System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(box indexed) * 397)
                 ^^^ hash pseudoElem) * 397)
               ^^^ System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(box parentKey)) * 397)
             ^^^ (pseudoDecls.Length * 131 + firstOrder)) * 397
            ^^^ contextHash ctx
        let cached =
            lock pseudoStyleCache (fun () ->
                match pseudoStyleCache.TryGetValue h with
                | true, entries ->
                    entries
                    |> List.tryFind (fun e ->
                        obj.ReferenceEquals(e.Indexed, box indexed)
                        && e.Pseudo = pseudoElem
                        && e.UsesFullParent = usesFullParent
                        && obj.ReferenceEquals(e.ParentMap, parentKey)
                        && e.Ctx = ctx
                        && e.Decls = pseudoDecls)
                    |> Option.map (fun e -> e.Result)
                | _ -> None)
        match cached with
        | Some res -> res
        | None ->
            let cascaded = cascadeExpanded pseudoDecls
            let computed = computeStyle cascaded parentComputed "span" None |> resolvePendingShorthands parentComputed
            let style = valueToStyle ctx computed
            let res =
                match style.Content with
                | Some Style.ContentNone | None -> None
                | Some _ -> Some (style, computed)
            let entry = {
                Indexed = box indexed
                Pseudo = pseudoElem
                ParentMap = parentKey
                UsesFullParent = usesFullParent
                Ctx = ctx
                Decls = pseudoDecls
                Result = res
            }
            lock pseudoStyleCache (fun () ->
                if pseudoStyleCache.Count >= 2048 && not (pseudoStyleCache.ContainsKey h) then
                    pseudoStyleCache.Clear()
                let existing = match pseudoStyleCache.TryGetValue h with true, l -> l | _ -> []
                pseudoStyleCache.[h] <- entry :: List.truncate 7 existing)
            res

/// The color ::placeholder rules give an input's or textarea's placeholder (CSS Pseudo 4 §4.2;
/// it inherits from the element), or None when no rule declares one.
let placeholderColorIndexed (ctx: Units.Context) (indexed: IndexedStylesheet) (elem: Element) (parentComputed: Map<string, Value>) (matchesSubject: Selector -> bool) =
    match pseudoElementDeclsIndexed false ctx indexed elem CssParser.Placeholder matchesSubject with
    | Some decls when decls |> List.exists (fun d -> d.Property = "color") ->
        let computed = computeStyle (cascadeExpanded decls) parentComputed "span" None |> resolvePendingShorthands parentComputed
        Some (valueToStyle ctx computed).Color
    | _ -> None

let computePseudoElementStyleIndexed (ctx: Units.Context) (indexed: IndexedStylesheet) (elem: Element) (parentComputed: Map<string, Value>) (pseudoElem: CssParser.PseudoElement) : Style.Style option =
    computePseudoElementStyleIndexedResolved ctx indexed elem parentComputed pseudoElem (matches elem None None None) |> Option.map fst

// ============================================================================
// Indexed Style Computation (uses pre-built index for faster matching)
// ============================================================================

let cascadeIndexedElementTraced trace (ctx: Units.Context) (indexed: IndexedStylesheet) elem interactiveState siblingCtx matchCtx containers =
    match elem with
    | Dom.Element _ ->
        let sheetDecls =
            matchElementArmsIndexedUsing trace indexed elem interactiveState siblingCtx matchCtx
                ctx.ViewportWidth ctx.ViewportHeight containers
        match elementDeclarations elem with
        | [] -> cascadeOnBase indexed.ElementBase sheetDecls
        | localDecls -> cascadeOnBase indexed.ElementBase (sheetDecls @ expandDeclarations localDecls)
    | _ -> Map.empty

/// The longhands the author rules of an element's own tree and its style attribute declare,
/// each with whether a declaration of it is !important. A shadow host's :host rules lose to
/// these for normal declarations and win for !important ones (CSS Scoping 3, the context step
/// of the cascade); they win over UA defaults either way.
let authorDeclaredIndexed (ctx: Units.Context) (indexed: IndexedStylesheet) elem interactiveState siblingCtx matchCtx containers : Map<string, bool> =
    match elem with
    | Dom.Element _ ->
        let sheetDecls =
            matchElementArmsIndexedUsing None indexed elem interactiveState siblingCtx matchCtx
                ctx.ViewportWidth ctx.ViewportHeight containers
        let decls = sheetDecls @ expandDeclarations (elementDeclarations elem)
        decls
        |> List.fold (fun (acc: Map<string, bool>) (d: MatchedDecl) ->
            if d.Origin <> Author then acc
            else
                let important = d.Important || (match Map.tryFind d.Property acc with Some i -> i | None -> false)
                Map.add d.Property important acc) Map.empty
    | _ -> Map.empty

let cascadeIndexedElement ctx indexed elem interactiveState siblingCtx matchCtx containers =
    cascadeIndexedElementTraced None ctx indexed elem interactiveState siblingCtx matchCtx containers

/// Compute style using indexed stylesheet (faster for large stylesheets)
let computeElementStyleIndexed (ctx: Units.Context) (indexed: IndexedStylesheet) (elem: Element) (parentComputed: Map<string, Value>) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) (containers: ContainerInfo list) : Map<string, Value> =
    let cascaded = cascadeIndexedElement ctx indexed elem interactiveState siblingCtx matchCtx containers
    let tagName = Dom.Node.tagName elem
    computeStyleWithRegistrations ctx indexed.CustomProperties cascaded parentComputed tagName (Some elem)
    |> resolvePendingShorthandsFor cascaded parentComputed |> canonicalizeFontSize ctx |> canonicalizeLineHeight ctx

/// Compute style with indexed matching and unit resolution
let computeElementStyleIndexedResolved (ctx: Units.Context) (indexed: IndexedStylesheet) (elem: Element) (parentComputed: Map<string, Value>) (interactiveState: MutableDom.InteractiveState option) (siblingCtx: SiblingContext option) (matchCtx: MatchContext option) (containers: ContainerInfo list) : Style.Style * Map<string, Value> =
    let computed = computeElementStyleIndexed ctx indexed elem parentComputed interactiveState siblingCtx matchCtx containers
    let style = valueToStyle ctx computed
    (style, computed)

/// Compute style with indexed matching and style caching
let private elemHasPresentationalAttr (tagName: string) (elem: Element) : bool =
    match elem with
    | Dom.Element (_, _, attrs, _) ->
        let checkOlLiType = tagName = "ol" || tagName = "li"
        let rec loop = function
            | [] -> false
            | (name: string, _) :: rest ->
                let hit =
                    match name.ToLowerInvariant() with
                    | "align" | "bgcolor" | "border" | "cellpadding"
                    | "cellspacing" | "height" | "popover" | " popover-open"
                    | "valign" | "width" -> true
                    | "type" -> checkOlLiType
                    | _ -> false
                if hit then true else loop rest
        loop attrs
    | _ -> false

let resolveCascadedCached (ctx: Units.Context) (indexed: IndexedStylesheet) (elem: Element) (parentComputed: Map<string, Value>) (cache: StyleCache) (cascaded: Map<string, Value>) =
    let tagName = Dom.Node.tagName elem
    let hasPresentational = elemHasPresentationalAttr tagName elem
    let mutable hasPending = false
    let mutable readsBoxContext = false
    let mutable readsViewport = false
    let mutable readsNonInherited = parentComputed.IsEmpty
    let mutable ch = cascaded.Count
    for KeyValue(prop, value) in cascaded do
        if hasPendingShorthandValue value then
            hasPending <- true
            readsNonInherited <- true
        elif not readsNonInherited then
            match value with
            | Keyword "inherit" ->
                if prop.StartsWith(logicalCascadePrefix, System.StringComparison.Ordinal)
                   || (not (Set.contains prop inheritedProperties)
                       && not (prop.StartsWith("--", System.StringComparison.Ordinal))) then
                    readsNonInherited <- true
            | _ -> ()
        if not readsBoxContext && valueReadsLayoutBoxContext value then readsBoxContext <- true
        if not readsViewport && valueReadsViewportUnits value then readsViewport <- true
        if not hasPresentational then
            ch <- ((ch * 397) ^^^ hash prop) * 397 ^^^ fastValueHash value
    let parentLayer, parentReadsBox, parentReadsViewport =
        inheritedLayerInfo indexed.CustomProperties parentComputed
    let needsFullParent = readsNonInherited
    let keyParent = if needsFullParent then parentComputed else parentLayer
    let readsBoxContext = readsBoxContext || hasPresentational || needsFullParent || parentReadsBox
    let readsViewport = readsViewport || hasPresentational || needsFullParent || parentReadsViewport
    let effectiveCtx =
        if readsBoxContext && readsViewport then ctx
        else
            { ctx with
                ViewportWidth = if readsViewport then ctx.ViewportWidth else 0.0
                ViewportHeight = if readsViewport then ctx.ViewportHeight else 0.0
                ContainingWidth = if readsBoxContext then ctx.ContainingWidth else None
                ContainingHeight = if readsBoxContext then ctx.ContainingHeight else None
                PositionedContainingSize = if readsBoxContext then ctx.PositionedContainingSize else ValueNone
                QueryContainerWidth = if readsBoxContext then ctx.QueryContainerWidth else None
                QueryContainerHeight = if readsBoxContext then ctx.QueryContainerHeight else None }
    let computeShared () =
        let computed =
            computeStyleFromLayer effectiveCtx indexed.CustomProperties cascaded parentComputed parentLayer tagName (Some elem)
            |> resolvePendingShorthandsFor cascaded parentComputed |> canonicalizeFontSize effectiveCtx |> canonicalizeLineHeight effectiveCtx
        let (shared, style) = internComputedStyle cache effectiveCtx computed
        if not hasPresentational && not hasPending && not parentComputed.IsEmpty then
            recordDerivedInheritedLayer indexed.CustomProperties parentLayer (hasHtmlUaDefaults (Some elem)) tagName cascaded shared
        (shared, style)
    let (shared, style) =
        // Presentational attributes are also an input; such elements are computed every time.
        if hasPresentational then
            match cache.ByInputs with
            | TracedInputs (wRef, _) ->
                let w = wRef.Value
                w.PresentationalBypasses <- w.PresentationalBypasses + 1
            | PlainInputs _ -> ()
            computeShared ()
        else
            let key =
                computeStyleKeyWithHash
                    keyParent
                    indexed.CustomProperties
                    (uaDefaultsKey (hasHtmlUaDefaults (Some elem)) tagName)
                    cascaded
                    effectiveCtx
                    ch
            match cache.ByInputs with
            | PlainInputs table ->
                match table.TryGetValue key with
                | true, result -> result
                | _ ->
                    let result = computeShared ()
                    table.[key] <- result
                    result
            | TracedInputs (wRef, table) ->
                let w = wRef.Value
                let traced = { Key = key; WorkRef = wRef }
                match table.TryGetValue traced with
                | true, result ->
                    w.InputHits <- w.InputHits + 1
                    result
                | _ ->
                    w.InputMisses <- w.InputMisses + 1
                    let result = computeShared ()
                    table.[traced] <- result
                    result
    (style, shared)

let computeElementStyleIndexedCached ctx indexed elem parentComputed interactiveState siblingCtx matchCtx cache containers =
    let cascaded = cascadeIndexedElement ctx indexed elem interactiveState siblingCtx matchCtx containers
    resolveCascadedCached ctx indexed elem parentComputed cache cascaded
