// Linux: tools/heavy.sh -t 120 -m 4 dotnet run --project tests/repro/browser-tls/browser-tls.fsproj &
module BrowserTls

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Security
open System.Net.Sockets
open System.Net.WebSockets
open System.Security.Authentication
open System.Security.Cryptography
open System.Security.Cryptography.X509Certificates
open System.Text
open System.Threading
open Rbt.Http
open Rbt.Http.WebSocket

let ascii (text: string) = Encoding.ASCII.GetBytes text
let now = DateTimeOffset.UtcNow

let authority name =
    use key = ECDsa.Create(ECCurve.NamedCurves.nistP256)
    let request = CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256)
    request.CertificateExtensions.Add(X509BasicConstraintsExtension(true, false, 0, true))
    request.CertificateExtensions.Add(X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true))
    request.CreateSelfSigned(now.AddDays(-1.), now.AddDays(1.))

let leaf (issuer: X509Certificate2) (serial: byte) (address: IPAddress) (purpose: string) =
    use key = ECDsa.Create(ECCurve.NamedCurves.nistP256)
    let request = CertificateRequest("CN=loopback", key, HashAlgorithmName.SHA256)
    let names = SubjectAlternativeNameBuilder()
    names.AddIpAddress address
    request.CertificateExtensions.Add(names.Build())
    let usages = OidCollection()
    usages.Add(Oid purpose) |> ignore
    request.CertificateExtensions.Add(X509EnhancedKeyUsageExtension(usages, false))
    use cert = request.Create(issuer, now.AddHours(-1.), now.AddHours(1.), [| serial |])
    cert.CopyWithPrivateKey key

let exchange name (serve: NetworkStream -> unit) request =
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
    let ct = timeout.Token
    let server = task {
        use! peer = listener.AcceptTcpClientAsync(ct)
        peer.ReceiveTimeout <- 10000
        peer.SendTimeout <- 10000
        serve (peer.GetStream())
    }
    request (string listener.LocalEndpoint) ct
    server.WaitAsync(ct).GetAwaiter().GetResult()
    printfn "PASS %s" name

// Use the platform's independent TLS implementation only on the server side.
let tls (cert: X509Certificate2) protocol serve (stream: NetworkStream) =
    use secure = new SslStream(stream)
    secure.AuthenticateAsServer(cert, false, protocol, false)
    serve secure

let requestHeaders (stream: Stream) =
    use reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true)
    match reader.ReadLine() with
    | "GET /check HTTP/1.1" -> ()
    | line -> failwithf "Unexpected request: %s" line
    let mutable key = ""
    let mutable line = reader.ReadLine()
    while line <> "" do
        if isNull line then failwith "Truncated request headers"
        if line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase) then
            key <- line.Substring(18).Trim()
        line <- reader.ReadLine()
    key

let response = ascii "HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\nsecure"

let getWithClient (client: FetchClient) url (ct: CancellationToken) =
    match (client.SendAsync(Request.get (Uri url), ct)).GetAwaiter().GetResult() with
    | Error err -> raise (FetchException err)
    | Ok resp ->
        use resp = resp
        match (Body.readTextAsync url Int64.MaxValue ValueNone resp.Body ct).GetAwaiter().GetResult() with
        | Ok body -> body
        | Error err -> raise (FetchException err)

let get endpoint (ct: CancellationToken) =
    use client = Platform.BrowserHttp.createSimpleClient NoProxy false []
    getWithClient client ("https://" + endpoint + "/check") ct

let reject name serve =
    exchange name serve (fun endpoint ct ->
        try
            let body = get endpoint ct
            failwithf "%s: HTTPS accepted %A" name body
        with :? FetchException when not ct.IsCancellationRequested -> ())

let rejectHandshake name cert protocol =
    reject name (fun stream ->
        try
            tls cert protocol (fun secure ->
                if secure.ReadByte() <> -1 then failwithf "%s: client sent application data" name) stream
        with
        | :? AuthenticationException | :? IOException -> ())

