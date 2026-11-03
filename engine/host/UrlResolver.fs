/// URL resolution utilities using System.Uri
module Browser.UrlResolver

open System

/// Resolve a relative URL against a base URL.
/// Returns the resolved absolute URL, or the relative URL unchanged if resolution fails.
let resolve (baseUrl: string) (relativeUrl: string) : string =
    if String.IsNullOrWhiteSpace(baseUrl) then relativeUrl
    elif String.IsNullOrWhiteSpace(relativeUrl) then baseUrl
    else
        try
            let baseUri = Uri(baseUrl, UriKind.Absolute)
            let resolved = Uri(baseUri, relativeUrl)
            resolved.AbsoluteUri
        with _ ->
            relativeUrl

/// Check if a URL uses http:// or https:// scheme
let isHttpUrl (url: string) : bool =
    url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
    || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)

/// Check if a URL has any scheme (is absolute)
let isAbsoluteUrl (url: string) : bool =
    Uri.IsWellFormedUriString(url, UriKind.Absolute)
