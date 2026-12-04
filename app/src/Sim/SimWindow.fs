/// Headless IWindow implementation for testing
module App.Sim.SimWindow

open Rbt.Renderer
open Rbt.Platform

/// A headless window that renders to a framebuffer without a display server
type SimWindow(width: int, height: int) =
    let rasterBackend = Raster.create()
    let mutable currentWidth = width
    let mutable currentHeight = height
    let mutable running = false
    let mutable lastFramebuffer: Framebuffer option = None
    let mutable needsRedraw = true
    let mutable nextTimeoutId = 1
    let mutable currentTimeMs = 0
    let timers = System.Collections.Generic.Dictionary<int, int * (unit -> unit)>()

    // Event injection queue
    let eventQueue = System.Collections.Generic.Queue<int * InputEvent>()  // (ms, event)
    let mutable capturedFrames = System.Collections.Generic.Dictionary<int, Framebuffer>()
    let mutable captureTimes = Set.empty<int>

    /// Inject events with timestamps (ms from start)
    member _.InjectEvents(events: (int * InputEvent) list) =
        for ev in events do
            eventQueue.Enqueue(ev)

    /// Set capture times (ms from start)
    member _.SetCaptureTimes(times: int list) =
        captureTimes <- Set.ofList times

    /// Get captured frames
    member _.CapturedFrames = capturedFrames

    /// Get the last rendered framebuffer
    member _.LastFramebuffer = lastFramebuffer

    /// Render a single frame
    member _.RenderSingle(renderFn: int -> int -> Cmd list) : Framebuffer =
        let cmds = renderFn currentWidth currentHeight
        rasterBackend.Init currentWidth currentHeight
        rasterBackend.Submit cmds
        let fb = rasterBackend.Finish()
        lastFramebuffer <- Some fb
        fb

    interface IWindow with
        member this.Run(onInput, onRender) =
            running <- true
            let sw = System.Diagnostics.Stopwatch.StartNew()

            // Process events in time order
            let mutable time = 0

            while running do
                currentTimeMs <- time
                // Process events up to current time
                while eventQueue.Count > 0 && fst (eventQueue.Peek()) <= time do
                    let (_, ev) = eventQueue.Dequeue()
                    onInput ev
                    match ev with
                    | Close -> running <- false
                    | Resize(w, h) ->
                        currentWidth <- w
                        currentHeight <- h
                    | _ -> ()

                // Process due timers
                let due =
                    timers
                    |> Seq.choose (fun kv -> let dueTime, cb = kv.Value in if dueTime <= time then Some(kv.Key, cb) else None)
                    |> Seq.toList
                for id, cb in due do
                    timers.Remove(id) |> ignore
                    cb()

                // Render if needed
                if needsRedraw || captureTimes.Contains(time) then
                    let cmds = onRender currentWidth currentHeight
                    rasterBackend.Init currentWidth currentHeight
                    rasterBackend.Submit cmds
                    let fb = rasterBackend.Finish()
                    lastFramebuffer <- Some fb
                    needsRedraw <- false

                    // Capture if this is a capture time
                    if captureTimes.Contains(time) then
                        capturedFrames.[time] <- fb

                // Advance time (16ms per frame ~60fps)
                time <- time + 16

                // Stop after all events and captures are done
                if eventQueue.Count = 0 && (captureTimes.IsEmpty || captureTimes.MaximumElement < time) then
                    running <- false

        member _.RequestRedraw() = needsRedraw <- true

        member _.SetTimeout(delayMs, callback) =
            let id = nextTimeoutId
            nextTimeoutId <- nextTimeoutId + 1
            timers.[id] <- (currentTimeMs + delayMs, callback)
            id

        member _.ClearTimeout(id) =
            timers.Remove(id) |> ignore

        member _.Close() = running <- false
        member _.SetCursor(_) = ()
        member _.HasServerDecorations = false
        member _.InteractiveMove() = ()
        member _.SetMinimized() = ()
        member _.ToggleMaximize() = ()
        member _.SetTitle(_) = ()
