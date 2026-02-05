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

/// Get elements by tag name, returns count written
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetElementsByTagNameDelegate =
    delegate of root: int * tagPtr: nativeint * tagLen: int * outPtr: nativeint * outMaxCount: int -> int

/// Get elements by class name, returns count written
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetElementsByClassNameDelegate =
    delegate of root: int * classPtr: nativeint * classLen: int * outPtr: nativeint * outMaxCount: int -> int

/// Find closest ancestor matching selector, returns handle (0 = not found)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type ClosestDelegate = delegate of handle: int * selectorPtr: nativeint * selectorLen: int -> int

/// Check if node matches selector, returns 1 = true, 0 = false
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type MatchesDelegate = delegate of handle: int * selectorPtr: nativeint * selectorLen: int -> int

/// Get form element value, returns length written (0 = not found)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetValueDelegate = delegate of handle: int * outPtr: nativeint * outMaxLen: int -> int

/// Set form element value
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type SetValueDelegate = delegate of handle: int * valuePtr: nativeint * valueLen: int -> int

// ============================================================================
// Tree Traversal Delegates (sync - JS needs immediate return for property access)
// ============================================================================

/// Get parent node handle (0 = no parent / document root)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetParentNodeDelegate = delegate of handle: int -> int

/// Get first child handle (0 = no children)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetFirstChildDelegate = delegate of handle: int -> int

/// Get last child handle (0 = no children)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetLastChildDelegate = delegate of handle: int -> int

/// Get next sibling handle (0 = last child)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetNextSiblingDelegate = delegate of handle: int -> int

/// Get previous sibling handle (0 = first child)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetPreviousSiblingDelegate = delegate of handle: int -> int

/// Get child count
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetChildCountDelegate = delegate of handle: int -> int

/// Get child handles (writes to out buffer, returns count written)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetChildNodesDelegate = delegate of handle: int * outPtr: nativeint * outMaxCount: int -> int

/// Get tag name, returns length written (0 = text node)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetTagNameDelegate = delegate of handle: int * outPtr: nativeint * outMaxLen: int -> int

/// Get node type (1=Element, 3=Text, 8=Comment)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetNodeTypeDelegate = delegate of handle: int -> int

/// Get text content, returns length written
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetTextContentDelegate = delegate of handle: int * outPtr: nativeint * outMaxLen: int -> int

/// Check if element has attribute (1=yes, 0=no)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type HasAttributeDelegate = delegate of handle: int * namePtr: nativeint * nameLen: int -> int

/// Get attribute value, returns length written (0 = not found)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetAttributeDelegate = delegate of handle: int * namePtr: nativeint * nameLen: int * outPtr: nativeint * outMaxLen: int -> int

/// Check if node has child nodes (1=yes, 0=no)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type HasChildNodesDelegate = delegate of handle: int -> int

/// Check if node contains another (1=yes, 0=no)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type ContainsDelegate = delegate of handle: int * otherHandle: int -> int

/// QuerySelectorAll returning handles (returns count written)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type QuerySelectorAllDelegate = delegate of root: int * selectorPtr: nativeint * selectorLen: int * outPtr: nativeint * outMaxCount: int -> int

// ============================================================================
// Document Delegates (sync - need immediate value)
// ============================================================================

/// Get the <body> element handle (0 = not found)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetBodyDelegate = delegate of unit -> int

/// Get the <head> element handle (0 = not found)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetHeadDelegate = delegate of unit -> int

/// Get innerHTML, returns length written
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetInnerHTMLDelegate = delegate of handle: int * outPtr: nativeint * outMaxLen: int -> int

/// Get outerHTML, returns length written
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetOuterHTMLDelegate = delegate of handle: int * outPtr: nativeint * outMaxLen: int -> int

/// Get active element handle (0 = none focused)
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetActiveElementDelegate = delegate of unit -> int

/// Get document title, returns length written
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetDocumentTitleDelegate = delegate of outPtr: nativeint * outMaxLen: int -> int

/// Get scroll width of an element
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetScrollWidthDelegate = delegate of handle: int -> int

