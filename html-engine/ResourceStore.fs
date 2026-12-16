/// The resources a document loads, as the engine sees them: images (decoded raster images by
/// handle, or SVG markup the engine renders itself), iframe documents, and the current frames the
/// host has drawn for canvas and video elements.
///
/// Layout and paint read only this store; they never ask the host. Looking up a URL the store
/// does not know records it as pending: that is the request. The host loads every pending URL
/// (`pendingImages`, `pendingDocuments`) and delivers each completion (`deliverImage`,
/// `deliverDocument`) at a defined point of a frame: before layout, and after paint, when the frame
/// is laid out and painted again if anything arrived (docs/ARCHITECTURE-BOUNDARY.md, "The seam").
/// A size that arrives late marks its image dirty at the next layout
/// (IncrementalLayout's images awaiting a size). Canvas and video frames are state the host sets
/// before paint. Paint puts image handles into DrawOp.ImageBitmap and never reads pixels.
module Browser.ResourceStore

open System.Collections.Generic

/// An iframe's document: its DOM, the text of its <style> sheets (or a pre-resolved sheet, which
/// VM documents supply) and its quirks mode.
type IframeDocument = {
    Dom: Dom.Node
    EffectiveUrl: string
    Css: string
    Sheet: CssParser.StyleSheet option
    QuirksMode: int
}

/// The source revision belongs to one delivered image, not its URL or paint size.
type SvgSourceState =
    | Markup of string
    | ParsedSvg of (Dom.Node * Cascade.IndexedStylesheet) option

type SvgSource = { mutable State: SvgSourceState }

type ImageState =
    | ImagePending
    /// A raster image the host decoded: an opaque handle and the intrinsic size.
    | ImageReady of DrawOp.ImageBitmap
    /// The unpainted markup or its parsed source, plus destination-independent intrinsic size.
    | SvgReady of source: SvgSource * size: (int * int) option
    | ImageFailed of string

/// What the host delivers for an image URL.
type ImageCompletion =
    /// The host decoded the response.
    | Decoded of DrawOp.ImageBitmap
    /// The host could not decode the response: its content type ("" when unknown) and its bytes as
    /// text. The engine decides whether it is an SVG document.
    | Undecoded of contentType: string * text: string
    | LoadFailed of string

type DocumentState =
    | DocumentPending
    | DocumentReady of IframeDocument
    | DocumentFailed of string

type Store = {
    Images: Dictionary<string, ImageState>
    /// Whether an SVG image had explicit px dimensions (true) vs viewBox-only ratio (false).
    ImagesExplicitSvgSize: Dictionary<string, bool>
    /// Absolute URL used when each image request was sent to the host.
    ImageUrls: Dictionary<string, string>
    Documents: Dictionary<string, DocumentState>
    /// Pending image URLs whose intrinsic size an <img> or video poster layout needed.
    /// Backgrounds and borders are read only by paint.
    PendingIntrinsicSizes: HashSet<string>
    /// Pending intrinsic reads, including every ancestor cached under the read's owning root.
    /// IDs only: retaining DOM nodes here would keep detached document trees alive.
    IntrinsicPaths: Dictionary<string, HashSet<int>>
    /// Reads outside the owning document's scoped layout cannot safely be evicted by ID.
    IntrinsicUnknown: HashSet<string>
    CanvasFrames: Dictionary<int, DrawOp.ImageBitmap>
    mutable CanvasFrameFallback: (int -> DrawOp.ImageBitmap option)
    mutable OnInstall: (unit -> unit)
    VideoFrames: Dictionary<int, DrawOp.ImageBitmap>
    /// Natural video dimensions; decoded paint frames may be downscaled.
    VideoSizes: Dictionary<int, int * int>
    /// Set for a host with no resources (the oracle): every lookup fails with this reason.
    Offline: string option
    /// The base URL the host resolved the store's URLs against (VM documents key by the URL as
    /// written); a different base starts the image and document entries over.
    mutable Base: string
}

