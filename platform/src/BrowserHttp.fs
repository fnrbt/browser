/// Thin browser wiring over the standalone zero-copy Rbt.Http client and
/// RFC 6455 WebSocket client built directly on Rbt.Tls.
/// No System.Net.Http or System.Net.WebSockets dependencies.
module Platform.BrowserHttp

open System
open System.Threading
open System.Threading.Tasks
open Fsssl.TlsPipeline
open Rbt.Http
open Rbt.Http.WebSocket

let proxyConfigFromTuple (cfg: (string * string * int) option) : ProxyConfig =
    match cfg with
    | None -> NoProxy
    | Some (ptype, host, port) ->
        match ptype.Trim().ToLowerInvariant() with
        | "socks5" -> Explicit (Socks5Proxy(host, port))
        | "http" -> Explicit (HttpProxy(host, port))
        | other -> raise (NotSupportedException($"Unsupported proxy scheme: {other}"))

let createClientWithHooks
    (proxy: ProxyConfig)
    (decompress: bool)
    (defaultHeaders: (string * string) list)
    (timeout: TimeSpan option)
    (beforeHop: RequestContext -> Result<unit, string>)
    (afterHop: Uri -> int -> HeaderBlock -> unit)
    : FetchClient =
    let t = match timeout with Some ts -> ValueSome ts | None -> ValueNone
    new FetchClient(proxy, decompress, defaultHeaders, t, beforeHop = beforeHop, afterHop = afterHop)

let createSimpleClient (proxy: ProxyConfig) (decompress: bool) (defaultHeaders: (string * string) list) : FetchClient =
    new FetchClient(proxy, decompress, defaultHeaders, ValueNone)

let private wsTlsContext = lazy (TlsClientContext([ "http/1.1" ]))

let connectWebSocket
    (url: Uri)
    (subprotocols: string list)
    (headers: (string * string) list)
    (ct: CancellationToken)
    : Task<Result<WsClient, FetchError>> =
    let opts : WsConnectOptions =
        { Url = url
          Subprotocols = subprotocols
          Headers = headers
          Timeout = ValueNone }
    WsClient.ConnectAsync(wsTlsContext.Value, SystemEnvironment, opts, ct)
