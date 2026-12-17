/// GC-mode QuoteLang browser timer surface.
///
/// This owns setTimeout/setInterval/requestAnimationFrame/requestIdleCallback
/// state, including deadline selection, inside the JIT heap. Managed code
/// supplies the clock and receives only scalar wakeup hints.
module Js.QuoteLang.BrowserTimerRuntime

open Microsoft.FSharp.Quotations
module HostBuffer = Js.QuoteLang.HostBuffer
module HostClock = Js.QuoteLang.HostClock
module HostTimer = Js.QuoteLang.HostTimer
module JsHeap = Js.QuoteLang.JsHeap
module JsObjectDef = Js.QuoteLang.JsObjectDef
module Float = Js.QuoteLang.Float

type TimerStateBrand = TimerStateBrand
type IdleDeadlineBrand = IdleDeadlineBrand

/// The clock is fixed when this installer quotation is constructed. Production
/// uses the host monotonic clock; fixture quotations can supply an explicit
/// clock without branching in the installed event loop.
let timerGlobalsWithClockQuotation (clockExpr: Expr<int64>) : Expr<JsHeap.Value> =
    <@
        let rec isUndefinedOrNull (value: JsHeap.Value) =
            let kind = JsHeap.kind value
            kind = JsHeap.ValueKind.undefined || kind = JsHeap.ValueKind.null_

        and isUndefined (value: JsHeap.Value) =
            JsHeap.kind value = JsHeap.ValueKind.undefined

        and hasTimerArg (value: JsHeap.Value) =
            not (isUndefined value)

        and usable (value: JsHeap.Value) =
            not (isUndefinedOrNull value)

        and isObjectLike (value: JsHeap.Value) =
            let k = JsHeap.kind value
            k = JsHeap.ValueKind.object || k = JsHeap.ValueKind.array || k = JsHeap.ValueKind.function_

        and isFunction (value: JsHeap.Value) =
            JsHeap.kind value = JsHeap.ValueKind.function_

        and toUint32 (value: JsHeap.Value) =
            let numValue =
                if JsHeap.kind value = JsHeap.ValueKind.number then value
                else
                    let numberCtor = JsHeap.get (JsHeap.globalThis()) (JsHeap.nameLiteral "Number")
                    if isFunction numberCtor then JsHeap.call1 numberCtor (JsHeap.undefined()) value
                    else JsHeap.int 0L
            if JsHeap.kind numValue <> JsHeap.ValueKind.number then 0L
            else
                // Web IDL unsigned long: truncate, then reduce modulo 2^32.
                let bits = JsHeap.float64Bits numValue
                let exponent = ((bits >>> 52) &&& 2047L) - 1023L
                if exponent < 0L || exponent >= 84L then 0L
                elif exponent < 63L then (Float.toInt bits) &&& 4294967295L
                else
                    let magnitude = ((bits &&& 4503599627370495L) <<< int (exponent - 52L)) &&& 4294967295L
                    if bits < 0L then (-magnitude) &&& 4294967295L else magnitude

        and numberOrZero (value: JsHeap.Value) =
            if JsHeap.kind value = JsHeap.ValueKind.number then JsHeap.intValue value else 0L

        and milliseconds (value: JsHeap.Value) =
            if JsHeap.kind value = JsHeap.ValueKind.number then Float.toInt (JsHeap.float64Bits value) else 0L

        and millisecondsValue (value: int64) =
            JsHeap.numberFromFloat64Bits (Float.fromInt value)

        and delayMs (value: JsHeap.Value) =
            let n = milliseconds value
            if n > 0L then n else 0L

        and ensureGlobalAliases () =
            let globalObj = JsHeap.globalThis()
            JsHeap.defineOwnData globalObj (JsHeap.nameLiteral "window") globalObj |> ignore
            JsHeap.defineOwnData globalObj (JsHeap.nameLiteral "self") globalObj |> ignore
            JsHeap.defineOwnData globalObj (JsHeap.nameLiteral "globalThis") globalObj |> ignore
            JsHeap.setGlobal (JsHeap.nameLiteral "window") globalObj |> ignore
            JsHeap.setGlobal (JsHeap.nameLiteral "self") globalObj |> ignore
            JsHeap.setGlobal (JsHeap.nameLiteral "globalThis") globalObj |> ignore
            globalObj

        and publish (name: JsHeap.Name) (value: JsHeap.Value) =
            let globalObj = ensureGlobalAliases()
            JsHeap.defineOwnData globalObj name value |> ignore
            JsHeap.setGlobal name value |> ignore
            let win = JsHeap.get globalObj (JsHeap.nameLiteral "window")
            if usable win then JsHeap.defineOwnData win name value |> ignore
            value

        and buildTextChainLimited (textValue: JsHeap.Value) (maxLen: int64) =
            let text = JsHeap.toString textValue
            let builder = HostBuffer.beginBuilder()
            let rawLen = JsHeap.stringLength text
            let len = if rawLen > maxLen then maxLen else rawLen
            let mutable ok = 1L
            let mutable i = 0L
            while i < len && ok <> 0L do
                ok <- HostBuffer.writeBuilderCodeUnit builder (JsHeap.stringCharCodeAt text i)
                i <- i + 1L
            if ok = 0L then
                HostBuffer.abortBuilder builder |> ignore
                HostBuffer.none()
            else
                HostBuffer.commitBuilder builder

        and traceTimerCallbackRegistration (timerId: int64) (cb: JsHeap.Value) =
            if HostTimer.callbackDebugEnabled() <> 0L then
                let nameValue = JsHeap.get cb (JsHeap.nameLiteral "name")
                let nameText = if usable nameValue then JsHeap.toString nameValue else JsHeap.stringLiteral ""
                let nameChain =
                    if JsHeap.stringLength nameText > 0L then
                        buildTextChainLimited nameText 160L
                    else
                        buildTextChainLimited cb 240L
                HostTimer.callbackRegisterName timerId nameChain |> ignore
                HostTimer.callbackRegisterValue timerId cb |> ignore

        and idMap () =
            JsHeap.newObjectWithPrototype (JsHeap.null_())

        and makeTimerState () =
            JsObjectDef.defineDefault<TimerStateBrand> [
                JsObjectDef.data (JsHeap.nameLiteral "records") (idMap())
                JsObjectDef.data (JsHeap.nameLiteral "regularHeap") (JsHeap.newArray 0L)
                JsObjectDef.data (JsHeap.nameLiteral "rafHeap") (JsHeap.newArray 0L)
                JsObjectDef.data (JsHeap.nameLiteral "idleHeap") (JsHeap.newArray 0L)
                JsObjectDef.data (JsHeap.nameLiteral "browserHeap") (JsHeap.newArray 0L)
                JsObjectDef.data (JsHeap.nameLiteral "preferNonRaf") (JsHeap.bool false)
                JsObjectDef.data (JsHeap.nameLiteral "idleFrameEnd") (JsHeap.undefined())
                JsObjectDef.data (JsHeap.nameLiteral "nextId") (JsHeap.int 1L)
                JsObjectDef.data (JsHeap.nameLiteral "nextSeq") (millisecondsValue 1L)
            ]
            |> JsObjectDef.value

        and timerState () =
            let existing = JsHeap.runtimeContextGet JsHeap.RuntimeContextSlot.browserTimerState
            if usable existing then existing
            else
                let state = makeTimerState()
                JsHeap.runtimeContextSet JsHeap.RuntimeContextSlot.browserTimerState state |> ignore
                state

        and records () =
            JsHeap.get (timerState()) (JsHeap.nameLiteral "records")

        and regularHeap () =
            JsHeap.get (timerState()) (JsHeap.nameLiteral "regularHeap")

        and rafHeap () =
            JsHeap.get (timerState()) (JsHeap.nameLiteral "rafHeap")

        and idleHeap () =
            JsHeap.get (timerState()) (JsHeap.nameLiteral "idleHeap")

        and browserHeap () =
            JsHeap.get (timerState()) (JsHeap.nameLiteral "browserHeap")

        and nextTimerId () =
            let state = timerState()
            let current = JsHeap.get state (JsHeap.nameLiteral "nextId")
            let allocatedTimerId = if JsHeap.kind current = JsHeap.ValueKind.number then JsHeap.intValue current else 1L
            let mutable next = allocatedTimerId + 1L
            if next <= 0L then next <- 1L
            JsHeap.set state (JsHeap.nameLiteral "nextId") (JsHeap.int next) |> ignore
            allocatedTimerId

        and nextTimerSeq () =
            let state = timerState()
            let current = JsHeap.get state (JsHeap.nameLiteral "nextSeq")
            let allocatedSeq = if JsHeap.kind current = JsHeap.ValueKind.number then milliseconds current else 1L
            JsHeap.set state (JsHeap.nameLiteral "nextSeq") (millisecondsValue (allocatedSeq + 1L)) |> ignore
            allocatedSeq

        and putById (map: JsHeap.Value) (timerId: int64) (value: JsHeap.Value) =
            JsHeap.setByValue map (JsHeap.int timerId) value |> ignore

        and getById (map: JsHeap.Value) (timerId: int64) =
            JsHeap.getByValue map (JsHeap.int timerId)

        and recId (recVal: JsHeap.Value) =
            JsHeap.intValue (JsHeap.arrayGetIndex recVal 0L)

        and recFlags (recVal: JsHeap.Value) =
            JsHeap.intValue (JsHeap.arrayGetIndex recVal 3L)

        and recKind (recVal: JsHeap.Value) =
            JsHeap.intValue (JsHeap.arrayGetIndex recVal 4L)

        and recDelay (recVal: JsHeap.Value) =
            milliseconds (JsHeap.arrayGetIndex recVal 5L)

        and recDue (recVal: JsHeap.Value) =
            milliseconds (JsHeap.arrayGetIndex recVal 6L)

        and recSeq (recVal: JsHeap.Value) =
            milliseconds (JsHeap.arrayGetIndex recVal 7L)

        and recHeapSlot (recVal: JsHeap.Value) =
            JsHeap.intValue (JsHeap.arrayGetIndex recVal 8L)

        and recHeapKind (recVal: JsHeap.Value) =
            JsHeap.intValue (JsHeap.arrayGetIndex recVal 9L)

        and heapKindFor (kind: int64) =
            if kind = 1L then 1L
            elif kind = 2L then 2L
            elif kind = 3L then 3L
            else 0L

        and heapForKind (heapKind: int64) =
            if heapKind = 1L then rafHeap()
            elif heapKind = 2L then idleHeap()
            elif heapKind = 3L then browserHeap()
            else regularHeap()

        and makeRecord
            (timerId: int64)
            (cb: JsHeap.Value)
            (args: JsHeap.Value)
            (flags: int64)
            (kind: int64)
            (delay: int64)
            (due: int64)
            (seq: int64)
            (heapKind: int64)
            =
            let recVal = JsHeap.newArray 10L
            JsHeap.arraySet recVal 0L (JsHeap.int timerId) |> ignore
            JsHeap.arraySet recVal 1L cb |> ignore
            JsHeap.arraySet recVal 2L args |> ignore
            JsHeap.arraySet recVal 3L (JsHeap.int flags) |> ignore
            JsHeap.arraySet recVal 4L (JsHeap.int kind) |> ignore
            JsHeap.arraySet recVal 5L (millisecondsValue delay) |> ignore
            JsHeap.arraySet recVal 6L (millisecondsValue due) |> ignore
            JsHeap.arraySet recVal 7L (millisecondsValue seq) |> ignore
            JsHeap.arraySet recVal 8L (JsHeap.int -1L) |> ignore
            JsHeap.arraySet recVal 9L (JsHeap.int heapKind) |> ignore
            recVal

        and recLess (a: JsHeap.Value) (b: JsHeap.Value) =
            let da = recDue a
            let db = recDue b
            da < db || (da = db && recSeq a < recSeq b)

        and heapSetSlot (heap: JsHeap.Value) (idx: int64) (recVal: JsHeap.Value) =
            JsHeap.arraySet heap idx recVal |> ignore
            JsHeap.arraySet recVal 8L (JsHeap.int idx) |> ignore

        and siftUp (heap: JsHeap.Value) (startIdx: int64) (recVal: JsHeap.Value) =
            let mutable idx = startIdx
            let mutable keep = idx > 0L
            while keep do
                let parentIdx = (idx - 1L) / 2L
                let parent = JsHeap.arrayGetIndex heap parentIdx
                if recLess recVal parent then
                    heapSetSlot heap idx parent
                    idx <- parentIdx
                    keep <- idx > 0L
                else
                    keep <- false
            heapSetSlot heap idx recVal

        and siftDown (heap: JsHeap.Value) (len: int64) (startIdx: int64) (recVal: JsHeap.Value) =
            let mutable idx = startIdx
            let mutable keep = true
            while keep do
                let left = idx * 2L + 1L
                if left >= len then
                    keep <- false
                else
                    let right = left + 1L
                    let mutable bestIdx = left
                    let mutable best = JsHeap.arrayGetIndex heap left
                    if right < len then
                        let rightRec = JsHeap.arrayGetIndex heap right
                        if recLess rightRec best then
                            bestIdx <- right
                            best <- rightRec
                    if recLess best recVal then
                        heapSetSlot heap idx best
                        idx <- bestIdx
                    else
                        keep <- false
            heapSetSlot heap idx recVal

        and heapInsert (heap: JsHeap.Value) (heapKind: int64) (recVal: JsHeap.Value) =
            let idx = JsHeap.arrayLength heap
            JsHeap.arrayPush heap recVal |> ignore
            JsHeap.arraySet recVal 9L (JsHeap.int heapKind) |> ignore
            siftUp heap idx recVal

        and heapRemove (heap: JsHeap.Value) (recVal: JsHeap.Value) =
            let idx = recHeapSlot recVal
            let len = JsHeap.arrayLength heap
            if idx >= 0L && idx < len then
                let lastIdx = len - 1L
                if idx <> lastIdx then
                    let moved = JsHeap.arrayGetIndex heap lastIdx
                    JsHeap.arraySet heap lastIdx (JsHeap.undefined()) |> ignore
                    JsHeap.set heap (JsHeap.nameLiteral "length") (JsHeap.int lastIdx) |> ignore
                    if recLess moved recVal then
                        siftUp heap idx moved
                    else
                        siftDown heap lastIdx idx moved
                else
                    JsHeap.arraySet heap lastIdx (JsHeap.undefined()) |> ignore
                    JsHeap.set heap (JsHeap.nameLiteral "length") (JsHeap.int lastIdx) |> ignore
            JsHeap.arraySet recVal 8L (JsHeap.int -1L) |> ignore
            JsHeap.arraySet recVal 9L (JsHeap.int -1L) |> ignore

        and heapMinDue (heap: JsHeap.Value) =
            if JsHeap.arrayLength heap > 0L then recDue (JsHeap.arrayGetIndex heap 0L)
            else -1L

        and publishHints () =
            let reg = regularHeap()
            let raf = rafHeap()
            let idle = idleHeap()
            let brw = browserHeap()
            let count = JsHeap.arrayLength reg + JsHeap.arrayLength raf + JsHeap.arrayLength idle + JsHeap.arrayLength brw
            let regDue = heapMinDue reg
            let rafDue = heapMinDue raf
            let idleDue = heapMinDue idle
            let brwDue = heapMinDue brw
            let mutable anyDeadline = regDue
            if rafDue >= 0L && (anyDeadline < 0L || rafDue < anyDeadline) then anyDeadline <- rafDue
            if brwDue >= 0L && (anyDeadline < 0L || brwDue < anyDeadline) then anyDeadline <- brwDue
            if idleDue >= 0L && (anyDeadline < 0L || idleDue < anyDeadline) then anyDeadline <- idleDue
            HostTimer.publishTimerHints count anyDeadline brwDue |> ignore

        and updateActiveTimer (recVal: JsHeap.Value) (deadline: int64) (kind: int64) =
            let oldHeapKind = recHeapKind recVal
            if oldHeapKind >= 0L then
                let newHeapKind = heapKindFor kind
                let seq = nextTimerSeq()
                if oldHeapKind <> newHeapKind then
                    heapRemove (heapForKind oldHeapKind) recVal
                    JsHeap.arraySet recVal 4L (JsHeap.int kind) |> ignore
                    JsHeap.arraySet recVal 6L (millisecondsValue deadline) |> ignore
                    JsHeap.arraySet recVal 7L (millisecondsValue seq) |> ignore
                    heapInsert (heapForKind newHeapKind) newHeapKind recVal
                else
                    JsHeap.arraySet recVal 4L (JsHeap.int kind) |> ignore
                    JsHeap.arraySet recVal 6L (millisecondsValue deadline) |> ignore
                    JsHeap.arraySet recVal 7L (millisecondsValue seq) |> ignore
                    let heap = heapForKind newHeapKind
                    let slot = recHeapSlot recVal
                    let len = JsHeap.arrayLength heap
                    if slot > 0L && recLess recVal (JsHeap.arrayGetIndex heap ((slot - 1L) / 2L)) then
                        siftUp heap slot recVal
                    else
                        siftDown heap len slot recVal
                publishHints()

        and dueRoot (heap: JsHeap.Value) (now: int64) =
            if JsHeap.arrayLength heap > 0L then
                let top = JsHeap.arrayGetIndex heap 0L
                if recDue top <= now then top else JsHeap.undefined()
            else
                JsHeap.undefined()

        and pickEarlierRec (a: JsHeap.Value) (b: JsHeap.Value) =
            if isUndefined a then b
            elif isUndefined b then a
            elif recLess a b then a
            else b

        and dueExpiredIdle (heap: JsHeap.Value) (now: int64) =
            let len = JsHeap.arrayLength heap
            if len <= 0L then JsHeap.undefined()
            else
                let top = JsHeap.arrayGetIndex heap 0L
                if recDue top > now then JsHeap.undefined()
                elif (recFlags top &&& 8L) <> 0L then top
                else
                    let mutable best = JsHeap.undefined()
                    let mutable i = 1L
                    while i < len do
                        let candidate = JsHeap.arrayGetIndex heap i
                        if (recFlags candidate &&& 8L) <> 0L && recDue candidate <= now then
                            best <- pickEarlierRec best candidate
                        i <- i + 1L
                    best

        and selectDueTimer (preferredKind: int64) (now: int64) =
            // -1 accepts any task; -2 accepts all task sources except rAF.
            let selected =
                if preferredKind = 3L then dueRoot (browserHeap()) now
                elif preferredKind = 1L then dueRoot (rafHeap()) now
                elif preferredKind = 2L then dueRoot (idleHeap()) now
                elif preferredKind = -2L then
                    pickEarlierRec
                        (pickEarlierRec (dueRoot (regularHeap()) now) (dueRoot (browserHeap()) now))
                        (dueExpiredIdle (idleHeap()) now)
                elif preferredKind = -1L then
                    let first = pickEarlierRec (dueRoot (regularHeap()) now) (dueRoot (rafHeap()) now)
                    let nonIdle =
                        pickEarlierRec
                            (pickEarlierRec first (dueRoot (browserHeap()) now))
                            (dueExpiredIdle (idleHeap()) now)
                    if not (isUndefined nonIdle) then nonIdle
                    else dueRoot (idleHeap()) now
                else
                    let candidate = dueRoot (regularHeap()) now
                    if not (isUndefined candidate) && recKind candidate = preferredKind then candidate
                    else JsHeap.undefined()
            if isUndefined selected then 0L else recId selected

        and markBrowserTask (arrowThis: JsHeap.Value) (idValue: JsHeap.Value) =
            let id = numberOrZero idValue
            if id > 0L then
                let recVal = getById (records()) id
                if JsHeap.kind recVal = JsHeap.ValueKind.array && recHeapKind recVal >= 0L then
                    updateActiveTimer recVal (%clockExpr) 3L
            JsHeap.undefined()

        and argList5
            (arg0: JsHeap.Value)
            (arg1: JsHeap.Value)
            (arg2: JsHeap.Value)
            (arg3: JsHeap.Value)
            (arg4: JsHeap.Value)
            =
            let args = JsHeap.newArray 0L
            if hasTimerArg arg0 || hasTimerArg arg1 || hasTimerArg arg2 || hasTimerArg arg3 || hasTimerArg arg4 then
                JsHeap.arrayPush args arg0 |> ignore
            if hasTimerArg arg1 || hasTimerArg arg2 || hasTimerArg arg3 || hasTimerArg arg4 then
                JsHeap.arrayPush args arg1 |> ignore
            if hasTimerArg arg2 || hasTimerArg arg3 || hasTimerArg arg4 then
                JsHeap.arrayPush args arg2 |> ignore
            if hasTimerArg arg3 || hasTimerArg arg4 then
                JsHeap.arrayPush args arg3 |> ignore
            if hasTimerArg arg4 then
                JsHeap.arrayPush args arg4 |> ignore
            args

        and clearByNumericId (timerIdToClear: int64) =
            if timerIdToClear > 0L then
                let map = records()
                let recVal = getById map timerIdToClear
                if JsHeap.kind recVal = JsHeap.ValueKind.array then
                    let hk = recHeapKind recVal
                    if hk >= 0L then
                        heapRemove (heapForKind hk) recVal
                        publishHints()
                    putById map timerIdToClear (JsHeap.undefined())
            JsHeap.undefined()

        and clearById (arrowThis: JsHeap.Value) (idValue: JsHeap.Value) =
            clearByNumericId (numberOrZero idValue)

        and parseIdleTimeout (options: JsHeap.Value) =
            if isObjectLike options then
                let rawTimeout = JsHeap.getInvokingAccessors options (JsHeap.nameLiteral "timeout")
                if isUndefined rawTimeout then 0L
                else toUint32 rawTimeout
            else
                0L

        and schedule
            (cb: JsHeap.Value)
            (delayValue: JsHeap.Value)
            (repeat: bool)
            (raf: bool)
            (idle: bool)
            (idleTimeoutMs: int64)
            (args: JsHeap.Value)
            =
            if not (isFunction cb) then JsHeap.int 0L
            else
                let scheduledTimerId = nextTimerId()
                let seq = nextTimerSeq()
                let hasTimeout = idle && idleTimeoutMs > 0L
                let ms =
                    if raf then 0L
                    elif idle then (if hasTimeout then idleTimeoutMs else 0L)
                    else delayMs delayValue
                let due = (%clockExpr) + ms
                let timerKind = if raf then 1L elif idle then 2L else 0L
                let heapKind = heapKindFor timerKind
                let flags =
                    (if repeat then 1L else 0L)
                    + (if raf then 2L else 0L)
                    + (if idle then 4L else 0L)
                    + (if hasTimeout then 8L else 0L)
                let recVal = makeRecord scheduledTimerId cb args flags timerKind ms due seq heapKind
                putById (records()) scheduledTimerId recVal
                traceTimerCallbackRegistration scheduledTimerId cb
                heapInsert (heapForKind heapKind) heapKind recVal
                publishHints()
                JsHeap.int scheduledTimerId

        and idleTimeRemaining (arrowThis: JsHeap.Value) =
            let mutable rem = 0L
            if isObjectLike arrowThis then
                let frameEndVal = JsHeap.hiddenGet arrowThis 220L
                if JsHeap.kind frameEndVal = JsHeap.ValueKind.number then
                    let frameEndMs = milliseconds frameEndVal
                    let delta = frameEndMs - (%clockExpr)
                    if delta > 0L then
                        rem <- if delta > 50L then 50L else delta
            JsHeap.int rem

        and idleDeadline (didTimeout: bool) (frameEndMs: int64) =
            let deadline =
                JsObjectDef.defineDefault<IdleDeadlineBrand> [
                    JsObjectDef.data (JsHeap.nameLiteral "didTimeout") (JsHeap.bool didTimeout)
                    JsObjectDef.method_ (JsHeap.nameLiteral "timeRemaining") idleTimeRemaining
                ]
                |> JsObjectDef.value
            JsHeap.hiddenSet deadline 220L (millisecondsValue frameEndMs) |> ignore
            deadline

        and setTimeoutFn
            (arrowThis: JsHeap.Value)
            (cb: JsHeap.Value)
            (delayValue: JsHeap.Value)
            (arg0: JsHeap.Value)
            (arg1: JsHeap.Value)
            (arg2: JsHeap.Value)
            (arg3: JsHeap.Value)
            (arg4: JsHeap.Value)
            =
            schedule cb delayValue false false false 0L (argList5 arg0 arg1 arg2 arg3 arg4)

        and setIntervalFn
            (arrowThis: JsHeap.Value)
            (cb: JsHeap.Value)
            (delayValue: JsHeap.Value)
            (arg0: JsHeap.Value)
            (arg1: JsHeap.Value)
            (arg2: JsHeap.Value)
            (arg3: JsHeap.Value)
            (arg4: JsHeap.Value)
            =
            schedule cb delayValue true false false 0L (argList5 arg0 arg1 arg2 arg3 arg4)

        and requestAnimationFrameFn (arrowThis: JsHeap.Value) (cb: JsHeap.Value) =
            schedule cb (JsHeap.int 0L) false true false 0L (JsHeap.newArray 0L)

        and requestIdleCallbackFn (arrowThis: JsHeap.Value) (cb: JsHeap.Value) (options: JsHeap.Value) =
            let timeoutMs = parseIdleTimeout options
            schedule cb (JsHeap.int 0L) false false true timeoutMs (JsHeap.newArray 0L)

        and queueMicrotaskFn (arrowThis: JsHeap.Value) (cb: JsHeap.Value) =
            if isFunction cb then
                HostTimer.enqueueMicrotask cb
            else
                JsHeap.undefined()

        and drainMicrotasksOnce () =
            HostTimer.microtaskCheckpoint()

        and drainMicrotasksUnlessHostAsyncReady () =
            if HostTimer.asyncReady() > 0L then 0L
            else drainMicrotasksOnce()

        and clearTimerEntry (timerIdToClear: int64) =
            clearByNumericId timerIdToClear |> ignore

        and appendDeferredCallbackMicrotasks (head: JsHeap.Value) (tail: JsHeap.Value) =
            let empty = HostTimer.microtaskEmpty()
            let deferredHead = JsHeap.runtimeContextGet JsHeap.RuntimeContextSlot.nativeMicrotaskDeferredHead
            if deferredHead = empty then
                JsHeap.runtimeContextSet JsHeap.RuntimeContextSlot.nativeMicrotaskDeferredHead head |> ignore
                JsHeap.runtimeContextSet JsHeap.RuntimeContextSlot.nativeMicrotaskDeferredTail tail |> ignore
            else
                let deferredTail = JsHeap.runtimeContextGet JsHeap.RuntimeContextSlot.nativeMicrotaskDeferredTail
                JsHeap.arraySet deferredTail 2L head |> ignore
                JsHeap.runtimeContextSet JsHeap.RuntimeContextSlot.nativeMicrotaskDeferredTail tail |> ignore

        and deferCallbackMicrotasks (headAtEnter: JsHeap.Value) (tailAtEnter: JsHeap.Value) =
            let empty = HostTimer.microtaskEmpty()
            let currentHead = HostTimer.microtaskHead()
            let currentTail = HostTimer.microtaskTail()
            if currentHead <> empty && currentTail <> empty then
                if headAtEnter = empty then
                    HostTimer.setMicrotaskHead empty
                    HostTimer.setMicrotaskTail empty
                    appendDeferredCallbackMicrotasks currentHead currentTail
                elif currentHead = headAtEnter && tailAtEnter <> empty then
                    let appendedHead = JsHeap.arrayGetIndex tailAtEnter 2L
                    if appendedHead <> empty then
                        JsHeap.arraySet tailAtEnter 2L empty |> ignore
                        HostTimer.setMicrotaskHead headAtEnter
                        HostTimer.setMicrotaskTail tailAtEnter
                        appendDeferredCallbackMicrotasks appendedHead currentTail

        and leaveTimerCallback (id: int64) (vmTurn: bool)
                               (headAtEnter: JsHeap.Value) (tailAtEnter: JsHeap.Value) =
            HostTimer.callbackLeave id |> ignore
            if vmTurn && HostTimer.vmYieldActive() > 0L then
                deferCallbackMicrotasks headAtEnter tailAtEnter

        and runDueTimer (timerId: int64) =
            let recVal = getById (records()) timerId
            if JsHeap.kind recVal = JsHeap.ValueKind.array then
                let cb = JsHeap.arrayGetIndex recVal 1L
                if isFunction cb then
                    let now = (%clockExpr)
                    let time = recDue recVal
                    let wait = time - now
                    if wait <= 0L then
                        let args = JsHeap.arrayGetIndex recVal 2L
                        let flags = recFlags recVal
                        let repeat = (flags &&& 1L) <> 0L
                        let raf = (flags &&& 2L) <> 0L
                        let idle = (flags &&& 4L) <> 0L
                        let hasTimeout = (flags &&& 8L) <> 0L
                        let didTimeout = hasTimeout && time <= now
                        let timerKind = recKind recVal
                        let delay = recDelay recVal
                        if repeat then
                            let due = now + delay
                            updateActiveTimer recVal due timerKind
                        else
                            clearTimerEntry timerId
                        let vmTurn = JsHeap.get (timerState()) (JsHeap.nameLiteral "__vmTurn") = JsHeap.bool true
                        let headAtEnter =
                            if vmTurn then HostTimer.microtaskHead() else HostTimer.microtaskEmpty()
                        let tailAtEnter =
                            if vmTurn then HostTimer.microtaskTail() else HostTimer.microtaskEmpty()
                        HostTimer.callbackEnter timerId timerKind |> ignore
                        if raf then
                            JsHeap.call1Protected cb (JsHeap.globalThis()) (millisecondsValue now) |> ignore
                        elif idle then
                            let endVal = JsHeap.get (timerState()) (JsHeap.nameLiteral "idleFrameEnd")
                            let frameEndMs =
                                if didTimeout then now
                                elif JsHeap.kind endVal = JsHeap.ValueKind.number then
                                    let endMs = milliseconds endVal
                                    if endMs > now then endMs else now
                                else
                                    now + 50L
                            JsHeap.call1Protected cb (JsHeap.globalThis()) (idleDeadline didTimeout frameEndMs) |> ignore
                        else
                            let len = if usable args then JsHeap.arrayLength args else 0L
                            if len <= 0L then
                                JsHeap.call0Protected cb (JsHeap.globalThis()) |> ignore
                            elif len = 1L then
                                JsHeap.call1Protected cb (JsHeap.globalThis()) (JsHeap.arrayGetIndex args 0L) |> ignore
                            elif len = 2L then
                                JsHeap.call2Protected cb (JsHeap.globalThis()) (JsHeap.arrayGetIndex args 0L) (JsHeap.arrayGetIndex args 1L) |> ignore
                            elif len = 3L then
                                JsHeap.call3Protected cb (JsHeap.globalThis()) (JsHeap.arrayGetIndex args 0L) (JsHeap.arrayGetIndex args 1L) (JsHeap.arrayGetIndex args 2L) |> ignore
                            elif len = 4L then
                                JsHeap.call4Protected cb (JsHeap.globalThis()) (JsHeap.arrayGetIndex args 0L) (JsHeap.arrayGetIndex args 1L) (JsHeap.arrayGetIndex args 2L) (JsHeap.arrayGetIndex args 3L) |> ignore
                            else
                                JsHeap.call5Protected cb (JsHeap.globalThis()) (JsHeap.arrayGetIndex args 0L) (JsHeap.arrayGetIndex args 1L) (JsHeap.arrayGetIndex args 2L) (JsHeap.arrayGetIndex args 3L) (JsHeap.arrayGetIndex args 4L) |> ignore
                        if JsHeap.hasException() then
                            // The host edge may safepoint; keep the original thrown
                            // value in this world's traced state until after leave.
                            let state = timerState()
                            let errorName = JsHeap.nameLiteral "pendingCallbackError"
                            JsHeap.set state errorName (JsHeap.takeException()) |> ignore
                            leaveTimerCallback timerId vmTurn headAtEnter tailAtEnter
                            let error = JsHeap.get state errorName
                            JsHeap.set state errorName (JsHeap.undefined()) |> ignore
                            JsHeap.throwValue error |> ignore
                        else
                            leaveTimerCallback timerId vmTurn headAtEnter tailAtEnter
                        1L + drainMicrotasksUnlessHostAsyncReady()
                    else
                        0L
                else
                    clearTimerEntry timerId
                    0L
            else
                0L

        and runFor (arrowThis: JsHeap.Value) (maxMsValue: JsHeap.Value) (preferredKindValue: JsHeap.Value) =
            let maxMs = numberOrZero maxMsValue
            if maxMs <= 0L then JsHeap.int 0L
            else
                let endTime = (%clockExpr) + maxMs
                let wallStart = HostClock.nowMs()
                let state = timerState()
                let prevIdleFrameEnd = JsHeap.get state (JsHeap.nameLiteral "idleFrameEnd")
                JsHeap.set state (JsHeap.nameLiteral "idleFrameEnd") (millisecondsValue endTime) |> ignore
                let maxTasks = 256L
                let mutable ran = 0L
                let mutable keepGoing = true
                let preferredKind =
                    if JsHeap.kind preferredKindValue = JsHeap.ValueKind.number then
                        numberOrZero preferredKindValue
                    else
                        -1L
                let vmTurn = JsHeap.get state (JsHeap.nameLiteral "__vmTurn") = JsHeap.bool true
                let navigationPending () = vmTurn && HostTimer.vmHasNavigation() <> 0L

                let withinBudget () =
                    (%clockExpr) < endTime && (HostClock.nowMs() - wallStart) <= maxMs

                while keepGoing && ran < maxTasks && withinBudget() && not (navigationPending()) do
                    let drainedBeforeTimers = drainMicrotasksOnce()
                    if drainedBeforeTimers > 0L then
                        ran <- ran + drainedBeforeTimers
                    if ran >= maxTasks || not (withinBudget()) || navigationPending() then
                        keepGoing <- false
                    elif preferredKind < 0L && HostTimer.asyncReady() > 0L then
                        keepGoing <- false
                    else
                        let now = (%clockExpr)
                        let id =
                            if preferredKind >= 0L then selectDueTimer preferredKind now
                            else
                                // Alternate the first opportunity across turns too: a single
                                // callback can consume the entire turn, in either task source.
                                let nonRafFirst =
                                    JsHeap.get (timerState()) (JsHeap.nameLiteral "preferNonRaf") = JsHeap.bool true
                                let first = selectDueTimer (if nonRafFirst then -2L else 1L) now
                                if first > 0L then first else selectDueTimer -1L now
                        let ranNow =
                            if id <= 0L then 0L
                            else
                                if preferredKind < 0L then
                                    let recVal = getById (records()) id
                                    let ranRaf = JsHeap.kind recVal = JsHeap.ValueKind.array && recKind recVal = 1L
                                    JsHeap.set (timerState()) (JsHeap.nameLiteral "preferNonRaf") (JsHeap.bool ranRaf) |> ignore
                                runDueTimer id
                        ran <- ran + ranNow
                        let didRun = ranNow > 0L

                        if ran >= maxTasks || not (withinBudget()) then
                            keepGoing <- false
                        elif didRun then
                            if preferredKind < 0L && HostTimer.asyncReady() > 0L then
                                keepGoing <- false
                            elif not (withinBudget()) then
                                keepGoing <- false
                        else
                            let drainedAfterScan = drainMicrotasksOnce()
                            if drainedAfterScan > 0L then
                                ran <- ran + drainedAfterScan
                            else
                                keepGoing <- false
                JsHeap.set state (JsHeap.nameLiteral "idleFrameEnd") prevIdleFrameEnd |> ignore
                JsHeap.int ran

        ensureGlobalAliases() |> ignore
        JsHeap.set (timerState()) (JsHeap.nameLiteral "markBrowserTask")
            (JsHeap.functionValue markBrowserTask (JsHeap.nameLiteral "markBrowserTask")) |> ignore
        publish (JsHeap.nameLiteral "queueMicrotask") (JsHeap.functionValue queueMicrotaskFn (JsHeap.nameLiteral "queueMicrotask")) |> ignore
        publish (JsHeap.nameLiteral "setTimeout") (JsHeap.functionValue setTimeoutFn (JsHeap.nameLiteral "setTimeout")) |> ignore
        publish (JsHeap.nameLiteral "clearTimeout") (JsHeap.functionValue clearById (JsHeap.nameLiteral "clearTimeout")) |> ignore
        publish (JsHeap.nameLiteral "setInterval") (JsHeap.functionValue setIntervalFn (JsHeap.nameLiteral "setInterval")) |> ignore
        publish (JsHeap.nameLiteral "clearInterval") (JsHeap.functionValue clearById (JsHeap.nameLiteral "clearInterval")) |> ignore
        publish (JsHeap.nameLiteral "requestAnimationFrame") (JsHeap.functionValue requestAnimationFrameFn (JsHeap.nameLiteral "requestAnimationFrame")) |> ignore
        publish (JsHeap.nameLiteral "cancelAnimationFrame") (JsHeap.functionValue clearById (JsHeap.nameLiteral "cancelAnimationFrame")) |> ignore
        publish (JsHeap.nameLiteral "requestIdleCallback") (JsHeap.functionValue requestIdleCallbackFn (JsHeap.nameLiteral "requestIdleCallback")) |> ignore
        publish (JsHeap.nameLiteral "cancelIdleCallback") (JsHeap.functionValue clearById (JsHeap.nameLiteral "cancelIdleCallback")) |> ignore
        HostTimer.setRunForCallback (JsHeap.functionValue runFor (JsHeap.nameLiteral "browserRuntimeRunFor")) |> ignore
        JsHeap.undefined()
    @>

let timerGlobalsQuotation : Expr<JsHeap.Value> =
    timerGlobalsWithClockQuotation <@ HostTimer.nowMs() @>

let timerTickQuotation : Expr<JsHeap.Value> =
    <@
        let runFor = HostTimer.runForCallback()
        if JsHeap.kind runFor = JsHeap.ValueKind.function_ then
            // Frame/control pumps call this repeatedly; do not sleep for future timers here.
            JsHeap.call2 runFor (JsHeap.undefined()) (JsHeap.int (HostTimer.eventLoopBudgetMs())) (JsHeap.undefined())
        else
            JsHeap.int 0L
    @>

let timerBrowserTaskTickQuotation : Expr<JsHeap.Value> =
    <@
        let runFor = HostTimer.runForCallback()
        if JsHeap.kind runFor = JsHeap.ValueKind.function_ then
            JsHeap.call2 runFor (JsHeap.undefined()) (JsHeap.int (HostTimer.eventLoopBudgetMs())) (JsHeap.int 3L)
        else
            JsHeap.int 0L
    @>
