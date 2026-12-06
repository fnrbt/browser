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
        let serialized = WhatwgUrl.serializeUrlencoded query.List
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

let get_href (self: UrlState) = WhatwgUrl.href self.Url

let set_href (self: UrlState) (value: string) =
    match WhatwgUrl.parse value None with
    | Some record ->
        self.Url <- record
        self.Query.List <- queryList record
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
    self.Query.List <- queryList self.Url

let get_searchParams (self: UrlState) = JsInterop.ofShared self.Query
let get_hash (self: UrlState) = WhatwgUrl.getHash self.Url
let set_hash (self: UrlState) (value: string) = WhatwgUrl.setHash self.Url value
let toJSON (self: UrlState) = WhatwgUrl.href self.Url
