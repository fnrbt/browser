/// URL (URL Standard §6.1). The parser, serializers and setters are engine/WhatwgUrl.fs, which the
/// .NET page shares.
module Browser.DomImpl.URL

open Browser
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = JsInterop.tryShared<UrlState> value

let private queryList (url: WhatwgUrl.UrlRecord) =
    match url.Query with
    | Some query -> WhatwgUrl.parseUrlencoded query
    | None -> []

/// A URL object for a URL record, with its URLSearchParams object (URL Standard "initialize").
let private create (record: WhatwgUrl.UrlRecord) : UrlState =
    let query = newUrlSearchParams (queryList record)
    let state = { Url = record; Query = query }
    // The URLSearchParams update steps.
    query.Update <- Some (fun () ->
        let serialized = WhatwgUrl.serializeUrlencoded (urlSearchParamsList query)
        state.Url.Query <- if serialized = "" then None else Some serialized
        if serialized = "" then WhatwgUrl.stripTrailingSpaces state.Url)
    Binding.setPrototype (world ()).Realm (JsInterop.ofShared state) (prototypeNamed "URL")
    state

/// The API URL parser: `url` against `baseUrl`; None when either fails to parse.
let private parseApi (url: string) (baseUrl: string option) =
    match baseUrl with
    | Some b ->
        match WhatwgUrl.parse b None with
        | Some parsedBase -> WhatwgUrl.parse url (Some parsedBase)
        | None -> None
    | None -> WhatwgUrl.parse url None

let construct (url: string) (baseUrl: string option) =
    match parseApi url baseUrl with
    | Some record -> create record
    | None ->
        Binding.typeError<UrlState>
            (sprintf "Failed to construct 'URL': Invalid URL%s" (if baseUrl.IsSome then " or base URL" else ""))

let static_parse (url: string) (baseUrl: string option) : JsValue =
    match parseApi url baseUrl with
    | Some record -> JsInterop.ofShared (create record)
    | None -> JsInterop.nullValue ()

let static_canParse (url: string) (baseUrl: string option) = (parseApi url baseUrl).IsSome

/// URL.createObjectURL (File API §8.4.1): for a Blob or File, a new blob URL ("blob:", the
/// document's serialized origin, "/", a UUID) added to the blob URL store with the object;
/// anything else (a MediaSource) the surface's.
let static_createObjectURL (obj: JsValue) : string =
    let w = world ()
    match Files.tryBlob obj with
    | Some _ ->
        let location = JsInterop.get w.Realm.Global "location"
        let origin = if JsInterop.isNullOrUndefined location then "null" else JsInterop.toString (JsInterop.get location "origin")
        let crypto = JsInterop.get w.Realm.Global "crypto"
        let uuid =
            if not (JsInterop.isNullOrUndefined crypto) && JsInterop.isCallable (JsInterop.get crypto "randomUUID") then
                JsInterop.toString (Binding.callMethod crypto "randomUUID" [])
            else
                // A version 4 UUID from Math.random.
                let math = JsInterop.get w.Realm.Global "Math"
                let hex = "0123456789abcdef"
                let sb = System.Text.StringBuilder()
                for i in 0 .. 35 do
                    if i = 8 || i = 13 || i = 18 || i = 23 then sb.Append('-') |> ignore
                    elif i = 14 then sb.Append('4') |> ignore
                    else
                        let r = int (JsInterop.toNumber (Binding.callMethod math "random" []) * 16.0) &&& 15
                        sb.Append(hex.[if i = 19 then (r &&& 3) ||| 8 else r]) |> ignore
                sb.ToString()
        // The last group carries a serial too, so two URLs of one document never collide.
        w.BlobUrlSerial <- w.BlobUrlSerial + 1
        let serial =
            let digits = System.Text.StringBuilder()
            for shift in [ 20; 16; 12; 8; 4; 0 ] do
                digits.Append("0123456789abcdef".[(w.BlobUrlSerial >>> shift) &&& 15]) |> ignore
            digits.ToString()
        let uuid = uuid.Substring(0, uuid.Length - 6) + serial
        let url = "blob:" + origin + "/" + uuid
        w.BlobUrls <- (url, obj) :: w.BlobUrls
        url
    | None ->
        if JsInterop.isCallable w.SurfaceCreateObjectUrl then
            JsInterop.toString (Binding.callWith w.SurfaceCreateObjectUrl (JsInterop.get w.Realm.Global "URL") [ obj ])
        else
            Binding.typeError<string>
                "Failed to execute 'createObjectURL' on 'URL': Overload resolution failed."

/// URL.revokeObjectURL (File API §8.4.2): the URL's entry leaves the blob URL store.
let static_revokeObjectURL (url: string) =
    let w = world ()
    w.BlobUrls <- w.BlobUrls |> List.filter (fun (u, _) -> u <> url)
    if JsInterop.isCallable w.SurfaceRevokeObjectUrl then
        Binding.callWith w.SurfaceRevokeObjectUrl (JsInterop.get w.Realm.Global "URL") [ JsInterop.ofString url ] |> ignore

/// The Blob or File a blob URL stands for, while it is in the blob URL store.
let resolveBlobUrl (url: string) : JsValue option =
    (world ()).BlobUrls |> List.tryFind (fun (u, _) -> u = url) |> Option.map snd

let get_href (self: UrlState) = WhatwgUrl.href self.Url

let set_href (self: UrlState) (value: string) =
    match WhatwgUrl.parse value None with
    | Some record ->
        self.Url <- record
        replaceUrlSearchParams self.Query (queryList record)
    | None -> Binding.typeError<unit> (sprintf "Failed to set the 'href' property on 'URL': Invalid URL '%s'." value)

let get_origin (self: UrlState) = WhatwgUrl.origin self.Url
let get_protocol (self: UrlState) = WhatwgUrl.getProtocol self.Url
let set_protocol (self: UrlState) (value: string) = WhatwgUrl.setProtocol self.Url value
let get_username (self: UrlState) = self.Url.Username
let set_username (self: UrlState) (value: string) = WhatwgUrl.setUsername self.Url value
let get_password (self: UrlState) = self.Url.Password
let set_password (self: UrlState) (value: string) = WhatwgUrl.setPassword self.Url value
let get_host (self: UrlState) = WhatwgUrl.getHost self.Url
let set_host (self: UrlState) (value: string) = WhatwgUrl.setHost self.Url value
let get_hostname (self: UrlState) = WhatwgUrl.getHostname self.Url
let set_hostname (self: UrlState) (value: string) = WhatwgUrl.setHostname self.Url value
let get_port (self: UrlState) = WhatwgUrl.getPort self.Url
let set_port (self: UrlState) (value: string) = WhatwgUrl.setPort self.Url value
let get_pathname (self: UrlState) = WhatwgUrl.getPathname self.Url
let set_pathname (self: UrlState) (value: string) = WhatwgUrl.setPathname self.Url value
let get_search (self: UrlState) = WhatwgUrl.getSearch self.Url

let set_search (self: UrlState) (value: string) =
    WhatwgUrl.setSearch self.Url value
    replaceUrlSearchParams self.Query (queryList self.Url)

let get_searchParams (self: UrlState) = JsInterop.ofShared self.Query
let get_hash (self: UrlState) = WhatwgUrl.getHash self.Url
let set_hash (self: UrlState) (value: string) = WhatwgUrl.setHash self.Url value
let toJSON (self: UrlState) = WhatwgUrl.href self.Url
