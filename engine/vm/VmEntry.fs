/// The engine's entry points in the VM. Not part of engine/Engine.fsproj: the FCS front-end
/// compiles this file after the corpus, at build time, into the VM engine's runtime snapshot
/// (app/App.fsproj, target EngineSnapshot; app/src/EngineVm.fs). Inputs and outputs are host
/// buffer chains, the VM boundary's bytes-by-handle: the `Native` functions below are compiler
/// intrinsics for the host's buffer primitives (no .NET body).
module Browser.VmEntry

module Native =
    /// The length in bytes of a host buffer chain.
    let hostBufferLength (chain: int) : int = failwith "offline compiler intrinsic"
    /// One byte of a host buffer chain.
    let hostBufferByte (chain: int) (offset: int) : int = failwith "offline compiler intrinsic"
    /// Starts a host buffer (UTF-8); returns the builder.
    let hostBuilderBegin () : int = failwith "offline compiler intrinsic"
    /// Appends a UTF-16 code unit to a host buffer being built.
    let hostBuilderCodeUnit (builder: int) (codeUnit: int) : int = failwith "offline compiler intrinsic"
    /// Ends a host buffer; returns its chain.
    let hostBuilderCommit (builder: int) : int = failwith "offline compiler intrinsic"

/// `count` code units (UTF-16, little-endian) of the input chain from code unit `start`, as a
/// string. Built in pieces: the runtime's arrays hold at most 65534 elements.
let private inputText (start: int) (count: int) : string =
    let chain = Browser.SharedMemory.EngineInputChainId
    let pieceSize = 32768
    let pieces = ResizeArray<string>()
    let mutable at = start
    let finish = start + count
    while at < finish do
        let n = min pieceSize (finish - at)
        let units : char[] = Array.zeroCreate n
        for i in 0 .. n - 1 do
            let lo = Native.hostBufferByte chain (2 * (at + i))
            let hi = Native.hostBufferByte chain (2 * (at + i) + 1)
            units.[i] <- char (lo ||| (hi <<< 8))
        pieces.Add(System.String(units))
        at <- at + n
    String.concat "" pieces

/// The number of code units in the input chain.
let private inputLength () : int = Native.hostBufferLength Browser.SharedMemory.EngineInputChainId / 2

/// The oracle's static render (`App --engine-diff`). Input chain: the viewport's width and height,
/// the HTML's length in code units (low 16 bits, then high), then the HTML, then the text of its
/// linked stylesheets. The document is rendered under the
/// oracle's host and its canonical display-list text written to a new host buffer, whose chain
/// is the result. `iterations` is the compiler's entry argument (1).
let renderStaticOracle (iterations: int) : int64 =
    let mutable chain = 0
    for _ in 1 .. iterations do
        // An exception is the result: the oracle reports it as the VM side's display list.
        let text =
            try
                Browser.StaticRender.installOracleHost ()
                let header = inputText 0 4
                let width = float (int header.[0])
                let height = float (int header.[1])
                let htmlLength = int header.[2] ||| (int header.[3] <<< 16)
                let html = inputText 4 htmlLength
                let css = inputText (4 + htmlLength) (inputLength () - 4 - htmlLength)
                Browser.StaticRender.toText (Browser.StaticRender.renderDocument html css width height)
            with ex -> "!exception " + ex.Message
        let builder = Native.hostBuilderBegin ()
        for c in text do
            Native.hostBuilderCodeUnit builder (int c) |> ignore
        chain <- Native.hostBuilderCommit builder
    int64 chain