let create () : Store =
    { Images = Dictionary(); ImagesExplicitSvgSize = Dictionary(); ImageUrls = Dictionary(); Documents = Dictionary(); CanvasFrames = Dictionary(); VideoFrames = Dictionary()
      CanvasFrameFallback = (fun _ -> None); OnInstall = ignore; VideoSizes = Dictionary()
      PendingIntrinsicSizes = HashSet(); IntrinsicPaths = Dictionary(); IntrinsicUnknown = HashSet()
      Offline = None; Base = "" }

/// A store in which every image and iframe fails with `reason`, and nothing is pending.
let offline (reason: string) : Store =
    { Images = Dictionary(); ImagesExplicitSvgSize = Dictionary(); ImageUrls = Dictionary(); Documents = Dictionary(); CanvasFrames = Dictionary(); VideoFrames = Dictionary()
      CanvasFrameFallback = (fun _ -> None); OnInstall = ignore; VideoSizes = Dictionary()
      PendingIntrinsicSizes = HashSet(); IntrinsicPaths = Dictionary(); IntrinsicUnknown = HashSet()
      Offline = Some reason; Base = "" }

let mutable private current : Store = create ()

/// Make `store` the one layout and paint read (a VM document installs its own at every entry).
let install (store: Store) =
    current <- store
    store.OnInstall ()

/// The root belongs only to the synchronous layout call; never persist it in a Store.
let mutable private layoutOwner: (Store * MutableDom.DomNode) option = None

