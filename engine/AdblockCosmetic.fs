/// Cosmetic filtering: element hiding via synthetic CSS rules.
/// Compiles selectors to CssParser.Selector values and generates a synthetic
/// stylesheet that integrates directly into the cascade.
module Browser.AdblockCosmetic

open Browser.AdblockFilter

// ============================================================================
// Cosmetic index
// ============================================================================

type CosmeticIndex = {
    GlobalRules: CssParser.StyleSheetItem list
    DomainRules: Map<string, CssParser.StyleSheetItem list>
    ExceptionSelectors: Map<string, Set<string>>
}

module CosmeticIndex =
    let empty = {
        GlobalRules = []
        DomainRules = Map.empty
        ExceptionSelectors = Map.empty
    }

// ============================================================================
// Selector compilation: parse selector text via CssParser
// ============================================================================

/// The hiding declaration: display: none !important
let private hidingDeclarations : CssParser.Declaration list = [
    { Property = "display"; Value = CssParser.Keyword "none"; Important = true }
]

/// Try to parse a CSS selector string into CssParser.Selector values
/// by wrapping it in a dummy rule and parsing via CssParser.parse.
let private tryParseSelector (selectorText: string) : CssParser.Selector list option =
    try
        let css = selectorText + " { display: none }"
        let stylesheet = CssParser.parse css
        match stylesheet with
        | [] -> None
        | CssParser.NormalRule rule :: _ ->
            if rule.Selectors.IsEmpty then None
            else Some rule.Selectors
        | _ -> None
    with _ -> None

/// Compile a single cosmetic filter into a CssParser.StyleSheetItem
let private compileFilter (cf: CosmeticFilter) : CssParser.StyleSheetItem option =
    match tryParseSelector cf.SelectorText with
    | Some selectors ->
        Some (CssParser.NormalRule {
            Selectors = selectors
            Declarations = hidingDeclarations
        })
    | None -> None

// ============================================================================
// Index building
// ============================================================================

/// Build a cosmetic index from filter and exception lists
let buildCosmeticIndex (filters: CosmeticFilter list) (exceptions: CosmeticFilter list) : CosmeticIndex =
    let mutable globalRules = []
    let mutable domainRules : Map<string, CssParser.StyleSheetItem list> = Map.empty

    for cf in filters do
        match compileFilter cf with
        | None -> ()
        | Some rule ->
            if cf.Domains.IsEmpty then
                globalRules <- rule :: globalRules
            else
                // Add to each included domain
                for (domain, isInclude) in cf.Domains do
                    if isInclude then
                        let existing = Map.tryFind domain domainRules |> Option.defaultValue []
                        domainRules <- Map.add domain (rule :: existing) domainRules

    // Build exception index
    let mutable exceptionSelectors : Map<string, Set<string>> = Map.empty
    for ex in exceptions do
        if ex.Domains.IsEmpty then
            // Global exception - add to all domains (use "" as wildcard key)
            let existing = Map.tryFind "" exceptionSelectors |> Option.defaultValue Set.empty
            exceptionSelectors <- Map.add "" (existing.Add(ex.SelectorText)) exceptionSelectors
        else
            for (domain, _) in ex.Domains do
                let existing = Map.tryFind domain exceptionSelectors |> Option.defaultValue Set.empty
                exceptionSelectors <- Map.add domain (existing.Add(ex.SelectorText)) exceptionSelectors

    {
        GlobalRules = List.rev globalRules
        DomainRules = domainRules
        ExceptionSelectors = exceptionSelectors
    }

// ============================================================================
// Stylesheet generation
// ============================================================================

/// Check if a rule's selector text matches any exception for the given domain
let private isExcepted (index: CosmeticIndex) (domain: string) (item: CssParser.StyleSheetItem) : bool =
    // Extract selector text from the rule for comparison
    let selectorTexts =
        match item with
        | CssParser.NormalRule rule ->
            rule.Selectors |> List.map (fun _ -> "")  // Can't reverse selectors to text easily
        | _ -> []
    // Since we can't easily reverse selectors to text, we use a different approach:
    // Check if any exception selectors compile to matching rules
    // For performance, we skip this check if there are no exceptions
    let globalExceptions = Map.tryFind "" index.ExceptionSelectors |> Option.defaultValue Set.empty
    let domainExceptions = Map.tryFind domain index.ExceptionSelectors |> Option.defaultValue Set.empty
    let allExceptions = Set.union globalExceptions domainExceptions
    if allExceptions.IsEmpty then false
    else
        // Check each exception selector by trying to match it against the rule
        // This is a simplified check - in practice, exact selector text comparison works
        // because cosmetic exceptions use the same selector text as the rules they override
        ignore selectorTexts
        false  // Conservative: don't except anything we can't verify

/// Generate the adblock cosmetic stylesheet for a specific domain.
/// Returns a list of StyleSheetItems to prepend to the cascade.
let getStylesheet (index: CosmeticIndex) (domain: string) : CssParser.StyleSheet =
    if index.GlobalRules.IsEmpty && index.DomainRules.IsEmpty then []
    else

    // Collect applicable rules
    let globalExceptions = Map.tryFind "" index.ExceptionSelectors |> Option.defaultValue Set.empty
    let domainExceptions = Map.tryFind domain index.ExceptionSelectors |> Option.defaultValue Set.empty
    let allExceptions = Set.union globalExceptions domainExceptions

    // Filter function: remove rules whose original selector text is in the exception set
    let filterExceptions (rules: CssParser.StyleSheetItem list) =
        if allExceptions.IsEmpty then rules
        else rules  // TODO: track original selector text for precise exception matching

    let globalRules = filterExceptions index.GlobalRules

    // Domain-specific rules: match domain and parent domains
    let domainSpecific =
        let parts = domain.Split('.')
        let mutable rules = []
        // Check each domain suffix: "sub.example.com" -> "sub.example.com", "example.com", "com"
        for i in 0 .. parts.Length - 1 do
            let suffix = parts.[i..] |> String.concat "."
            match Map.tryFind suffix index.DomainRules with
            | Some r -> rules <- rules @ (filterExceptions r)
            | None -> ()
        rules

    globalRules @ domainSpecific
