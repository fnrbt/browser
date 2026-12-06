/// TextDecoder (Encoding §7.2): decodes bytes in any encoding of the standard (Encodings.fs),
/// streaming when asked (`{stream: true}`: what a chunk ends in the middle of waits for the
/// next call), with the encoding's byte order mark skipped unless ignoreBOM.
module Browser.DomImpl.TextDecoder

open Browser
open Browser.DomBindings
open Browser.DomBindings.Encodings

let receiver (value: JsValue) = JsInterop.tryShared<DecoderState> value

let private rangeError<'T> (message: string) : 'T =
    let globalObject = JsInterop.globalThis ()
    let reflect = JsInterop.get globalObject "Reflect"
    let args = JsInterop.newArray 1
    JsInterop.setIndex args 0 (JsInterop.ofString message)
    JsInterop.throwValue<'T>
        (Binding.callWith (JsInterop.get reflect "construct") reflect [ JsInterop.get globalObject "RangeError"; args ])

let private flag (options: JsValue) (name: string) =
    let kind = JsInterop.valueKind options
    kind >= 6 && kind <= 8 && JsInterop.toBoolean (JsInterop.get options name)

/// new TextDecoder(label, options): a RangeError for a label of no encoding, or of replacement.
let construct (label: string) (options: JsValue) : DecoderState =
    let name = nameOfLabel label
    if name = "" || name = "replacement" then
        rangeError<unit> ("Failed to construct 'TextDecoder': The encoding label provided ('" + label + "') is invalid.")
    newDecoder name (flag options "fatal") (flag options "ignoreBOM")

/// The encoding's name, lowercased.
let get_encoding (self: DecoderState) =
    let sb = System.Text.StringBuilder(self.Name.Length)
    for c in self.Name do
        sb.Append(if c >= 'A' && c <= 'Z' then char (int c + 32) else c) |> ignore
    sb.ToString()

let get_fatal (self: DecoderState) = self.Fatal
let get_ignoreBOM (self: DecoderState) = self.IgnoreBOM

/// decode(input, options): the bytes after what the last streaming call left over. Without
/// `stream` the stream ends here (an unfinished sequence is an error) and the next call starts
/// a new one. A fatal decoder throws a TypeError at an error.
let decode (self: DecoderState) (input: JsValue) (options: JsValue) : string =
    let bytes =
        if JsInterop.valueKind input <= 1 then [||]
        else
            match Files.bufferSourceBytes input with
            | Some b -> b
            | None ->
                Binding.typeError<byte[]>
                    "Failed to execute 'decode' on 'TextDecoder': The provided value is not of type '(ArrayBuffer or ArrayBufferView)'."
    let streaming = flag options "stream"
    let text =
        match decodeChunk self bytes (not streaming) with
        | Some text -> text
        | None ->
            self.BomSeen <- false
            Binding.typeError<string> ("The encoded data was not valid for encoding " + get_encoding self)
    let hasBomName = self.Name = "UTF-8" || self.Name = "UTF-16LE" || self.Name = "UTF-16BE"
    let text =
        if text.Length > 0 && not self.BomSeen then
            self.BomSeen <- true
            if hasBomName && not self.IgnoreBOM && text.[0] = '﻿' then text.Substring 1 else text
        else text
    if not streaming then self.BomSeen <- false
    text
