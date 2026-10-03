/// Single-line text field for the browser shell, built on Wisp primitives.
/// Wisp's own `textInput` is append-only; the URL bar needs a caret, selection and clipboard.
module App.Shell.TextField

open Rbt.Renderer
open Wisp.Reactive
open Wisp.Layout

/// Host clipboard hooks. Default to a process-local buffer until the platform provides one.
let mutable private localClipboard = ""
let mutable clipboardGet : unit -> string option =
    fun () -> if localClipboard = "" then None else Some localClipboard
let mutable clipboardSet : string -> unit = fun s -> localClipboard <- s

/// Called whenever a field takes focus, so the host can release focus held elsewhere.
let mutable onFocusTaken : unit -> unit = ignore

type TextFieldStyle = {
    FontSize: float
    Text: Color
    Placeholder: Color
    Selection: Color
    Caret: Color
}

type TextField(value: Signal<string>, placeholder: string, style: TextFieldStyle) as this =
    let id = Focus.newId ()
    let element = Element()
    let mutable cursor = 0
    let mutable anchor = 0
    let mutable scrollX = 0.0
    let mutable dragging = false
    let mutable onSubmit : string -> unit = ignore

    let font () = Font.regular ()
    let lineHeight () = let f = font () in Text.ascender f style.FontSize - Text.descender f style.FontSize
    let widthOf (s: string) = if s = "" then 0.0 else Text.measureWidth (font ()) style.FontSize s

    /// The signal can be rewritten from outside (navigation), so re-clamp before every use.
    let current () =
        let t = value.Peek()
        cursor <- max 0 (min cursor t.Length)
        anchor <- max 0 (min anchor t.Length)
        t

    let selection () = min cursor anchor, max cursor anchor
    let hasSelection () = cursor <> anchor

    let replaceSelection (insert: string) =
        let t = current ()
        let s, e = selection ()
        value.Value <- t.Substring(0, s) + insert + t.Substring(e)
        cursor <- s + insert.Length
        anchor <- cursor

    let moveTo (pos: int) (extend: bool) =
        cursor <- pos
        if not extend then anchor <- pos

    /// Character index nearest to a local x coordinate.
    let indexAt (lx: float) =
        let t = current ()
        let target = lx + scrollX
        let mutable best = 0
        let mutable bestDist = abs target
        for i in 1 .. t.Length do
            let d = abs (widthOf (t.Substring(0, i)) - target)
            if d < bestDist then
                best <- i
                bestDist <- d
        best

    let takeFocus () =
        if not (this.IsFocused) then
            onFocusTaken ()
            Focus.focusRaw id (this :> IRawInputSink)

    do
        element.LayoutFn <- fun e c ->
            e.Size <- BoxConstraints.constrain c { W = c.MaxW; H = lineHeight () }
        element.PaintFn <- fun e x y ->
            let t = current ()
            let f = font ()
            let focused = this.IsFocused
            let w, h = e.Size.W, e.Size.H
            // Keep the caret inside the visible window.
            let caretX = widthOf (t.Substring(0, cursor))
            if not focused then scrollX <- 0.0
            elif caretX - scrollX > w - 1.0 then scrollX <- caretX - w + 1.0
            elif caretX - scrollX < 0.0 then scrollX <- caretX
            let baseline = y + Text.ascender f style.FontSize
            let body =
                if t = "" then
                    [ DrawGlyphs(vec2 x baseline, Text.layout f style.FontSize placeholder, Solid style.Placeholder) ]
                else
                    [ DrawGlyphs(vec2 (x - scrollX) baseline, Text.layout f style.FontSize t, Solid style.Text) ]
            let sel =
                if focused && hasSelection () then
                    let s, e' = selection ()
                    let sx = x - scrollX + widthOf (t.Substring(0, s))
                    let ex = x - scrollX + widthOf (t.Substring(0, e'))
                    [ FillRect(rect sx y (ex - sx) h, style.Selection) ]
                else []
            let caret =
                if focused then [ FillRect(rect (x - scrollX + caretX) y 1.0 h, style.Caret) ] else []
            let clip = [ MoveTo(vec2 x y); LineTo(vec2 (x + w) y); LineTo(vec2 (x + w) (y + h)); LineTo(vec2 x (y + h)); Close ]
            [ Cmd.Clip(clip, NonZero, sel @ body @ caret) ]
        element.OnPointer <- Some(fun kind lx _ ->
            match kind with
            | Down ->
                takeFocus ()
                moveTo (indexAt lx) false
                dragging <- true
            | Move -> if dragging then moveTo (indexAt lx) true
            | Up -> dragging <- false)

    member _.Element = element
    member _.FocusId = id
    member _.IsFocused = Focus.currentId.Peek() = id
    member _.OnSubmit with get () = onSubmit and set f = onSubmit <- f

    /// Focus programmatically (keyboard shortcut): selects the whole value, ready to overtype.
    member _.Focus() =
        takeFocus ()
        let t = current ()
        anchor <- 0
        cursor <- t.Length

    /// Focus from a click in the surrounding chrome, placing the caret at a local x.
    member _.FocusAt(lx: float) =
        takeFocus ()
        moveTo (indexAt lx) false

    member _.Blur() = if this.IsFocused then Focus.blur ()

    /// Apply one named key (as produced by App.KeyMap.translate). Returns true when consumed.
    member _.HandleKey(key: string, shift: bool, ctrl: bool) : bool =
        let t = current ()
        match key with
        | "Enter" -> onSubmit t; true
        | "Escape" -> Focus.blur (); true
        | "ArrowLeft" ->
            if hasSelection () && not shift then moveTo (fst (selection ())) false
            else moveTo (max 0 (cursor - 1)) shift
            true
        | "ArrowRight" ->
            if hasSelection () && not shift then moveTo (snd (selection ())) false
            else moveTo (min t.Length (cursor + 1)) shift
            true
        | "Home" -> moveTo 0 shift; true
        | "End" -> moveTo t.Length shift; true
        | "Backspace" ->
            if hasSelection () then replaceSelection ""
            elif cursor > 0 then
                anchor <- cursor - 1
                replaceSelection ""
            true
        | "Delete" ->
            if hasSelection () then replaceSelection ""
            elif cursor < t.Length then
                anchor <- cursor + 1
                replaceSelection ""
            true
        | k when ctrl ->
            match k.ToLowerInvariant() with
            | "a" -> anchor <- 0; cursor <- t.Length; true
            | "c" ->
                if hasSelection () then (let s, e = selection () in clipboardSet (t.Substring(s, e - s)))
                true
            | "x" ->
                if hasSelection () then
                    let s, e = selection ()
                    clipboardSet (t.Substring(s, e - s))
                    replaceSelection ""
                true
            | "v" ->
                match clipboardGet () with
                | Some pasted -> replaceSelection (pasted.Replace("\r", "").Replace("\n", " "))
                | None -> ()
                true
            | _ -> false
        | k when k.Length = 1 -> replaceSelection k; true
        | _ -> false

    interface IRawInputSink with
        member _.KeyDown(keycode, _keysym, shift, ctrl, _alt) =
            match App.KeyMap.translate keycode shift with
            | Some key -> this.HandleKey(key, shift, ctrl)
            | None -> false
        member _.KeyUp(_, _, _, _, _) = ()
        member _.TextInput(text) = if text <> "" then replaceSelection text
        member _.Blur() =
            anchor <- cursor
            dragging <- false