let withLayoutOwner (store: Store) (root: MutableDom.DomNode) (run: unit -> 'a) : 'a =
    let previous = layoutOwner
    layoutOwner <- Some (store, root)
    try run ()
    finally layoutOwner <- previous

/// Only unscoped (managed/iframe) reads need the legacy DOM-node retry list. The VM's
/// owned pending reads invalidate ID paths on delivery instead of retaining DOM references.
let needsIntrinsicDirtyRetry (node: MutableDom.DomNode) =
    match layoutOwner with
    | Some (store, root) when obj.ReferenceEquals(store, current) ->
        let mutable ancestor = Some node
        let mutable owned = false
        while ancestor.IsSome && not owned do
            let item = ancestor.Value
            owned <- obj.ReferenceEquals(item, root)
            ancestor <- item.parent
        not owned
    | _ -> true
let installed () : Store = current

/// Forget every image and document (a new replay recording, a different base URL).
let clear (store: Store) =
    store.Images.Clear()
    store.ImagesExplicitSvgSize.Clear()
    store.ImageUrls.Clear()
    store.Documents.Clear()
    store.PendingIntrinsicSizes.Clear()
    store.IntrinsicPaths.Clear()
    store.IntrinsicUnknown.Clear()

/// Start over when the base URL the store's entries were resolved against changes.
let rebase (store: Store) (baseUrl: string) =
    if store.Base <> baseUrl then
        clear store
        store.Base <- baseUrl

/// The `<style>` texts of a document, in order. A template's contents are inert.
let rec extractStyleText (node: Dom.Node) : string list =
    match node with
    | Dom.Text _ -> []
    | Dom.Comment _ -> []
    | Dom.Element (tag, _, _, children) ->
        if tag = "style" then
            let styleText =
                children
                |> List.choose (function
                    | Dom.Text t -> Some t
                    | _ -> None)
                |> String.concat "\n"
            [ styleText ]
        elif tag = "template" then
            []
        else
            children |> List.collect extractStyleText

let parsedSvg (source: SvgSource) =
    match source.State with
    | ParsedSvg parsed -> parsed
    | Markup text ->
        let rec findSvg node =
            if Dom.Node.tagName node = "svg" then Some node
            else Dom.Node.children node |> List.tryPick findSvg
        let parsed =
            HtmlParser.parse text |> findSvg |> Option.map (fun root ->
                root, (extractStyleText root |> List.collect CssParser.parse |> Cascade.indexStylesheet))
        source.State <- ParsedSvg parsed
        parsed

let private isSpace (c: char) = c = ' ' || c = '\t' || c = '\n' || c = '\r' || c = '\f'

/// The attributes of the root `<svg>` tag (names lower-cased), or None when there is none.
let private svgRootAttributes (text: string) : (string * string) list option =
    let lower = text.ToLowerInvariant()
    let mutable start = -1
    let mutable at = lower.IndexOf("<svg")
    while at >= 0 && start < 0 do
        let after = at + 4
        if after >= lower.Length then at <- -1
        else
            let c = lower.[after]
            if c = '>' || c = '/' || isSpace c then start <- after
            else at <- lower.IndexOf("<svg", after)
    if start < 0 then None
    else
        let close = text.IndexOf('>', start)
        let finish = if close < 0 then text.Length else close
        let attrs = ResizeArray<string * string>()
        let mutable p = start
        while p < finish do
            while p < finish && (isSpace text.[p] || text.[p] = '/') do p <- p + 1
            let nameStart = p
            while p < finish && not (isSpace text.[p]) && text.[p] <> '=' && text.[p] <> '/' do p <- p + 1
            let name = text.Substring(nameStart, p - nameStart).ToLowerInvariant()
            while p < finish && isSpace text.[p] do p <- p + 1
            let mutable value = ""
            if p < finish && text.[p] = '=' then
                p <- p + 1
                while p < finish && isSpace text.[p] do p <- p + 1
                if p < finish && (text.[p] = '"' || text.[p] = '\'') then
                    let quote = text.[p]
                    let valueStart = p + 1
                    let valueEnd = text.IndexOf(quote, valueStart)
                    let valueEnd = if valueEnd < 0 || valueEnd > finish then finish else valueEnd
                    value <- text.Substring(valueStart, valueEnd - valueStart)
                    p <- valueEnd + 1
                else
                    let valueStart = p
                    while p < finish && not (isSpace text.[p]) do p <- p + 1
                    value <- text.Substring(valueStart, p - valueStart)
            if name <> "" then attrs.Add((name, value))
            elif p = nameStart then p <- p + 1
        Some (List.ofSeq attrs)

/// An SVG's intrinsic pixel size from its root <svg> tag: the width and height attributes when
/// both are unit-less or px, otherwise the viewBox extent. An <img src="*.svg"> derives its auto
/// dimension from it.
let svgIntrinsicSizeAndExplicit (svgText: string) : (int * int) option * bool =
    match svgRootAttributes svgText with
    | None -> None, false
    | Some attrs ->
        let find name = attrs |> List.tryPick (fun (k, v) -> if k = name then Some v else None)
        let px name =
            find name
            |> Option.bind (fun v ->
                match System.Double.TryParse(v.Trim().Replace("px", "")) with
                | true, n when n > 0.0 -> Some n
                | _ -> None)
        let viewBox () =
            find "viewbox"
            |> Option.bind Svg.parseViewBox
            |> Option.bind (fun vb -> if vb.Width > 0.0 && vb.Height > 0.0 then Some vb else None)
        match px "width", px "height" with
        | Some w, Some h -> Some (int (round w), int (round h)), true
        | Some w, None ->
            match viewBox () with
            | Some vb -> Some (int (round w), max 1 (int (round (w * vb.Height / vb.Width)))), true
            | None -> None, false
        | None, Some h ->
            match viewBox () with
            | Some vb -> Some (max 1 (int (round (h * vb.Width / vb.Height))), int (round h)), true
            | None -> None, false
        | None, None ->
            match viewBox () with
            | Some vb -> Some (int (round vb.Width), int (round vb.Height)), false
            | None -> None, false

let svgIntrinsicSize (svgText: string) : (int * int) option =
    fst (svgIntrinsicSizeAndExplicit svgText)

/// Whether a response the host could not decode is an SVG document: by its content type, or, when
/// that says nothing, by its first markup.
let isSvgResponse (contentType: string) (text: string) : bool =
    let kind = contentType.ToLowerInvariant()
    if kind.Contains("svg") then true
    elif kind <> "" && not (kind.Contains("xml")) && not (kind.StartsWith("text/plain"))
         && not (kind.StartsWith("application/octet-stream")) then false
    else
        let mutable first = 0
        while first < text.Length && (isSpace text.[first] || int text.[first] = 65279) do first <- first + 1
        let body = text.Substring(first)
        (body.StartsWith("<svg") || body.StartsWith("<?xml") || body.StartsWith("<!--") || body.StartsWith("<!DOCTYPE svg"))
        && body.Contains("<svg")

/// The state of an image. An unknown URL becomes pending: the host will load it.
let image (url: string) : ImageState =
    match current.Offline with
    | Some reason -> ImageFailed reason
    | None ->
        match current.Images.TryGetValue url with
        | true, state -> state
        | _ ->
            current.Images.[url] <- ImagePending
            ImagePending

/// The intrinsic size of an image, once it has arrived.
let imageSize (url: string) : (int * int) option =
    match image url with
    | ImageReady bitmap -> Some (bitmap.W, bitmap.H)
    | SvgReady (_, size) -> size
    | _ -> None

/// Walking parents at the pending sizing read preserves old paths after reparenting.
/// An unowned path is always a full-clear dependency, even if earlier owned paths exist.
let private noteIntrinsicSizeRead (url: string) (node: MutableDom.DomNode) =
    match layoutOwner with
    | Some (store, root) when obj.ReferenceEquals(store, current) ->
        let ids =
            match store.IntrinsicPaths.TryGetValue url with
            | true, existing -> existing
            | _ ->
                let created = HashSet<int>()
                store.IntrinsicPaths.[url] <- created
                created
        let seen = HashSet<int>()
        let mutable ancestor = Some node
        let mutable reachedRoot = false
        while ancestor.IsSome && not reachedRoot do
            let item = ancestor.Value
            if not (seen.Add item.id) then ancestor <- None
            else
                ids.Add item.id |> ignore
                reachedRoot <- obj.ReferenceEquals(item, root)
                if not reachedRoot then
                    match MutableDom.assignedSlot item with
                    | Some slot -> ancestor <- Some slot
                    | None -> ancestor <- item.parent
        if not reachedRoot then store.IntrinsicUnknown.Add url |> ignore
    | _ -> current.IntrinsicUnknown.Add url |> ignore

/// The intrinsic size that a replaced element's layout requested. Unlike paint and retry,
/// this lookup records that a pending response may change the box's dimensions.
let imageSizeAndExplicitForLayout (url: string) (node: MutableDom.DomNode) : (int * int) option * bool =
    match image url with
    | ImageReady bitmap -> Some (bitmap.W, bitmap.H), true
    | SvgReady (_, size) ->
        let hasExplicit =
            match current.ImagesExplicitSvgSize.TryGetValue url with
            | true, v -> v
            | _ -> false
        size, hasExplicit
    | ImagePending ->
        current.PendingIntrinsicSizes.Add url |> ignore
        noteIntrinsicSizeRead url node
        None, false
    | ImageFailed _ -> None, false

let imageSizeForLayout (url: string) (node: MutableDom.DomNode) : (int * int) option =
    fst (imageSizeAndExplicitForLayout url node)

/// A pending image's completion must invalidate layout if sizing read its unknown dimensions.
/// Delivery removes the dependency even when no VM document asks this question.
let pendingIntrinsicSize (store: Store) (url: string) =
    store.PendingIntrinsicSizes.Contains url

/// None means an unowned read (or missing attribution): preserve the old full clear.
/// Read before deliverImage removes the set from the store. The caller can consume it after removal.
let intrinsicEvictionPaths (store: Store) (url: string) : HashSet<int> option =
    if store.IntrinsicUnknown.Contains url then None
    else
        match store.IntrinsicPaths.TryGetValue url with
        | true, paths when paths.Count > 0 -> Some paths
        | _ -> None

/// The state of an iframe document. An unknown URL becomes pending: the host will load it.
let document (url: string) : DocumentState =
    match current.Offline with
    | Some reason -> DocumentFailed reason
    | None ->
        match current.Documents.TryGetValue url with
        | true, state -> state
        | _ ->
            current.Documents.[url] <- DocumentPending
            DocumentPending

/// The image URLs the host has yet to deliver.
let pendingImages (store: Store) : string list =
    store.Images.Keys |> Seq.toList
    |> List.filter (fun url -> match store.Images.[url] with ImagePending -> true | _ -> false)

/// The iframe document URLs the host has yet to deliver.
let pendingDocuments (store: Store) : string list =
    store.Documents.Keys |> Seq.toList
    |> List.filter (fun url -> match store.Documents.[url] with DocumentPending -> true | _ -> false)

let hasPending (store: Store) =
    (store.Images |> Seq.exists (fun entry -> match entry.Value with ImagePending -> true | _ -> false))
    || (store.Documents |> Seq.exists (fun entry -> match entry.Value with DocumentPending -> true | _ -> false))

/// A completed image load.
let deliverImage (store: Store) (url: string) (completion: ImageCompletion) =
    let state =
        match completion with
        | Decoded bitmap -> ImageReady bitmap
        | Undecoded (contentType, text) ->
            if isSvgResponse contentType text then
                let size, hasExplicit = svgIntrinsicSizeAndExplicit text
                store.ImagesExplicitSvgSize.[url] <- hasExplicit
                SvgReady ({ State = Markup text }, size)
            else ImageFailed "undecodable image"
        | LoadFailed reason -> ImageFailed reason
    store.Images.[url] <- state
    store.PendingIntrinsicSizes.Remove url |> ignore
    store.IntrinsicPaths.Remove url |> ignore
    store.IntrinsicUnknown.Remove url |> ignore

/// A completed iframe document load: the response text, which the engine parses.
let deliverDocument (store: Store) (url: string) (response: Result<string, string>) =
    let state =
        match response with
        | Ok html ->
            let dom = HtmlParser.parse html
            DocumentReady { Dom = dom; EffectiveUrl = url; Css = extractStyleText dom |> String.concat "\n"; Sheet = None; QuirksMode = 0 }
        | Error reason -> DocumentFailed reason
    store.Documents.[url] <- state

/// An iframe document the document prepared itself (VM documents parse their frames up front).
let deliverPreparedDocument (store: Store) (url: string) (prepared: Result<IframeDocument, string>) =
    store.Documents.[url] <-
        match prepared with
        | Ok frame -> DocumentReady frame
        | Error reason -> DocumentFailed reason

/// The host's current frames for canvas elements, by node; replaces the previous ones.
let setCanvasFrames (store: Store) (frames: (int * DrawOp.ImageBitmap) list) =
    store.CanvasFrames.Clear()
    for node, frame in frames do store.CanvasFrames.[node] <- frame

/// The host's latest decoded frames for video elements, by node; replaces the previous ones.
let setVideoFrames (store: Store) (frames: (int * DrawOp.ImageBitmap) list) =
    store.VideoFrames.Clear()
    for node, frame in frames do store.VideoFrames.[node] <- frame

let canvasFrame (node: int) : DrawOp.ImageBitmap option =
    match current.CanvasFrames.TryGetValue node with
    | true, frame -> Some frame
    | _ -> current.CanvasFrameFallback node

let videoFrame (node: int) : DrawOp.ImageBitmap option =
    match current.VideoFrames.TryGetValue node with
    | true, frame -> Some frame
    | _ -> None

/// Layout uses source dimensions, not the frame dimensions selected by the decoder.
let videoSize (node: int) =
    match current.VideoSizes.TryGetValue node with
    | true, size -> Some size
    | _ ->
        match videoFrame node with
        | Some frame when frame.W > 0 && frame.H > 0 -> Some (frame.W, frame.H)
        | _ -> None
