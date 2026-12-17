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