/// Get scroll height of an element
[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type GetScrollHeightDelegate = delegate of handle: int -> int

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
    GetElementsByTagName: GetElementsByTagNameDelegate
    GetElementsByClassName: GetElementsByClassNameDelegate
    Closest: ClosestDelegate
    Matches: MatchesDelegate
    GetValue: GetValueDelegate
    SetValue: SetValueDelegate

    // Tree traversal
    GetParentNode: GetParentNodeDelegate
    GetFirstChild: GetFirstChildDelegate
    GetLastChild: GetLastChildDelegate
    GetNextSibling: GetNextSiblingDelegate
    GetPreviousSibling: GetPreviousSiblingDelegate
    GetChildCount: GetChildCountDelegate
    GetChildNodes: GetChildNodesDelegate
    GetTagName: GetTagNameDelegate
    GetNodeType: GetNodeTypeDelegate
    GetTextContent: GetTextContentDelegate
    HasAttribute: HasAttributeDelegate
    GetAttribute: GetAttributeDelegate
    HasChildNodes: HasChildNodesDelegate
    Contains: ContainsDelegate
    QuerySelectorAll: QuerySelectorAllDelegate

    // Document
    GetBody: GetBodyDelegate
    GetHead: GetHeadDelegate
    GetInnerHTML: GetInnerHTMLDelegate
    GetOuterHTML: GetOuterHTMLDelegate
    GetActiveElement: GetActiveElementDelegate
    GetDocumentTitle: GetDocumentTitleDelegate
    GetScrollWidth: GetScrollWidthDelegate
    GetScrollHeight: GetScrollHeightDelegate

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
        GetElementsByTagName = GetElementsByTagNameDelegate(fun _ _ _ _ _ -> 0)
        GetElementsByClassName = GetElementsByClassNameDelegate(fun _ _ _ _ _ -> 0)
        Closest = ClosestDelegate(fun _ _ _ -> 0)
        Matches = MatchesDelegate(fun _ _ _ -> 0)
        GetValue = GetValueDelegate(fun _ _ _ -> 0)
        SetValue = SetValueDelegate(fun _ _ _ -> 0)
        GetParentNode = GetParentNodeDelegate(fun _ -> 0)
        GetFirstChild = GetFirstChildDelegate(fun _ -> 0)
        GetLastChild = GetLastChildDelegate(fun _ -> 0)
        GetNextSibling = GetNextSiblingDelegate(fun _ -> 0)
        GetPreviousSibling = GetPreviousSiblingDelegate(fun _ -> 0)
        GetChildCount = GetChildCountDelegate(fun _ -> 0)
        GetChildNodes = GetChildNodesDelegate(fun _ _ _ -> 0)
        GetTagName = GetTagNameDelegate(fun _ _ _ -> 0)
        GetNodeType = GetNodeTypeDelegate(fun _ -> 0)
        GetTextContent = GetTextContentDelegate(fun _ _ _ -> 0)
        HasAttribute = HasAttributeDelegate(fun _ _ _ -> 0)
        GetAttribute = GetAttributeDelegate(fun _ _ _ _ _ -> 0)
        HasChildNodes = HasChildNodesDelegate(fun _ -> 0)
        Contains = ContainsDelegate(fun _ _ -> 0)
        QuerySelectorAll = QuerySelectorAllDelegate(fun _ _ _ _ _ -> 0)
        GetBody = GetBodyDelegate(fun () -> 0)
        GetHead = GetHeadDelegate(fun () -> 0)
        GetInnerHTML = GetInnerHTMLDelegate(fun _ _ _ -> 0)
        GetOuterHTML = GetOuterHTMLDelegate(fun _ _ _ -> 0)
        GetActiveElement = GetActiveElementDelegate(fun () -> 0)
        GetDocumentTitle = GetDocumentTitleDelegate(fun _ _ -> 0)
        GetScrollWidth = GetScrollWidthDelegate(fun _ -> 0)
        GetScrollHeight = GetScrollHeightDelegate(fun _ -> 0)
        MemoryGrow = MemoryGrowDelegate(fun _ _ -> -1)
        MemorySize = MemorySizeDelegate(fun _ -> 0)
        GetTimestamp = GetTimestampDelegate(fun () -> stopwatch.ElapsedTicks * 1000000L / System.Diagnostics.Stopwatch.Frequency)
        GetDateNow = GetDateNowDelegate(fun () -> System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        GetRandomBytes = GetRandomBytesDelegate(fun ptr len ->
            let bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(len)
            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, ptr, len))
    }
