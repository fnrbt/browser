/// Core domain types for the adblock system.
/// Discriminated unions make illegal filter states unrepresentable.
module Browser.AdblockFilter

/// Resource types that network filters can target
type ResourceType =
    | Script
    | Image
    | Stylesheet
    | Font
    | Media
    | XmlHttpRequest
    | SubDocument
    | Websocket
    | Other

/// How a network filter pattern matches URLs
type NetworkPattern =
    | PlainPattern of string
    | WildcardPattern of parts: string list       // "foo*bar" -> ["foo"; "bar"]
    | RegexPattern of string                       // Raw regex text (compiled lazily)
    | DomainAnchor of domain: string * pathPattern: string option  // ||domain^/path

/// Options that constrain when a network filter applies
type FilterOptions = {
    ResourceTypes: Set<ResourceType> option        // None = all types
    Domains: (string * bool) list                  // (domain, isInclude)
    ThirdParty: bool option                        // None = any, Some true = 3rd-party only
    MatchCase: bool
    Important: bool
}

/// A single network filter rule (block or exception)
type NetworkFilter = {
    Pattern: NetworkPattern
    Options: FilterOptions
    IsException: bool               // @@-prefixed
    RawText: string
    TokensForIndex: string list     // Pre-extracted for indexing
}

/// A single cosmetic filter rule (element hiding)
type CosmeticFilter = {
    Domains: (string * bool) list   // Empty = global
    SelectorText: string
    IsException: bool               // #@# rules
}

/// Collection of parsed filters, partitioned by type
type FilterSet = {
    NetworkFilters: NetworkFilter list
    NetworkExceptions: NetworkFilter list
    CosmeticFilters: CosmeticFilter list
    CosmeticExceptions: CosmeticFilter list
}

module FilterSet =
    let empty = {
        NetworkFilters = []
        NetworkExceptions = []
        CosmeticFilters = []
        CosmeticExceptions = []
    }
