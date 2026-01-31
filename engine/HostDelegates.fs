/// Host delegates for synchronous Native → .NET calls
/// Ring buffer handles async (DOM mutations, WASM instantiation)
/// Delegates handle sync queries and syscalls that need immediate response
module Browser.HostDelegates

open System.Runtime.InteropServices

// ============================================================================
// DOM Query Delegates (sync - need return value immediately)
// ============================================================================

/// Get element by ID, returns handle (0 = not found)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetElementByIdDelegate = delegate of idPtr: nativeint * idLen: int -> int

/// Query selector, returns handle (0 = not found)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type QuerySelectorDelegate = delegate of root: int * selectorPtr: nativeint * selectorLen: int -> int

/// Get bounding rect: returns 1 on success, writes x/y/w/h to out params
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetBoundingRectDelegate = delegate of handle: int * outX: nativeint * outY: nativeint * outW: nativeint * outH: nativeint -> int

/// Get computed style property, returns length written (0 = not found)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetComputedStyleDelegate = delegate of handle: int * propPtr: nativeint * propLen: int * outPtr: nativeint * outMaxLen: int -> int

/// Get scroll position
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetScrollPositionDelegate = delegate of handle: int * outX: nativeint * outY: nativeint -> int

/// Get inner dimensions (clientWidth/clientHeight)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetClientSizeDelegate = delegate of handle: int * outW: nativeint * outH: nativeint -> int

// ============================================================================
// Memory Delegates (sync - syscall, need immediate response)
// ============================================================================

/// Grow WASM memory by delta pages, returns previous size in pages (-1 on failure)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type MemoryGrowDelegate = delegate of memoryPtr: nativeint * deltaPages: int -> int

/// Get current memory size in pages
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type MemorySizeDelegate = delegate of memoryPtr: nativeint -> int

// ============================================================================
// Time (sync - need immediate value)
// ============================================================================

/// Get high-resolution timestamp (performance.now equivalent), returns microseconds
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetTimestampDelegate = delegate of unit -> int64

/// Get current time (Date.now equivalent), returns milliseconds since epoch
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetDateNowDelegate = delegate of unit -> int64

// ============================================================================
// Random (sync - need immediate value)
// ============================================================================

/// Get cryptographically secure random bytes
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetRandomBytesDelegate = delegate of outPtr: nativeint * len: int -> unit

// ============================================================================
// Host Function Table
// ============================================================================

/// All sync host functions available to native code
type HostFunctions = {
    // DOM queries
    GetElementById: GetElementByIdDelegate
    QuerySelector: QuerySelectorDelegate
    GetBoundingRect: GetBoundingRectDelegate
    GetComputedStyle: GetComputedStyleDelegate
    GetScrollPosition: GetScrollPositionDelegate
    GetClientSize: GetClientSizeDelegate

    // Memory
    MemoryGrow: MemoryGrowDelegate
    MemorySize: MemorySizeDelegate

    // Time
    GetTimestamp: GetTimestampDelegate
    GetDateNow: GetDateNowDelegate

    // Random
    GetRandomBytes: GetRandomBytesDelegate
}

/// Create stub host functions (for testing)
let createStubs () : HostFunctions =
    let stopwatch = System.Diagnostics.Stopwatch.StartNew()
    {
        GetElementById = GetElementByIdDelegate(fun _ _ -> 0)
        QuerySelector = QuerySelectorDelegate(fun _ _ _ -> 0)
        GetBoundingRect = GetBoundingRectDelegate(fun _ _ _ _ _ -> 0)
        GetComputedStyle = GetComputedStyleDelegate(fun _ _ _ _ _ -> 0)
        GetScrollPosition = GetScrollPositionDelegate(fun _ _ _ -> 0)
        GetClientSize = GetClientSizeDelegate(fun _ _ _ -> 0)
        MemoryGrow = MemoryGrowDelegate(fun _ _ -> -1)
        MemorySize = MemorySizeDelegate(fun _ -> 0)
        GetTimestamp = GetTimestampDelegate(fun () -> stopwatch.ElapsedTicks * 1000000L / System.Diagnostics.Stopwatch.Frequency)
        GetDateNow = GetDateNowDelegate(fun () -> System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        GetRandomBytes = GetRandomBytesDelegate(fun ptr len ->
            let bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(len)
            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, ptr, len))
    }
