/// Scheduler for batching mutations and rendering at task boundaries
module Browser.Scheduler

open Browser.MutableDom
open Browser.IncrementalLayout
open Browser.DamageTracker
open Browser.CssParser
open Browser.Units

/// Rendering context
type RenderContext = {
    Root: DomNode
    Canvas: obj  // SkiaSharp or HTMLCanvasElement depending on backend
    Stylesheet: StyleSheet
    UnitContext: Context
    mutable LayoutCache: LayoutCache
    mutable PrevLayout: MLayoutBox option
}

/// Frame callback (like requestAnimationFrame)
type FrameCallback = RenderContext -> unit

/// Scheduler state
type Scheduler = {
    Context: RenderContext
    mutable FrameCallbacks: FrameCallback list
    mutable PendingRender: bool
}

/// Create a new scheduler
let create (root: DomNode) (canvas: obj) (stylesheet: StyleSheet) (ctx: Context) : Scheduler =
    {
        Context = {
            Root = root
            Canvas = canvas
            Stylesheet = stylesheet
            UnitContext = ctx
            LayoutCache = emptyLayoutCache ()
            PrevLayout = None
        }
        FrameCallbacks = []
        PendingRender = false
    }

/// Schedule a callback for next frame (like requestAnimationFrame)
let requestAnimationFrame (scheduler: Scheduler) (callback: FrameCallback) =
    scheduler.FrameCallbacks <- scheduler.FrameCallbacks @ [callback]
    scheduler.PendingRender <- true

/// Schedule a render (batches multiple mutations)
let scheduleRender (scheduler: Scheduler) =
    scheduler.PendingRender <- true

/// Execute one frame: layout + damage + paint
let private executeFrame (scheduler: Scheduler) =
    let ctx = scheduler.Context

    // Run frame callbacks (like requestAnimationFrame)
    let callbacks = scheduler.FrameCallbacks
    scheduler.FrameCallbacks <- []

    for callback in callbacks do
        callback ctx

    // Check if anything is dirty
    if not ctx.Root.dirty && not ctx.Root.subtreeDirty then
        // Nothing changed - skip frame
        printfn "  [Frame skipped - nothing dirty]"
    else
        // Incremental layout
        let stats = createStats()
        let (newLayout, newCache) =
            layoutIncremental
                ctx.Root 800.0 Map.empty ctx.Stylesheet ctx.UnitContext
                ctx.LayoutCache stats None None None [] [] [] []

        // Update cache
        ctx.LayoutCache <- newCache

        // Damage tracking
        let dirtyRects = diffLayouts ctx.PrevLayout newLayout

        // Paint clipped to dirty regions
        let drawOps = paintClipped newLayout dirtyRects 0.0 0.0

        // Store for next frame
        ctx.PrevLayout <- Some (clearRecomputed newLayout)

        // Clear dirty flags
        clearFlags ctx.Root

        printfn "  [Frame rendered] %d computed, %d cache hits, %d dirty rects, %d draw ops"
            stats.layoutsComputed stats.cacheHits dirtyRects.Length drawOps.Length

/// Process pending render (called at task boundary)
let processPendingRender (scheduler: Scheduler) =
    if scheduler.PendingRender then
        scheduler.PendingRender <- false
        executeFrame scheduler
    else
        printfn "  [No pending render]"

/// Run a task (like an event handler)
/// Mutations inside the task accumulate dirty bits
/// At task end, we automatically render
let runTask (scheduler: Scheduler) (task: unit -> unit) =
    // Run the task (mutations flip dirty bits)
    task()

    // Task boundary: always execute a frame
    // (dirty tracking will optimize away if nothing changed)
    executeFrame scheduler

/// Run multiple mutations as a batched task
let batchMutations (scheduler: Scheduler) (mutations: (unit -> unit) list) =
    runTask scheduler (fun () ->
        for mutation in mutations do
            mutation()
    )
