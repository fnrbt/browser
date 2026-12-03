// Run in its own FSI process: hold the response bodies while a four-thread
// shared pool handles unrelated work. No timing comparison to a live site.
#I "../../app/bin/Debug/net10.0"
#r "Rbt.Renderer.dll"
#r "Platform.dll"
#r "Engine.dll"
#r "Engine.Host.dll"
open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Browser

let run () =
    Platform.ImageDecode.init ignore
    let mutable workers, ports = 0, 0
    ThreadPool.GetMinThreads(&workers, &ports)
    if not (ThreadPool.SetMinThreads(4, ports)) then failwith "Cannot set pool minimum"
    ThreadPool.GetMaxThreads(&workers, &ports)
    if not (ThreadPool.SetMaxThreads(4, ports)) then failwith "Cannot constrain worker pool"
    let png = File.ReadAllBytes(Path.Combine(__SOURCE_DIRECTORY__, "../rendering/picture-srcset/red-1x.png"))
    let svg = Encoding.UTF8.GetBytes "<svg xmlns='http://www.w3.org/2000/svg' width='3' height='2'/>"
    use listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> IPEndPoint).Port
    let urls = Array.init 4 (fun i -> sprintf "http://127.0.0.1:%d/%s/%d" port (Guid.NewGuid().ToString("N")) i)
    use held = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    let serve = Task.Factory.StartNew((fun () ->
        let clients = ResizeArray<TcpClient * byte[]>()
        try
            for _ in urls do
                let c = listener.AcceptTcpClient()
                use reader = new StreamReader(c.GetStream(), Encoding.ASCII, false, 1024, true)
                let url = reader.ReadLine().Split(' ').[1]
                while reader.ReadLine() <> "" do ()
                let isSvg = url.EndsWith("/3")
                let body = if isSvg then svg else png
                let ct = if isSvg then "image/svg+xml" else "image/png"
                let header = Encoding.ASCII.GetBytes(sprintf "HTTP/1.1 200 OK\r\nContent-Type: %s\r\nContent-Length: %d\r\nCache-Control: public, max-age=60\r\nConnection: close\r\n\r\n" ct body.Length)
                clients.Add(c, body)
                c.GetStream().Write(header)
            held.Set()
            release.Wait()
            for c, body in clients do c.GetStream().Write(body)
        finally
            for c, _ in clients do c.Dispose()), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
    try
        for url in urls do
            if (ImageLoader.tryLoadImageResource url).IsSome then failwith "body not released"
        if not (held.Wait(5000)) then failwith "not all downloads could reach response headers"
        let ping = Task.Run(fun () -> ImageLoader.tryLoadImageResource urls.[0])
        if not (ping.Wait(2000)) || ping.Result.IsSome then failwith "readiness query could not run while response bodies were held"
        release.Set()
        serve.GetAwaiter().GetResult()
        for i in 0..3 do
            let mutable result = None
            if not (SpinWait.SpinUntil((fun () -> result <- ImageLoader.tryLoadImageResource urls.[i]; result.IsSome), 5000)) then failwith "image did not settle"
            match result.Value with
            | ImageLoader.LoadedImage fb when i < 3 && fb.W = 100 && fb.H = 60 -> ()
            | ImageLoader.UndecodedImage(ct, bytes) when i = 3 && ct = "image/svg+xml" && bytes = svg -> ()
            | other -> failwithf "unexpected image %d: %A" i other
        printfn "PASS worker query during four held HTTP bodies; PNG dimensions and SVG fallback bytes"
    finally release.Set()
run ()
