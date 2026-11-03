/// Load and cache iframe documents
module Browser.IframeLoader

open System.Collections.Concurrent

/// Result of loading an iframe document (defined on the VM side, where paint reads it)
type IframeDocument = Browser.PaintHost.IframeDocument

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
        elif tag = "template" then
            // A template's contents are inert; a <style> in a declarative shadow root
            // (<template shadowrootmode>) styles that root only. Applied to the document, MDN's
            // component styles (:host { display: contents }, *, :after, :before { ... }) hid its
            // home page below the header.
            []
        else
            children |> List.collect extractStyleText

/// Extract href values from <link rel="stylesheet"> elements in a DOM tree.
/// Skips links with the `disabled` attribute (per the HTML5 spec, a disabled
/// link element is not in the "obtain a resource" path until something
/// removes the attribute — typically a dark-mode toggle script).
/// Also skips links whose media attribute targets a non-screen medium
/// (e.g. `media="print"`) so print-only stylesheets don't bleed onto
/// screen output. hunicke.net's print.css hides #side with display:none.
let rec extractLinkedStylesheets (node: Dom.Node) : string list =
    let mediaMatchesScreen (m: string) =
        // Treat empty / "all" / anything containing "screen" as a match;
        // skip any media list whose elements don't include screen/all.
        let lower = m.ToLowerInvariant().Trim()
        if lower = "" then true
        else
            lower.Split([| ',' |])
            |> Array.map (fun part -> part.Trim())
            |> Array.exists (fun part ->
                part = "all" || part = "screen"
                || part.StartsWith("screen ")
                || part.StartsWith("(") // pure media-feature query, e.g. (min-width: ...)
                || part.StartsWith("only screen")
                || part.StartsWith("only all"))
    match node with
    | Dom.Text _ -> []
    | Dom.Comment _ -> []
    | Dom.Element (tag, _, attrs, children) ->
        if tag = "link" then
            let isDisabled = attrs |> List.exists (fun (k, _) -> k = "disabled")
            let rel = attrs |> List.tryFind (fun (k, _) -> k = "rel") |> Option.map snd
            let href = attrs |> List.tryFind (fun (k, _) -> k = "href") |> Option.map snd
            let media = attrs |> List.tryFind (fun (k, _) -> k = "media") |> Option.map snd
            let mediaOk =
                match media with
                | None -> true
                | Some m -> mediaMatchesScreen m
            match isDisabled, mediaOk, rel, href with
            | false, true, Some r, Some h when r.ToLowerInvariant().Contains("stylesheet") -> [h]
            | _ -> []
        elif tag = "template" then
            []   // inert template contents (see extractStyleText)
        else
            children |> List.collect extractLinkedStylesheets

/// The linked stylesheets with the media query each applies under: None when it applies to every
/// screen (no media attribute, or just "all" / "screen"), else the query, which the caller wraps
/// the sheet in. A media list that excludes the screen is left out as before.
/// docs.python.org: <link media="(prefers-color-scheme: dark)" href="pydoctheme_dark.css"> was
/// loaded unconditionally and the page drew dark.
let extractLinkedStylesheetsWithMedia (node: Dom.Node) : (string * string option) list =
    let rec collect (node: Dom.Node) : (string * string option) list =
        match node with
        | Dom.Element (tag, _, attrs, children) ->
            if tag = "link" then
                let href = attrs |> List.tryFind (fun (k, _) -> k = "href") |> Option.map snd
                match href with
                | Some h when extractLinkedStylesheets node = [ h ] ->
                    let media =
                        attrs |> List.tryFind (fun (k, _) -> k = "media") |> Option.map (fun (_, m) -> m.Trim())
                        |> Option.filter (fun m ->
                            let lower = m.ToLowerInvariant()
                            lower <> "" && lower <> "all" && lower <> "screen")
                    [ (h, media) ]
                | _ -> []
            elif tag = "template" then []
            else children |> List.collect collect
        | _ -> []
    collect node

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
