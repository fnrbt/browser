module internal Platform.ProxyTunnel

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks

// Send CONNECT directly to the proxy. The handler parses bounded HTTP headers
// and detaches the duplex stream (including any bytes read past the headers).
let private http =
    lazy (new HttpMessageInvoker(new SocketsHttpHandler(UseProxy = false, UseCookies = false, AllowAutoRedirect = false)))

let private httpConnect (proxy: Uri) (origin: Uri) (ct: CancellationToken) =
    task {
        use request = new HttpRequestMessage(HttpMethod.Connect, proxy)
        let host = if origin.HostNameType = UriHostNameType.IPv6 then origin.Host else origin.IdnHost
        request.Headers.Host <- $"{host}:{origin.Port}"
        use! response = http.Value.SendAsync(request, ct)
        if response.StatusCode <> HttpStatusCode.OK then
            raise (IOException($"HTTP proxy rejected CONNECT (status {int response.StatusCode})"))
        let! stream = response.Content.ReadAsStreamAsync(ct)
        response.Content <- null // Transfer ownership of the tunnel to the caller.
        return stream
    }

let private socksConnect (stream: Stream) (origin: Uri) (ct: CancellationToken) =
    task {
        // Largest frame: header, length-prefixed domain (255 bytes), port.
        let buf = Array.zeroCreate<byte> 262
        buf.[0] <- 5uy
        buf.[1] <- 1uy
        buf.[2] <- 0uy // Only offer unauthenticated access.
        do! stream.WriteAsync(ReadOnlyMemory(buf, 0, 3), ct)
        do! stream.ReadExactlyAsync(buf.AsMemory(0, 2), ct)
        if buf.[0] <> 5uy || buf.[1] <> 0uy then
            raise (IOException("SOCKS5 proxy rejected unauthenticated access"))

        buf.[1] <- 1uy // CONNECT
        let host = origin.IdnHost
        let portOffset =
            match IPAddress.TryParse(host) with
            | true, address ->
                buf.[3] <- if address.AddressFamily = AddressFamily.InterNetwork then 1uy else 4uy
                let _, length = address.TryWriteBytes(buf.AsSpan(4))
                4 + length
            | _ ->
                // Send the DNS name, never resolve it locally.
                if host.Length > 255 then raise (IOException("SOCKS5 destination name too long"))
                buf.[3] <- 3uy
                buf.[4] <- byte host.Length
                5 + Encoding.ASCII.GetBytes(host, 0, host.Length, buf, 5)
        buf.[portOffset] <- byte (origin.Port >>> 8)
        buf.[portOffset + 1] <- byte origin.Port
        do! stream.WriteAsync(ReadOnlyMemory(buf, 0, portOffset + 2), ct)
        do! stream.ReadExactlyAsync(buf.AsMemory(0, 4), ct)
        if buf.[0] <> 5uy || buf.[1] <> 0uy || buf.[2] <> 0uy then
            raise (IOException($"SOCKS5 proxy rejected CONNECT (reply {buf.[1]})"))
        if buf.[3] = 3uy then
            do! stream.ReadExactlyAsync(buf.AsMemory(4, 1), ct)
        let addressLength =
            match buf.[3] with
            | 1uy -> 4
            | 3uy -> int buf.[4]
            | 4uy -> 16
            | _ -> raise (IOException("Invalid SOCKS5 reply address type"))
        do! stream.ReadExactlyAsync(buf.AsMemory(0, addressLength + 2), ct)
    }

let connect (proxy: IWebProxy) (endpoint: DnsEndPoint) (ct: CancellationToken) : Task<Stream> =
    task {
        ct.ThrowIfCancellationRequested()
        let origin = if isNull proxy then null else UriBuilder("https", endpoint.Host, endpoint.Port).Uri
        let via = if isNull proxy || proxy.IsBypassed(origin) then null else proxy.GetProxy(origin)
        if not (isNull via) then
            if via.Scheme <> "http" && via.Scheme <> "socks5" then
                raise (NotSupportedException($"Unsupported proxy scheme: {via.Scheme}"))
            // Neither supported transport protects passwords on the wire.
            let credentials = proxy.Credentials
            let authType = if via.Scheme = "http" then "Basic" else "SOCKS5"
            if via.UserInfo <> "" || (not (isNull credentials) && not (isNull (credentials.GetCredential(via, authType)))) then
                raise (NotSupportedException("Authenticated proxy tunnels are not supported"))

        if not (isNull via) && via.Scheme = "http" then
            return! httpConnect via origin ct
        else
            let socket = new Socket(SocketType.Stream, ProtocolType.Tcp, NoDelay = true)
            try
                if isNull via then
                    do! socket.ConnectAsync(endpoint, ct)
                else
                    let port = if via.Port = -1 then 1080 else via.Port
                    do! socket.ConnectAsync(via.IdnHost, port, ct)
                let stream = new NetworkStream(socket, ownsSocket = true)
                if not (isNull via) then
                    do! socksConnect stream origin ct
                return stream :> Stream
            with ex ->
                socket.Dispose()
                return raise ex
    }
