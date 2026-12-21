/// Browser single-line editor for the Wisp entry well.
module App.Shell.TextField

open System
open Rbt.Renderer
open Wisp.Reactive
open Wisp.Layout

#if !RBT
/// Host clipboard hooks. Default to a process-local buffer until the platform provides one.
let mutable private localClipboard = ""
let mutable clipboardGet : unit -> string option =
    fun () -> if localClipboard = "" then None else Some localClipboard
let mutable clipboardSet : string -> unit = fun s -> localClipboard <- s
#endif

type TextFieldStyle = {
    FontSize: float
    Text: Color
    Placeholder: Color
    Selection: Color
    Caret: Color
}

type private History = ResizeArray<struct (string * int * int)>

let private push (history: History) text cursor anchor =
    if history.Count = 64 then history.RemoveAt(0)
    history.Add(struct (text, cursor, anchor))

let private isWord c = Char.IsLetterOrDigit c || c = '_'

let private previousWord (text: string) cursor =
    let mutable i = cursor
    while i > 0 && not (isWord text.[i - 1]) do i <- i - 1
    while i > 0 && isWord text.[i - 1] do i <- i - 1
    i

let private nextWord (text: string) cursor =
    let mutable i = cursor
    while i < text.Length && isWord text.[i] do i <- i + 1
    while i < text.Length && not (isWord text.[i]) do i <- i + 1
    i

type TextField(value: Signal<string>, placeholder: string, style: TextFieldStyle) =
    let id = Focus.newId ()
    let element = Element()
    let mutable cursor = 0
    let mutable anchor = 0
    let mutable scrollX = 0.0
    let mutable dragging = false
    let mutable onSubmit : string -> unit = ignore
#if RBT
    // An address field must not inherit another process's clipboard.
    let mutable clipboard = None
#endif
    let undo = History()
    let redo = History()
    let mutable lastText = value.Peek()

    member private this.Bind() =
        element.LayoutFn <- fun e c ->
            let f = Font.regular ()
            let lineHeight = Text.ascender f style.FontSize - Text.descender f style.FontSize
            e.Size <- BoxConstraints.constrain c { W = c.MaxW; H = lineHeight }
        element.PaintFn <- fun e x y ->
            let t: string = this.Current()
            let f = Font.regular ()
            let widthOf (s: string) = if s = "" then 0.0 else Text.measureWidth f style.FontSize s
            let focused = this.IsFocused
            let w, h = e.Size.W, e.Size.H
            // Keep the caret inside the visible window.
            let caretX = if focused then widthOf (t.Substring(0, cursor)) else 0.0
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
                if focused && cursor <> anchor then
                    let anchorX = widthOf (t.Substring(0, anchor))
                    let sx = x - scrollX + min anchorX caretX
                    [ FillRect(rect sx y (abs (anchorX - caretX)) h, style.Selection) ]
                else []
            let caret =
                if focused then [ FillRect(rect (x - scrollX + caretX) y 1.0 h, style.Caret) ] else []
            let clip = [ MoveTo(vec2 x y); LineTo(vec2 (x + w) y); LineTo(vec2 (x + w) (y + h)); LineTo(vec2 x (y + h)); Close ]
            [ Cmd.Clip(clip, NonZero, sel @ body @ caret) ]
        element.OnPointer <- Some(fun kind lx _ ->
            match kind with
            | Down ->
                this.TakeFocus()
                cursor <- this.IndexAt(lx)
                anchor <- cursor
                dragging <- true
            | Move -> if dragging then cursor <- this.IndexAt(lx)
            | Up -> dragging <- false)

    /// The signal can be rewritten from outside (navigation), so re-clamp before every use.
    member private _.Current() =
        let t = value.Peek()
        if t <> lastText then
            undo.Clear()
            redo.Clear()
            lastText <- t
        cursor <- max 0 (min cursor t.Length)
        anchor <- max 0 (min anchor t.Length)
        t

    member private _.ReplaceRange(text: string, start, finish, insert: string) =
        let next = text.Substring(0, start) + insert + text.Substring(finish)
        if next <> text then
            push undo text cursor anchor
            redo.Clear()
            lastText <- next
            value.Value <- next
        cursor <- start + insert.Length
        anchor <- cursor

    member private this.ReplaceSelection(insert) =
        let text = this.Current()
        this.ReplaceRange(text, min cursor anchor, max cursor anchor, insert)

    member private _.Restore(source: History, target: History, text) =
        if source.Count > 0 then
            let last = source.Count - 1
            let struct (previous, position, selectionStart) = source.[last]
            source.RemoveAt(last)
            push target text cursor anchor
            lastText <- previous
            value.Value <- previous
            cursor <- position
            anchor <- selectionStart
        true

    /// Locate the nearest advance without shaping every prefix of a long URL.
    member private this.IndexAt(lx: float) =
        let t = this.Current()
        let target = lx + scrollX
        let font = Font.regular ()
        let width i = if i = 0 then 0.0 else Text.measureWidth font style.FontSize (t.Substring(0, i))
        let mutable lo = 0
        let mutable hi = t.Length
        while hi - lo > 1 do
            let mid = (hi + lo) / 2
            if width mid < target then lo <- mid else hi <- mid
        if target - width lo <= width hi - target then lo else hi

    member private this.TakeFocus() =
        if not this.IsFocused then Focus.focusRaw id (this :> IRawInputSink)

    // Bind handlers after construction. Capturing a recursive constructor
    // self-reference here would leave RBT with an invalid raw input sink.
    member this.Element =
        if element.OnPointer.IsNone then this.Bind()
        element
    member _.FocusId = id
    member _.IsFocused = Focus.currentId.Peek() = id
    member _.OnSubmit with get () = onSubmit and set f = onSubmit <- f

    /// Focus programmatically (keyboard shortcut): selects the whole value, ready to overtype.
    member this.Focus() =
        this.TakeFocus()
        let t = this.Current()
        anchor <- 0
        cursor <- t.Length

    member this.Blur() = if this.IsFocused then Focus.blur ()

    /// Apply one named key (as produced by App.KeyMap.translate). Returns true when consumed.
    member this.HandleKey(key: string, shift: bool, ctrl: bool) : bool =
        let t = this.Current()
        let moveTo pos =
            cursor <- pos
            if not shift then anchor <- pos
        let first, last = min cursor anchor, max cursor anchor
