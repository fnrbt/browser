module App.BrowseWaitPolicy

let defaultWaitMs = 50
let defaultSoonTimerMs = 150
let maxSettleSleepMs = 25

let parseSoonTimerMs (raw: string option) : int =
    match raw with
    | None
    | Some "" -> defaultSoonTimerMs
    | Some text ->
        match System.Int32.TryParse(text) with
        | true, value -> max 0 value
        | _ -> defaultSoonTimerMs

/// Effective soon-timer pull-ahead cap (ms) for headless settle.
/// When an explicit --wait deadline is in effect, pull-ahead is strictly bounded
/// to < remainingWaitMs (and disabled for positive delays once remainingWaitMs <= 0).
/// When --wait is omitted, short timers up to configuredSoonTimerMs settle naturally.
let effectiveSoonTimerLimitMs (configuredSoonTimerMs: int) (hasExplicitWait: bool) (remainingWaitMs: int64) : int =
    let cap = max 0 configuredSoonTimerMs
    if not hasExplicitWait then cap
    elif remainingWaitMs <= 1L then 0
    else
        let strictRemaining = int (min (int64 System.Int32.MaxValue) (remainingWaitMs - 1L))
        min cap strictRemaining

let shouldSettleSoonTimer (configuredSoonTimerMs: int) (hasExplicitWait: bool) (remainingWaitMs: int64) (nextWakeDelayMs: int) : bool =
    if nextWakeDelayMs < 0 then false
    elif nextWakeDelayMs = 0 then true
    else
        nextWakeDelayMs <= effectiveSoonTimerLimitMs configuredSoonTimerMs hasExplicitWait remainingWaitMs

let soonTimerSleepMs (configuredSoonTimerMs: int) (hasExplicitWait: bool) (remainingWaitMs: int64) (nextWakeDelayMs: int) : int =
    if nextWakeDelayMs <= 0 then 0
    elif shouldSettleSoonTimer configuredSoonTimerMs hasExplicitWait remainingWaitMs nextWakeDelayMs then
        min maxSettleSleepMs nextWakeDelayMs
    else 0

let defaultMaxActiveSettleTicks = 256
let quiescentActiveSettleTicks = 2
let maxVisualChurnSettleTicks = 8
let quiescentWaitPollMs = 250L
let postViewportDrainMaxTurns = 8
let postViewportDrainMaxMs = 25
let postKeyImmediateTimerMs = 16
let postKeyBurstMaxTurns = 4
let postKeyBurstMaxMs = 16
let unreadyPumpSliceTurns = 64
let unreadyPumpSliceMaxMs = 250L
let unreadyPumpShortMinMs = 16L
let unreadyPumpPendingShortMinMs = 100L
let unreadyPumpLongMinMs = 500L
let unreadyPumpLongMaxMs = 2000L

/// Coalescing pump window (ms) before paying for another unready FrameAsync.
/// When pending work remains, scale the window by 2x the previous frame duration
/// (100..2000ms) so fast frames still poll readiness promptly while slow-frame
/// sites coalesce bursts (500..2000ms) without thrashing layout+paint; when idle,
/// keep the window short (16..250ms).
let unreadyFramePumpWindowMs (hasPendingWork: bool) (frameDurationMs: int64) : int64 =
    let duration = max 0L frameDurationMs
    if hasPendingWork then
        let doubled =
            if duration >= unreadyPumpLongMaxMs then unreadyPumpLongMaxMs
            else duration * 2L
        min unreadyPumpLongMaxMs (max unreadyPumpPendingShortMinMs doubled)
    else
        min unreadyPumpSliceMaxMs (max unreadyPumpShortMinMs duration)

/// Maximum duration (ms) of a single PumpBurstAsync slice inside an unready pump window.
let unreadyFramePumpSliceMs (remainingWindowMs: int64) : int =
    int (min unreadyPumpSliceMaxMs (max 1L remainingWindowMs))

type SettleObservation =
    { VmGeneration: int64
      FrameReady: bool
      ContentDirty: bool
      HasInFlightNetwork: bool
      NetworkCount: int
      NetworkCompletedCount: int
      NetworkTotalBytes: int64
      LastNetworkId: int
      WorkVersion: int64
      ContentWidth: float
      ContentHeight: float
      CmdCount: int
      Title: string }

type SettleState =
    { ActiveTicks: int
      IdleTicks: int
      QuiescentTicks: int
      VisualChurnTicks: int
      LastObservation: SettleObservation }