let plain (stream: NetworkStream) =
    // Consume the ClientHello, then offer a valid HTTP response outside TLS.
    let header = Array.zeroCreate<byte> 5
    stream.ReadExactly(header, 0, 5)
    if header.[0] <> 22uy then failwith "HTTPS sent cleartext instead of a handshake"
    let size = (int header.[3] <<< 8) + int header.[4]
    stream.ReadExactly(Array.zeroCreate<byte> size, 0, size)
    stream.Write(response, 0, response.Length)

let message = ArraySegment<byte>(ascii "ping")

let receiveServer (socket: WebSocket) (ct: CancellationToken) = task {
    let bytes = Array.zeroCreate<byte> 16
    let! result = socket.ReceiveAsync(ArraySegment<byte>(bytes), ct)
    if result.MessageType <> WebSocketMessageType.Text || not result.EndOfMessage
       || Encoding.ASCII.GetString(bytes, 0, result.Count) <> "ping" then
        failwith "Wrong WebSocket message"
}

let receiveClient (socket: WsClient) (ct: CancellationToken) = task {
    match! socket.ReceiveFrameAsync(ct) with
    | Ok (WsFrame.Data(WsOpcode.Text, payload, true)) when Encoding.ASCII.GetString(payload.Span) = "ping" -> ()
    | other -> failwithf "Wrong WebSocket message: %A" other
}

