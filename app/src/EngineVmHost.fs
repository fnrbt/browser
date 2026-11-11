/// Synchronous, non-reentrant host services for the FCS-compiled document engine.
/// Only scalar values and immutable byte-chain IDs cross this boundary; a session owns
/// decoded image handles for one VM document. No callback executes VM code.
module App.EngineVmHost

open System
open System.Collections.Generic
open Rbt.Renderer.Types

module Wire = Browser.VmWire
module Buffers = Browser.SharedMemory

type Session() =
    let images = Dictionary<int, Framebuffer>()
    let imageUrls = Dictionary<string, int>(StringComparer.Ordinal)
    member _.Images = images
    member _.ImageUrls = imageUrls
    member _.ResolveImage(handle: int) : obj =
        match images.TryGetValue handle with
        | true, framebuffer -> box framebuffer
        | _ -> failwithf "VM image handle %d does not belong to this document" handle
    interface IDisposable with
        member _.Dispose() =
            imageUrls.Clear()
            images.Clear()

let mutable private current: Session option = None
let mutable private nextImageId = 0

let withSession (session: Session) (callback: unit -> 'T) : 'T =
    if current.IsSome then failwith "Reentrant VM document host query"
    current <- Some session
    try callback ()
    finally current <- None

let private session () =
    match current with
    | Some session -> session
    | None -> failwith "VM host query outside a document call"

let private makeChain (bytes: byte[]) =
    if bytes.Length = 0 then 0
    else
        let segment = Buffers.createOwnedImmutableBuffer bytes
        Buffers.createImmutableBufferChain [segment]

let private fetchChain (url: string) =
    let segments, _, effectiveUrl = Browser.NetworkService.fetchByteSegmentsWithEffectiveUrl url
    let ids = ResizeArray<int>()
    try
        for segment in segments do
            if segment.Count > 0 then
                ids.Add(Buffers.createOwnedImmutableBufferSlice segment.Array segment.Offset segment.Count)
        Buffers.createImmutableBufferChain ids, effectiveUrl
    with _ ->
        for id in ids do Buffers.releaseImmutableBuffer id |> ignore
        reraise()

let private fontSpec (reader: Wire.Reader) =
    let count = Wire.readInt reader
    if count < 0 || count > 1024 then failwith "Invalid VM font family count"
    let families = [ for _ in 1 .. count -> Wire.readString reader ]
    let size = Wire.readFloat reader
    let weight = Wire.readInt reader
    let italic = Wire.readBool reader
    families, size, weight, italic

let private styleFor families size weight italic =
    { Browser.Style.Style.defaults with
        FontFamily = families
        FontSize = size
        FontWeight = Browser.Style.Weight weight
        FontStyle = if italic then Browser.Style.Italic else Browser.Style.NormalStyle }

/// Called from the registered managed primitive. The request chain is consumed here;
/// an optional fetched body chain belongs to the VM after the response is returned.
let private query (requestChain: int) : int =
    let bytes =
        try
            match Buffers.readImmutableBufferChain requestChain with
            | Some bytes -> bytes
            | None -> failwithf "Missing VM query chain %d" requestChain
        finally Buffers.releaseImmutableBufferChain requestChain |> ignore
    let mutable offset = 0
    let reader : Wire.Reader =
        { Byte = fun () ->
            if offset >= bytes.Length then failwith "Truncated VM query"
            let value = int bytes.[offset]
            offset <- offset + 1
            value }
    let response = ResizeArray<byte>()
    let writer : Wire.Writer = { Byte = fun value -> response.Add(byte value) }
    let text value = writer.Byte 1; Wire.writeString writer value
    let failure value = writer.Byte 2; Wire.writeString writer value
    let number value = writer.Byte 3; Wire.writeFloat writer value
    let success () = writer.Byte 9
    try
        match reader.Byte() with
        | 1 ->
            let baseUrl, reference = Wire.readString reader, Wire.readString reader
            text (Browser.UrlService.resolve baseUrl reference)
        | 2 ->
            let url = Wire.readString reader
            let bodyChain, effectiveUrl = fetchChain url
            writer.Byte 10
            Wire.writeInt writer bodyChain
            Wire.writeString writer effectiveUrl
        | 3 ->
            let families, size, weight, italic = fontSpec reader
            let value = Browser.FontCache.measureTextForStyle (styleFor families size weight italic) (Wire.readString reader)
            number value
        | 4 ->
            let families, size, weight, italic = fontSpec reader
            let metrics = Browser.FontCache.metricsForStyle (styleFor families size weight italic)
            writer.Byte 4
            Wire.writeFloat writer metrics.Ascender
            Wire.writeFloat writer metrics.Descender
            Wire.writeFloat writer metrics.LineGap
            Wire.writeFloat writer metrics.UnitsPerEm
        | 5 ->
            let families, size, weight, italic = fontSpec reader
            let glyphs = Browser.FontCache.glyphsForStyle (styleFor families size weight italic) (Wire.readString reader)
            writer.Byte 5
            Wire.writeInt writer glyphs.Length
            for glyph in glyphs do
                Wire.writeFloat writer glyph.XOffset
                Wire.writeFloat writer glyph.Advance
                Wire.writeInt writer glyph.Cluster
        | 6 ->
            let families, size, weight, italic = fontSpec reader
            let textValue = Wire.readString reader
            let x, y = Wire.readFloat reader, Wire.readFloat reader
            match Browser.FontCache.shapeForRendering families size weight italic textValue x y with
            | None -> failure "No font available for text shaping"
            | Some shaped ->
                writer.Byte 6
                Wire.writeInt writer shaped.GlyphIds.Length
                for i in 0 .. shaped.GlyphIds.Length - 1 do
                    let gx, gy = shaped.Positions.[i]
                    Wire.writeInt writer (int shaped.GlyphIds.[i])
                    Wire.writeFloat writer gx
                    Wire.writeFloat writer gy
                Wire.writeFloat writer shaped.TotalAdvance
                Wire.writeString writer shaped.UsedFontFamily
                Wire.writeBool writer shaped.SyntheticBold
        | 7 ->
            let url = Wire.readString reader
            match Browser.ImageLoader.loadImage url with
            | Error reason -> failure reason
            | Ok framebuffer ->
                let owner = session()
                let handle =
                    match owner.ImageUrls.TryGetValue url with
                    | true, id ->
                        owner.Images.[id] <- framebuffer
                        id
                    | _ ->
                        let id = Threading.Interlocked.Increment(&nextImageId)
                        if id <= 0 then failwith "VM image handle space exhausted"
                        owner.ImageUrls.[url] <- id
                        owner.Images.[id] <- framebuffer
                        id
                writer.Byte 7
                Wire.writeInt writer handle
                Wire.writeInt writer framebuffer.W
                Wire.writeInt writer framebuffer.H
        | 8 ->
            let url = Wire.readString reader
            match Browser.ImageLoader.getImageSizeForLayout url with
            | Some (width, height) ->
                writer.Byte 8
                Wire.writeInt writer width
                Wire.writeInt writer height
            | None ->
                match Browser.ImageLoader.loadImage url with
                | Ok framebuffer ->
                    writer.Byte 8
                    Wire.writeInt writer framebuffer.W
                    Wire.writeInt writer framebuffer.H
                | Error reason -> failure reason
        | 9 ->
            let url = Wire.readString reader
            let family = Wire.readString reader
            let weight = Wire.readInt reader
            let italic = Wire.readBool reader
            let bytes, _ = Browser.NetworkService.fetchBytesWithContentType url
            Browser.FontCache.registerWebFont family weight italic bytes
            success()
        | tag -> failwithf "Unknown VM host query tag %d" tag
        if offset <> bytes.Length then failwith "Trailing VM query bytes"
    with ex ->
        response.Clear()
        failure ex.Message
    makeChain (response.ToArray())

let install () =
    let jit = Js.Program.ensureJitInitialized()
    Js.Compile.Compile.registerManagedPrimitiveI32ArgI32ResultBuiltin1 jit "browser_engine_query"
        (Js.Compile.Compile.DomUnaryDelegate(fun chain -> int64 (query (int chain))))
