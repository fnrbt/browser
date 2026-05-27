/// Load and cache iframe documents
module Browser.IframeLoader

open System.Collections.Concurrent

/// Result of loading an iframe document
type IframeDocument = {
    Dom: Dom.Node
    Css: string
}

type IframeCache = ConcurrentDictionary<string, Result<IframeDocument, string>>

let private cache = IframeCache()

/// Maximum iframe nesting depth to prevent infinite recursion
let maxNestingDepth = 3

/// Extract CSS text from <style> elements in a DOM tree
let rec extractStyleText (node: Dom.Node) : string list =
    match node with
    | Dom.Text _ -> []
    | Dom.Comment _ -> []
    | Dom.Element (tag, _, _, children) ->
        if tag = "style" then
            // Get text content from style element
            let styleText =
                children
                |> List.choose (function
                    | Dom.Text t -> Some t
                    | _ -> None)
                |> String.concat "\n"
            [styleText]
        else
            children |> List.collect extractStyleText

/// Extract href values from <link rel="stylesheet"> elements in a DOM tree.
/// Skips links with the `disabled` attribute (per the HTML5 spec, a disabled
/// link element is not in the "obtain a resource" path until something
/// removes the attribute — typically a dark-mode toggle script).
let rec extractLinkedStylesheets (node: Dom.Node) : string list =
    match node with
    | Dom.Text _ -> []
    | Dom.Comment _ -> []
    | Dom.Element (tag, _, attrs, children) ->
        if tag = "link" then
            let isDisabled = attrs |> List.exists (fun (k, _) -> k = "disabled")
            let rel = attrs |> List.tryFind (fun (k, _) -> k = "rel") |> Option.map snd
            let href = attrs |> List.tryFind (fun (k, _) -> k = "href") |> Option.map snd
            match isDisabled, rel, href with
            | false, Some r, Some h when r.ToLowerInvariant().Contains("stylesheet") -> [h]
            | _ -> []
        else
            children |> List.collect extractLinkedStylesheets

/// Load HTML document from URL or file path
let loadDocument (url: string) : Result<IframeDocument, string> =
    let loader (urlKey: string) : Result<IframeDocument, string> =
        try
            printfn "Loading iframe document: %s" urlKey

            let content = HttpFetch.fetchString urlKey

            // Parse HTML to DOM
            let dom = HtmlParser.parse content

            // Extract CSS from <style> elements
            let cssText = extractStyleText dom |> String.concat "\n"

            printfn "Iframe document loaded: %s (CSS: %d chars)" urlKey cssText.Length
            Ok { Dom = dom; Css = cssText }
        with ex ->
            Error $"Failed to load iframe document {urlKey}: {ex.Message}"

    cache.GetOrAdd(url, System.Func<string, Result<IframeDocument, string>>(loader))

/// Clear the iframe cache (useful for testing)
let clearCache () =
    cache.Clear()