let initSettleState (observation: SettleObservation) : SettleState =
    { ActiveTicks = 0
      IdleTicks = 0
      QuiescentTicks = 0
      VisualChurnTicks = 0
      LastObservation = observation }

let isReadyAndNetworkClear (obs: SettleObservation) : bool =
    obs.FrameReady && not obs.ContentDirty && not obs.HasInFlightNetwork

let hasStructuralOrWorkProgress (prev: SettleObservation) (curr: SettleObservation) : bool =
    curr.VmGeneration <> prev.VmGeneration
    || not curr.FrameReady
    || curr.ContentDirty
    || curr.HasInFlightNetwork
    || curr.WorkVersion <> prev.WorkVersion
    || curr.NetworkCount <> prev.NetworkCount
    || curr.NetworkCompletedCount <> prev.NetworkCompletedCount
    || curr.NetworkTotalBytes <> prev.NetworkTotalBytes
    || curr.LastNetworkId <> prev.LastNetworkId
    || curr.ContentWidth <> prev.ContentWidth
    || curr.ContentHeight <> prev.ContentHeight
    || curr.Title <> prev.Title

let advanceSettleState
    (prev: SettleState)
    (wasActive: bool)
    (nextWakeDelayMsBefore: int)
    (curr: SettleObservation) : SettleState =
    let structuralProgress = hasStructuralOrWorkProgress prev.LastObservation curr
    let anyProgress = structuralProgress || curr.CmdCount <> prev.LastObservation.CmdCount
    // Do not count sleeping before a positive soon-timer deadline as quiescent work.
    let waitingOnFutureTimer = not wasActive && nextWakeDelayMsBefore > 0
    { ActiveTicks = prev.ActiveTicks + (if wasActive then 1 else 0)
      IdleTicks = prev.IdleTicks + (if wasActive then 0 else 1)
      QuiescentTicks = if anyProgress || waitingOnFutureTimer then 0 else prev.QuiescentTicks + 1
      VisualChurnTicks = if structuralProgress || waitingOnFutureTimer then 0 else prev.VisualChurnTicks + 1
      LastObservation = curr }

let isQuiescent
    (hasExplicitWait: bool)
    (remainingWaitMs: int64)
    (configuredSoonTimerMs: int)
    (settleElapsedMs: int64)
    (state: SettleState) : bool =
    let minElapsedMs =
        if hasExplicitWait && remainingWaitMs <= 1L then 0L
        else int64 (min 500 (max 0 configuredSoonTimerMs))
    isReadyAndNetworkClear state.LastObservation
    && (state.QuiescentTicks >= quiescentActiveSettleTicks
        || state.VisualChurnTicks >= maxVisualChurnSettleTicks)
    && settleElapsedMs >= minElapsedMs

let activeSettleLimitMs (hasExplicitWait: bool) (waitMs: int) (readyFrameLimitMs: int64) : int64 =
    if hasExplicitWait then
        max 20000L (min (max readyFrameLimitMs (int64 waitMs)) (int64 waitMs * 2L))
    else
        max 10000L (int64 waitMs)

let shouldContinueSettling
    (configuredSoonTimerMs: int)
    (hasExplicitWait: bool)
    (remainingWaitMs: int64)
    (waitSettleTicks: int)
    (maxActiveSettleTicks: int)
    (idleSettleLimitMs: int64)
    (activeSettleLimitMs: int64)
    (settleElapsedMs: int64)
    (hasPendingWork: bool)
    (nextWakeDelayMs: int)
    (state: SettleState) : bool =
    if isQuiescent hasExplicitWait remainingWaitMs configuredSoonTimerMs settleElapsedMs state then
        false
    elif hasPendingWork then
        state.ActiveTicks < maxActiveSettleTicks
        && settleElapsedMs < activeSettleLimitMs
    else
        state.IdleTicks < waitSettleTicks
        && settleElapsedMs < idleSettleLimitMs
        && shouldSettleSoonTimer configuredSoonTimerMs hasExplicitWait remainingWaitMs nextWakeDelayMs

let shouldPumpAfterKey
    (hasPendingWork: bool)
    (hasCoordinatorWork: bool)
    (frameReady: bool)
    (frameCurrent: bool)
    (contentDirty: bool)
    (nextWakeDelayMs: int) : bool =
    hasPendingWork
    || hasCoordinatorWork
    || not frameReady
    || not frameCurrent
    || contentDirty
    || shouldSettleSoonTimer postKeyImmediateTimerMs false 0L nextWakeDelayMs