#if RBT
        let clipboardSet text = clipboard <- Some text
        let clipboardGet () = clipboard
#endif
        match key with
        | "Enter" -> onSubmit t; true
        | "Escape" -> Focus.blur (); true
        | "ArrowLeft" when ctrl -> moveTo (previousWord t cursor); true
        | "ArrowRight" when ctrl -> moveTo (nextWord t cursor); true
        | "ArrowLeft" ->
            moveTo (if first <> last && not shift then first else max 0 (cursor - 1))
            true
        | "ArrowRight" ->
            moveTo (if first <> last && not shift then last else min t.Length (cursor + 1))
            true
        | "Home" -> moveTo 0; true
        | "End" -> moveTo t.Length; true
        | "Backspace" ->
            if first <> last then this.ReplaceSelection("")
            elif cursor > 0 then this.ReplaceRange(t, (if ctrl then previousWord t cursor else cursor - 1), cursor, "")
            true
        | "Delete" ->
            if first <> last then this.ReplaceSelection("")
            elif cursor < t.Length then this.ReplaceRange(t, cursor, (if ctrl then nextWord t cursor else cursor + 1), "")
            true
        | k when ctrl ->
            match k with
            | "a" | "A" -> anchor <- 0; cursor <- t.Length; true
            | "z" | "Z" when shift -> this.Restore(redo, undo, t)
            | "z" | "Z" -> this.Restore(undo, redo, t)
            | "y" | "Y" -> this.Restore(redo, undo, t)
            | "c" | "C" | "x" | "X" ->
                if first <> last then
                    clipboardSet (t.Substring(first, last - first))
                    if k = "x" || k = "X" then this.ReplaceSelection("")
                true
            | "v" | "V" ->
                match clipboardGet () with
                | Some pasted -> this.ReplaceSelection(pasted.Replace("\r", "").Replace("\n", " "))
                | None -> ()
                true
            | _ -> false
        | k when k.Length = 1 -> this.ReplaceSelection(k); true
        | _ -> false

    interface IRawInputSink with
        member this.KeyDown(keycode, _keysym, shift, ctrl, _alt) =
            match App.KeyMap.translate keycode shift with
            | Some key -> this.HandleKey(key, shift, ctrl)
            | None -> false
        member _.KeyUp(_, _, _, _, _) = ()
        member this.TextInput(text) = if text <> "" then this.ReplaceSelection(text)
        member _.Blur() =
            anchor <- cursor
            dragging <- false
