// From the repo root, build and run the standalone regression against Engine.Host:
//   tools/heavy.sh -t 180 -m 4 dotnet run --project tests/repro/bounded-media-fetch.fsproj
// FSI loads its own FSharp.Core, not the version used by the browser.
// HttpFetch.fetchByteSegmentsBounded (the direct-media fetch) against a loopback
// server: a body over the bound fails without being read whole, whether its length is
// declared, chunked, compressed, behind a redirect or already in the disk cache;
// bodies within the bound, cookies, HTTP errors and cancellation behave as before.
module BoundedMediaFetch

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Browser

let bound = 64L * 1024L

let run () =
    // The cache and trace modes are read per request; this test is about live HTTP.
    for name in [ "BROWSER_HTTP_CACHE_MODE"; "BROWSER_HTTP_TRACE_MODE" ] do
        Environment.SetEnvironmentVariable(name, null)
    let runId = Guid.NewGuid().ToString("N")
    let requests = ConcurrentDictionary<string, int>()
    let cookiesSeen = ConcurrentDictionary<string, string>()
    let chunkedOutcome = ConcurrentDictionary<string, string * int64>()
    use release = new ManualResetEventSlim(false)
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    let url kind id = sprintf "http://127.0.0.1:%d/%s/%s-%s" port kind runId id
    let bytesOf n = Array.init n (fun i -> byte (i % 251))
    let ascii (text: string) = Encoding.ASCII.GetBytes text
    let headers status (extra: string list) =
        let lines = extra |> List.map (fun header -> header + "\r\n") |> String.concat ""
        ascii (sprintf "HTTP/1.1 %s\r\n%sConnection: close\r\n\r\n" status lines)
    let gzipped =
        let data = Array.zeroCreate<byte> (4 * 1024 * 1024)
        use output = new MemoryStream()
        let compressor = new GZipStream(output, CompressionLevel.Optimal, true)
        compressor.Write(data, 0, data.Length)
        compressor.Dispose()
        output.ToArray()
    let handle (client: TcpClient) =
        use client = client
        let stream = client.GetStream()
        use reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true)
        let path = reader.ReadLine().Split(' ').[1]
        let mutable line = reader.ReadLine()
        while not (isNull line) && line <> "" do
            if line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) then
                let value = line.Substring("Cookie:".Length).Trim()
                cookiesSeen.AddOrUpdate(path, value, Func<string, string, string>(fun _ seen -> seen + "; " + value)) |> ignore
            line <- reader.ReadLine()
        requests.AddOrUpdate(path, 1, Func<string, int, int>(fun _ count -> count + 1)) |> ignore
        let kind = path.Split('/').[1]
        let id = path.Substring(path.LastIndexOf('/') + 1)
        let send (bytes: byte[]) = stream.Write(bytes, 0, bytes.Length)
        let fixedBody status (extra: string list) (body: byte[]) =
            send (headers status (sprintf "Content-Length: %d" body.Length :: extra))
            send body
        match kind with
        | "small" -> fixedBody "200 OK" [ "Cache-Control: no-store" ] (bytesOf 1000)
        | "exact" -> fixedBody "200 OK" [ "Cache-Control: no-store" ] (bytesOf (int bound))
        | "chunked-small" ->
            send (headers "200 OK" [ "Transfer-Encoding: chunked"; "Cache-Control: no-store" ])
            for _ in 1 .. 3 do
                send (ascii (sprintf "%x\r\n" 16384))
                send (bytesOf 16384)
                send (ascii "\r\n")
            send (ascii "0\r\n\r\n")
        | "declared" ->
            // A huge declared body whose bytes never come: only an early refusal returns fast.
            let setCookie = sprintf "Set-Cookie: late%s=1; Path=/" runId
            send (headers "200 OK" [ "Content-Length: 1073741824"; "Cache-Control: no-store"; setCookie ])
            send (bytesOf 100)
            release.Wait(TimeSpan.FromSeconds 30.0) |> ignore
        | "chunked" ->
            send (headers "200 OK" [ "Transfer-Encoding: chunked"; "Cache-Control: no-store" ])
            let chunk = bytesOf 16384
            let mutable sent = 0L
            let cap = 256L * 1024L * 1024L
            try
                while sent < cap do
                    send (ascii (sprintf "%x\r\n" chunk.Length))
                    send chunk
                    send (ascii "\r\n")
                    sent <- sent + int64 chunk.Length
                chunkedOutcome.[path] <- ("completed", sent)
            with _ -> chunkedOutcome.[path] <- ("aborted", sent)
        | "gzip" ->
            fixedBody "200 OK" [ "Content-Encoding: gzip"; "Content-Type: video/webm"; "Cache-Control: no-store" ] gzipped
        | "redirect" ->
            // /redirect/<run>-<target kind>-<n> -> /<target kind>/<run>-<n>
            let parts = id.Split('-')
            let target = sprintf "http://127.0.0.1:%d/%s/%s-%s" port parts.[1] runId parts.[2]
            send (headers "302 Found" [ "Location: " + target; "Content-Length: 0"; "Cache-Control: no-store" ])
        | "cached" ->
            fixedBody "200 OK" [ "Cache-Control: public, max-age=600"; "Content-Type: video/webm" ] (bytesOf (200 * 1024))
        | "missing" -> fixedBody "404 Not Found" [ "Cache-Control: no-store" ] (bytesOf 10)
        | "echo" ->
            let cookie = match cookiesSeen.TryGetValue path with | true, value -> value | _ -> ""
            fixedBody "200 OK" [ "Cache-Control: no-store" ] (Encoding.UTF8.GetBytes cookie)
        | "hold" ->
            send (headers "200 OK" [ "Content-Length: 1000"; "Cache-Control: no-store" ])
            send (bytesOf 10)
            release.Wait(TimeSpan.FromSeconds 30.0) |> ignore
        | _ -> fixedBody "500 Internal Server Error" [] [||]
    let accept =
        Task.Factory.StartNew((fun () ->
            try
                while true do
                    let client = listener.AcceptTcpClient()
                    Task.Factory.StartNew((fun () -> try handle client with _ -> ()),
                                          CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default) |> ignore
            with _ -> ()), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
    let outcome name (work: unit -> 'a) =
        let clock = Stopwatch.StartNew()
        let pending = Task.Run<'a>(fun () -> work ())
        let finished = try pending.Wait(TimeSpan.FromSeconds 10.0) with _ -> true
        if not finished then failwithf "FAIL %s: fetch did not finish within 10 s" name
        let result = if pending.IsFaulted then Error pending.Exception.InnerExceptions.[0] else Ok pending.Result
        result, clock.Elapsed
    let bounded name target = outcome name (fun () -> HttpFetch.fetchByteSegmentsBounded target bound CancellationToken.None)
    let joined (segments: ArraySegment<byte> list) = segments |> List.map (fun s -> s.ToArray()) |> Array.concat
    let expectBytes name target (expected: byte[]) =
        match bounded name target with
        | Ok (segments, _), _ when joined segments = expected -> printfn "PASS %s" name
        | Ok (segments, _), _ -> failwithf "FAIL %s: %d bytes, expected %d" name (joined segments).Length expected.Length
        | Error ex, _ -> failwithf "FAIL %s: %s: %s" name (ex.GetType().Name) ex.Message
    let expectTooLarge name target (within: TimeSpan) =
        match bounded name target with
        | Error (:? HttpFetch.ResponseTooLargeException as ex), elapsed when ex.MaxBytes = bound && elapsed < within ->
            printfn "PASS %s (%d ms)" name (int elapsed.TotalMilliseconds)
        | Error ex, elapsed -> failwithf "FAIL %s: %s after %d ms: %s" name (ex.GetType().Name) (int elapsed.TotalMilliseconds) ex.Message
        | Ok (segments, _), _ -> failwithf "FAIL %s: accepted %d bytes over a %d-byte bound" name (joined segments).Length bound
    try
        // Bodies within the bound arrive whole, whatever their framing.
        expectBytes "fixed length under the bound" (url "small" "1") (bytesOf 1000)
        expectBytes "fixed length exactly at the bound" (url "exact" "1") (bytesOf (int bound))
        expectBytes "chunked under the bound" (url "chunked-small" "1") (Array.concat [ bytesOf 16384; bytesOf 16384; bytesOf 16384 ])
        expectBytes "redirect to a body under the bound" (url "redirect" "small-2") (bytesOf 1000)
        let inlineBytes = Array.init 32 byte
        expectBytes "data URL under the bound" ("data:video/webm;base64," + Convert.ToBase64String inlineBytes) inlineBytes
        // Over the bound: no body is read whole, from any source.
        expectTooLarge "declared Content-Length over the bound, refused before the body" (url "declared" "1") (TimeSpan.FromSeconds 5.0)
        expectTooLarge "chunked body over the bound" (url "chunked" "1") (TimeSpan.FromSeconds 10.0)
        expectTooLarge "gzip body decompressing past the bound" (url "gzip" "1") (TimeSpan.FromSeconds 10.0)
        expectTooLarge "redirect to a declared length over the bound" (url "redirect" "declared-2") (TimeSpan.FromSeconds 5.0)
        expectTooLarge "redirect to a chunked body over the bound" (url "redirect" "chunked-2") (TimeSpan.FromSeconds 10.0)
        expectTooLarge "data URL over the bound" ("data:video/webm;base64," + Convert.ToBase64String(bytesOf (int bound + 1))) (TimeSpan.FromSeconds 5.0)
        for chunkedPath in [ sprintf "/chunked/%s-1" runId; sprintf "/chunked/%s-2" runId ] do
            // The server learns of the refusal from the closed connection; give it a moment.
            SpinWait.SpinUntil((fun () -> chunkedOutcome.ContainsKey chunkedPath), 5000) |> ignore
            match chunkedOutcome.TryGetValue chunkedPath with
            | true, ("aborted", sent) -> printfn "PASS %s connection closed after %d server bytes" chunkedPath sent
            | true, (state, sent) -> failwithf "FAIL %s: server %s after %d bytes" chunkedPath state sent
            | _ -> failwithf "FAIL %s: server still writing 5 s after the refusal" chunkedPath
        // The ordinary fetch is unchanged: it still returns a body over the bound, and caches it.
        let cached = url "cached" "1"
        let ordinary, _ = HttpFetch.fetchByteSegmentsWithContentType cached
        if (joined ordinary).Length <> 200 * 1024 then failwithf "FAIL ordinary fetch: %d bytes" (joined ordinary).Length
        printfn "PASS ordinary fetch returns the 200 KiB body"
        expectTooLarge "fresh cache entry over the bound" cached (TimeSpan.FromSeconds 5.0)
        let cachedPath = sprintf "/cached/%s-1" runId
        if requests.[cachedPath] <> 1 then failwithf "FAIL cache entry: %d requests" requests.[cachedPath]
        printfn "PASS the cached body was refused without a second request"
        // A live HTTP error fails the fetch, as the media path's previous fetch did.
        match bounded "HTTP 404" (url "missing" "1") with
        | Error (:? Rbt.Http.HttpStatusException as ex), _ when ex.Status = 404 -> printfn "PASS HTTP 404 fails the fetch"
        | other, _ -> failwithf "FAIL HTTP 404: %A" other
        // The cookie jar is consulted, and a refused response's Set-Cookie still applies.
        let jarCookie =
            match Storage.WebStorage.parseSetCookie (sprintf "jar%s=pre; Path=/" runId) "127.0.0.1" "/" with
            | Some cookie -> cookie
            | None -> failwith "FAIL cookie parse"
        HttpFetch.setCookieJar (Storage.WebStorage.setCookie Storage.WebStorage.emptyCookieJar jarCookie)
        expectTooLarge "declared over the bound with Set-Cookie" (url "declared" "3") (TimeSpan.FromSeconds 5.0)
        let echo = url "echo" "1"
        match bounded "cookie echo" echo with
        | Ok (segments, _), _ ->
            let sent = Encoding.UTF8.GetString(joined segments)
            if sent.Contains(sprintf "jar%s=pre" runId) && sent.Contains(sprintf "late%s=1" runId) then
                printfn "PASS jar cookie sent and refused response's cookie kept: %s" sent
            else failwithf "FAIL cookie echo: %s" sent
        | Error ex, _ -> failwithf "FAIL cookie echo: %s" ex.Message
        // Cancellation ends a fetch whose body is held.
        use cancel = new CancellationTokenSource()
        cancel.CancelAfter(300)
        match outcome "cancellation" (fun () -> HttpFetch.fetchByteSegmentsBounded (url "hold" "1") bound cancel.Token) with
        | Error (:? OperationCanceledException), elapsed when elapsed < TimeSpan.FromSeconds 5.0 ->
            printfn "PASS cancellation ends a held body (%d ms)" (int elapsed.TotalMilliseconds)
        | other, elapsed -> failwithf "FAIL cancellation after %d ms: %A" (int elapsed.TotalMilliseconds) other
        printfn "PASS bounded media fetch"
    finally
        release.Set()
        listener.Stop()
        accept.Wait(1000) |> ignore

[<EntryPoint>]
let main _ =
    run ()
    0