let serveSocket (stream: SslStream) =
    let key = requestHeaders stream
    if key = "" then failwith "Missing WebSocket key"
    let accept = ascii (key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11") |> SHA1.HashData |> Convert.ToBase64String
    let upgrade = ascii ("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n")
    stream.Write(upgrade, 0, upgrade.Length)
    use socket = WebSocket.CreateFromStream(stream, true, null, Timeout.InfiniteTimeSpan)
    (receiveServer socket CancellationToken.None).GetAwaiter().GetResult()
    socket.SendAsync(message, WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult()

let connect endpoint ct =
    let uri = Uri("wss://" + endpoint + "/check")
    match (Platform.BrowserHttp.connectWebSocket uri [] [] ct).GetAwaiter().GetResult() with
    | Error err -> failwithf "WSS connect failed: %O" err
    | Ok socket ->
        use socket = socket
        // The peer won't send until it hears from us. Serializing reads and writes deadlocks.
        let pending = receiveClient socket ct
        match (socket.SendAsync(WsOpcode.Text, ReadOnlyMemory<byte>(ascii "ping"), true, ct)).AsTask().GetAwaiter().GetResult() with
        | Ok () -> ()
        | Error err -> failwithf "WSS send failed: %O" err
        pending.GetAwaiter().GetResult()

// Two new TCP connections in one pool: the second must authenticate with a
// fresh scoped ticket, not a reused socket. A different pool must start clean.
let resumption (cert: X509Certificate2) =
    use key = cert.GetECDsaPrivateKey()
    let scheme = Fsssl.Constants.SignatureScheme.ecdsa_secp256r1_sha256
    let config: Fsssl.Connection.ServerConfig =
        { Certificate = [cert.RawData]
          SignatureScheme = scheme
          Sign = fun bytes -> key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
          CipherSuites = [Fsssl.Constants.CipherSuite.TLS_AES_128_GCM_SHA256]
          SupportedGroups = [Fsssl.Constants.NamedGroup.secp256r1]
          SupportedSignatureSchemes = [scheme]
          RequestClientCertificate = false
          VerifyClientCertificate = Fsssl.Policy.rejectAll
          Tickets = Some (Fsssl.Connection.InMemoryTicketStore())
          MaxEarlyDataSize = 0
          AntiReplay = None }
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
    let ct = timeout.Token
    use first = Platform.BrowserHttp.createSimpleClient NoProxy false []
    use other = Platform.BrowserHttp.createSimpleClient NoProxy false []
    for client, resumed in [first, false; first, true; other, false] do
        let pending = System.Threading.Tasks.Task.Run(fun () -> getWithClient client $"https://{listener.LocalEndpoint}/check" ct)
        use tcp = listener.AcceptTcpClientAsync(ct).AsTask().GetAwaiter().GetResult()
        let conn = Fsssl.Connection.TlsConnection.CreateServer(Fsssl.BclCrypto.provider, config, applicationProtocols = ["http/1.1"])
        use stream = (Fsssl.AsyncStream.authenticate conn (tcp.GetStream()) ct).GetAwaiter().GetResult()
        requestHeaders stream |> ignore
        stream.Write(response, 0, response.Length)
        if pending.GetAwaiter().GetResult() <> "secure" || conn.Resumed <> resumed ||
           conn.NegotiatedApplicationProtocol <> Some "http/1.1" then
            failwithf "Unexpected reconnect: resumed=%b, ALPN=%A" conn.Resumed conn.NegotiatedApplicationProtocol
    printfn "PASS TLS 1.3 reconnect, ALPN and isolated session caches"

let run rootFile =
    use trusted = authority "Browser test CA"
    do
        use file = new FileStream(rootFile, FileMode.CreateNew, FileAccess.Write)
        let pem = ascii (trusted.ExportCertificatePem())
        file.Write(pem, 0, pem.Length)
    use unknown = authority "Untrusted CA"
    let serverAuth = "1.3.6.1.5.5.7.3.1"
    use valid = leaf trusted 1uy IPAddress.Loopback serverAuth
    use untrusted = leaf unknown 2uy IPAddress.Loopback serverAuth
    use mismatch = leaf trusted 3uy (IPAddress.Parse "127.0.0.2") serverAuth
    use clientOnly = leaf trusted 4uy IPAddress.Loopback "1.3.6.1.5.5.7.3.2"
    let secure = tls valid SslProtocols.Tls13
    exchange "HTTPS over TLS 1.3" (secure (fun stream ->
        requestHeaders stream |> ignore
        stream.Write(response, 0, response.Length))) (fun endpoint ct ->
            let body = get endpoint ct
            if body <> "secure" then failwithf "Wrong response: %A" body)
    exchange "HTTPS ignores a redirect to plaintext" (secure (fun stream ->
        requestHeaders stream |> ignore
        let redirect = ascii "HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:1/\r\nContent-Length: 0\r\n\r\n"
        stream.Write(redirect, 0, redirect.Length))) (fun endpoint ct ->
            use client = Platform.BrowserHttp.createSimpleClient NoProxy false []
            let original = Uri("https://" + endpoint + "/check")
            match (client.SendAsync(Request.get original, ct)).GetAwaiter().GetResult() with
            | Error err -> failwithf "Unexpected error: %O" err
            | Ok result ->
                use result = result
                if result.Status <> 302 || result.EffectiveUrl <> original then
                    failwith "Downgrade followed or request origin changed")
    reject "no plaintext downgrade" plain
    exchange "HTTPS negotiates TLS 1.2 with a TLS 1.2-only peer"
        (tls valid SslProtocols.Tls12 (fun stream ->
            requestHeaders stream |> ignore
            stream.Write(response, 0, response.Length))) (fun endpoint ct ->
                if get endpoint ct <> "secure" then failwith "Wrong TLS 1.2 response")
    rejectHandshake "TLS 1.2 hostname mismatch" mismatch SslProtocols.Tls12
    rejectHandshake "TLS 1.2 untrusted CA" untrusted SslProtocols.Tls12
    rejectHandshake "TLS 1.2 client-only EKU" clientOnly SslProtocols.Tls12
    rejectHandshake "untrusted CA" untrusted SslProtocols.Tls13
    rejectHandshake "hostname mismatch" mismatch SslProtocols.Tls13
    rejectHandshake "client-only EKU" clientOnly SslProtocols.Tls13
    exchange "WSS send during pending receive" (secure serveSocket) connect
    resumption valid

[<EntryPoint>]
let main args =
    match args with
    | [| "--fixture" |] ->
        run (Environment.GetEnvironmentVariable "SSL_CERT_FILE")
        0
    | _ ->
        // Set OpenSSL's trust path before process startup, without touching the user's store.
        let dir = Directory.CreateTempSubdirectory("browser-tls-")
        try
            let start = ProcessStartInfo("dotnet", UseShellExecute = false)
            start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location)
            start.ArgumentList.Add("--fixture")
            start.Environment.["SSL_CERT_FILE"] <- Path.Combine(dir.FullName, "ca.pem")
            start.Environment.["NO_PROXY"] <- "127.0.0.1"
            start.Environment.["no_proxy"] <- "127.0.0.1"
            use child = Process.Start start
            child.WaitForExit()
            child.ExitCode
        finally
            dir.Delete(true)
