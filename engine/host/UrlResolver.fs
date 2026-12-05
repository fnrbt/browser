/// URL resolution for the .NET host: the URL Standard parser of engine/WhatwgUrl.fs, the one the
/// VM uses.
module Browser.UrlResolver

open System

/// Resolve a URL against a base URL (URL Standard). Returns the URL unchanged when there is no
/// base or it does not parse.
let resolve (baseUrl: string) (relativeUrl: string) : string =
    if String.IsNullOrWhiteSpace(baseUrl) then relativeUrl
    else Browser.WhatwgUrl.resolveOrKeep baseUrl relativeUrl

/// Check if a URL uses http:// or https:// scheme
let isHttpUrl (url: string) : bool =
    url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
    || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)

/// Whether the URL parses on its own (has a scheme).
let isAbsoluteUrl (url: string) : bool = Browser.WhatwgUrl.isAbsolute url
