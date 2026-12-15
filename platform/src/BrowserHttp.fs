/// HTTP/1.1 framing and pooling stay in SocketsHttpHandler. Only the secure pool
/// gets a custom connection: a tunnel to the origin, then one rbt-tls handshake.
module Platform.BrowserHttp

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.WebSockets
open System.Threading
open System.Threading.Tasks

let private connect (client: Fsssl.AsyncStream.Client) proxy (context: SocketsHttpConnectionContext) ct =
    ValueTask<Stream>(task {
        let endpoint = context.DnsEndPoint
        let! stream = ProxyTunnel.connect proxy endpoint ct
        try
            return! client.ConnectAsync(endpoint.Host, endpoint.Port, stream, ct)
        with ex ->
            stream.Dispose()
            return raise ex
    })

let private redirectTarget (uri: Uri) (response: HttpResponseMessage) =
    match int response.StatusCode, response.Headers.Location with
    | (300 | 301 | 302 | 303 | 307 | 308), location when not (isNull location) ->
        let next = Uri(uri, location)
        if next.Scheme = "https" || (uri.Scheme = "http" && next.Scheme = "http") then
            if uri.Fragment <> "" && not (location.OriginalString.Contains('#')) then
                Some (UriBuilder(next, Fragment = uri.Fragment).Uri)
            else Some next
        else None
    | _ -> None

let private redirect (request: HttpRequestMessage) status (target: Uri) =
    if (status = 303 && request.Method <> HttpMethod.Head) ||
       (status <= 302 && request.Method = HttpMethod.Post) then
        request.Method <- HttpMethod.Get
        if not (isNull request.Content) then request.Content.Dispose()
        request.Content <- null
        request.Headers.TransferEncodingChunked <- Nullable()
    request.Headers.Authorization <- null
    request.Headers.ProxyAuthorization <- null
    request.Headers.Host <- null
    request.Headers.Remove("Cookie") |> ignore
    request.RequestUri <- target

let private authority (uri: Uri) =
    let host = if uri.HostNameType = UriHostNameType.IPv6 then uri.Host else uri.IdnHost
    if uri.IsDefaultPort then host else $"{host}:{uri.Port}"

type private Handler(proxy: IWebProxy, decompression, webSocket, beforeSend, afterReceive) =
    inherit HttpMessageHandler()

    // A cleartext request must never reuse an authenticated connection (or vice
    // versa), even if both URLs have exactly the same host and port.
    let pool secure =
        let handler = new SocketsHttpHandler(AllowAutoRedirect = false, UseCookies = false,
                                             AutomaticDecompression = decompression,
                                             MaxConnectionsPerServer = 8, UseProxy = false)
        if secure then
            // Tickets live only as long as this pool. Never advertise HTTP/2
            // to a peer when the framing layer expects HTTP/1.1.
            let tls = Fsssl.AsyncStream.Client([ "http/1.1" ])
            handler.ConnectCallback <- Func<_,_,_>(connect tls proxy)
        elif not (isNull proxy) then
            handler.Proxy <- proxy
            handler.UseProxy <- true
        new HttpMessageInvoker(handler)
    let plain = pool false
    let secure = pool true

    let send (request: HttpRequestMessage) (ct: CancellationToken) = backgroundTask {
        let mutable remaining = if webSocket then 0 else 50
        let mutable result = null
        while isNull result do
            let uri = request.RequestUri
            beforeSend request
            let pool =
                match uri.Scheme with
                | "https" | "wss" ->
                    // The callback returns plaintext *inside* authenticated TLS. Giving
                    // this pool https would cause a second, platform TLS handshake.
                    request.RequestUri <- UriBuilder(uri, Scheme = "http", Port = uri.Port).Uri
                    request.Headers.Host <- authority uri
                    secure
                | "http" | "ws" -> plain
                | scheme -> raise (NotSupportedException($"Unsupported transport: {scheme}"))
            let! response = task {
                try return! pool.SendAsync(request, ct)
                finally request.RequestUri <- uri
            }
            try
                afterReceive response
                match if remaining = 0 then None else redirectTarget uri response with
                | None -> result <- response
                | Some next ->
                    redirect request (int response.StatusCode) next
                    remaining <- remaining - 1
            finally
                if isNull result then response.Dispose()
        return result
    }

    override _.SendAsync(request, ct) = send request ct
    override _.Send(request, ct) = (send request ct).GetAwaiter().GetResult()
    override this.Dispose(disposing) =
        if disposing then
            plain.Dispose()
            secure.Dispose()
        base.Dispose(disposing)

/// Apply cookie policy to each actual origin, never to the pool's internal URI.
let createClientWithCookies proxy decompression beforeSend afterReceive =
    new HttpClient(new Handler(proxy, decompression, false, beforeSend, afterReceive))

let createClient proxy decompression =
    let jar = CookieContainer()
    let add (request: HttpRequestMessage) =
        let value = jar.GetCookieHeader(request.RequestUri)
        if value <> "" then request.Headers.TryAddWithoutValidation("Cookie", value) |> ignore
    let store (response: HttpResponseMessage) =
        match response.Headers.TryGetValues("Set-Cookie") with
        | true, values ->
            for value in values do
                try jar.SetCookies(response.RequestMessage.RequestUri, value)
                with :? CookieException -> ()
        | _ -> ()
    createClientWithCookies proxy decompression add store

let private upgrades = lazy (new HttpMessageInvoker(new Handler(HttpClient.DefaultProxy, DecompressionMethods.None, true, ignore, ignore)))

let connectWebSocket (socket: ClientWebSocket) (url: Uri) (ct: CancellationToken) =
    socket.ConnectAsync(url, upgrades.Value, ct)
