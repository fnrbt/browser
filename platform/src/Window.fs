namespace Platform

open Renderer

/// Input events from the windowing system
type InputEvent =
    | MouseMove of x: float * y: float
    | MouseButton of button: int * pressed: bool * x: float * y: float
    | MouseScroll of dx: float * dy: float
    | KeyDown of keycode: int * keysym: uint32
    | KeyUp of keycode: int * keysym: uint32
    | MouseLeave
    | Resize of width: int * height: int
    | Close

/// Abstract window interface for display backends
type IWindow =
    /// Run the event loop. onInput is called for each input event.
    /// onRender is called when a frame is needed, given (width, height) -> Cmd list.
    abstract Run: onInput:(InputEvent -> unit) * onRender:(int -> int -> Cmd list) -> unit
    /// Request a redraw on the next frame
    abstract RequestRedraw: unit -> unit
    /// Close the window
    abstract Close: unit -> unit
