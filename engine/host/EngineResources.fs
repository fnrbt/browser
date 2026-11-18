/// The .NET host's side of Browser.ResourceStore: it loads what the engine has asked for (the
/// store's pending images and iframe documents) and delivers the completions into the store. The
/// engine never calls this; the host calls `settle` at the defined points of a frame.
module Browser.EngineResources

/// Deliver every load that has completed into the installed stores (resources and fonts) and start
/// the loads of new requests. True when something arrived (the frame is laid out and painted again).
let settle () : bool =
    let store = Browser.ResourceStore.installed ()
    let mutable delivered = Browser.FontCache.settle (Browser.Fonts.installed ())
    for url in Browser.ResourceStore.pendingImages store do
        match Browser.ImageLoader.tryLoadResource url with
        | Some completion ->
            Browser.ResourceStore.deliverImage store url completion
            delivered <- true
        | None -> ()
    for url in Browser.ResourceStore.pendingDocuments store do
        match Browser.IframeLoader.tryLoadText url with
        | Some response ->
            Browser.ResourceStore.deliverDocument store url response
            delivered <- true
        | None -> ()
    // Fonts again: a document can name a face only now.
    Browser.FontCache.settle (Browser.Fonts.installed ()) || delivered

/// The number of times a frame is rendered again when loads complete at once (cached, replayed or
/// synchronous): the same bound as the VM document's frame (engine/vm/VmEntry.fs).
let maxSettleRounds = 4

/// `render`, settled: completions that arrived since the last frame are delivered first; after
/// rendering, the frame is rendered again while loads complete at once.
let renderSettled (render: unit -> 'T) : 'T =
    settle () |> ignore
    let mutable result = render ()
    let mutable rounds = 0
    while rounds < maxSettleRounds && settle () do
        result <- render ()
        rounds <- rounds + 1
    result
