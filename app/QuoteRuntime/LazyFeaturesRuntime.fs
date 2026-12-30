/// Snapshot-compiled QuoteLang installer for lazy built-in browser JS features.
/// Registers configurable accessor descriptors on globalThis / navigator / HTMLMediaElement.prototype
/// so heavy static scripts (WebAssembly, WebGL2, WebGPU, TextCoding, WebRTC, SharedClone) compile
/// on first access instead of on every document open.
module Js.QuoteLang.LazyFeaturesRuntime

open Microsoft.FSharp.Quotations

let globalsQuotation : Expr<JsHeap.Value> = <@
    let globalObj = JsHeap.globalThis()
    let reflectObj = JsHeap.get globalObj (JsHeap.nameLiteral "Reflect")
    let reflectDelete = JsHeap.get reflectObj (JsHeap.nameLiteral "deleteProperty")

    let makeDesc (getter: JsHeap.Value) (setter: JsHeap.Value) =
        let desc = JsHeap.newObject()
        JsHeap.defineOwnData desc (JsHeap.nameLiteral "get") getter |> ignore
        JsHeap.defineOwnData desc (JsHeap.nameLiteral "set") setter |> ignore
        JsHeap.defineOwnData desc (JsHeap.nameLiteral "enumerable") (JsHeap.bool false) |> ignore
        JsHeap.defineOwnData desc (JsHeap.nameLiteral "configurable") (JsHeap.bool true) |> ignore
        desc

    let installLazy (target: JsHeap.Value) (key: JsHeap.Value) (feature: JsHeap.Value) (forwardSet: JsHeap.Value) =
        let getFn (thisArg: JsHeap.Value) =
            JsHeap.call2 reflectDelete (JsHeap.undefined()) target key |> ignore
            HostDom.installLazyFeature (JsHeap.intValue feature) (JsHeap.undefined()) |> ignore
            if forwardSet = JsHeap.bool true then JsHeap.getByStringInvokingAccessors thisArg key
            else JsHeap.getByStringInvokingAccessors target key
        let setFn (thisArg: JsHeap.Value) (v: JsHeap.Value) =
            if forwardSet = JsHeap.bool true then
                JsHeap.call2 reflectDelete (JsHeap.undefined()) target key |> ignore
                HostDom.installLazyFeature (JsHeap.intValue feature) (JsHeap.undefined()) |> ignore
                JsHeap.setByValue thisArg key v |> ignore
            else
                JsHeap.call2 reflectDelete (JsHeap.undefined()) target key |> ignore
                JsHeap.defineOwnDataByValue target key v |> ignore
            JsHeap.undefined()
        let getter = JsHeap.functionValue getFn (JsHeap.nameLiteral "get")
        let setter = JsHeap.functionValue setFn (JsHeap.nameLiteral "set")
        JsHeap.defineProperty target key (makeDesc getter setter) |> ignore

    // Feature 0: WebAssembly.js
    let fWasm = JsHeap.int 0L
    installLazy globalObj (JsHeap.stringLiteral "WebAssembly") fWasm (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "__browserWasmShared") fWasm (JsHeap.bool false)

    // Feature 1: WebGl2.js (__browserFlushWebGl stays undefined until a context is created)
    let fWebGl = JsHeap.int 1L
    installLazy globalObj (JsHeap.stringLiteral "WebGLRenderingContext") fWebGl (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "WebGL2RenderingContext") fWebGl (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "__browserCreateWebGlContext") fWebGl (JsHeap.bool false)

    // Feature 2: WebGpu.js (__browserFlushWebGpu stays undefined until a context is created)
    let fWebGpu = JsHeap.int 2L
    installLazy globalObj (JsHeap.stringLiteral "__browserCreateWebGpuContext") fWebGpu (JsHeap.bool false)

    // Feature 3: TextCoding.js (TextDecoder is owned by F# DomBindings; keep only TextEncoder lazy)
    let fText = JsHeap.int 3L
    installLazy globalObj (JsHeap.stringLiteral "TextEncoder") fText (JsHeap.bool false)

    // Feature 4: WebRtc.js
    let fRtc = JsHeap.int 4L
    installLazy globalObj (JsHeap.stringLiteral "RTCPeerConnection") fRtc (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "webkitRTCPeerConnection") fRtc (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "RTCDataChannel") fRtc (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "RTCSessionDescription") fRtc (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "RTCIceCandidate") fRtc (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "MediaStream") fRtc (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "MediaStreamTrack") fRtc (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "RTCRtpSender") fRtc (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "RTCRtpReceiver") fRtc (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "RTCRtpTransceiver") fRtc (JsHeap.bool false)
    installLazy globalObj (JsHeap.stringLiteral "__browserRtcDispatch") fRtc (JsHeap.bool false)

    // Feature 5: sharedCloneBridgeScript
    installLazy globalObj (JsHeap.stringLiteral "__browserSharedClone") (JsHeap.int 5L) (JsHeap.bool false)

    // navigator.gpu (feature 2) and navigator.mediaDevices (feature 4)
    let nav = JsHeap.get globalObj (JsHeap.nameLiteral "navigator")
    if JsHeap.kind nav = JsHeap.ValueKind.object then
        installLazy nav (JsHeap.stringLiteral "gpu") fWebGpu (JsHeap.bool false)
        installLazy nav (JsHeap.stringLiteral "mediaDevices") fRtc (JsHeap.bool false)

    // HTMLMediaElement.prototype.srcObject (feature 4): forward both get and set to real accessor
    let mediaCtor = JsHeap.get globalObj (JsHeap.nameLiteral "HTMLMediaElement")
    if JsHeap.kind mediaCtor = JsHeap.ValueKind.object || JsHeap.kind mediaCtor = JsHeap.ValueKind.function_ then
        let mediaProto = JsHeap.get mediaCtor (JsHeap.nameLiteral "prototype")
        if JsHeap.kind mediaProto = JsHeap.ValueKind.object then
            installLazy mediaProto (JsHeap.stringLiteral "srcObject") fRtc (JsHeap.bool true)

    JsHeap.undefined()
@>
