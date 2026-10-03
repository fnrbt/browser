/// Render widget layout trees to Rbt.Renderer.Cmd lists
module App.Ui.Render

open Rbt.Renderer
open App.Ui.Widget
open App.Ui.Layout

/// Convert a WRect to a Rbt.Renderer.Rect
let private toRect (r: WRect) : Rect =
    rect (float r.X) (float r.Y) (float r.Width) (float r.Height)

/// Render a layout node to a Cmd list
let rec paint (node: LayoutNode) : Cmd list =
    match node.Widget with
    | Empty -> []

    | Text(content, fontSize, color, bold) ->
        let font = if bold then getBoldFont() else getDefaultFont()
        let ascent = Text.ascender font (float fontSize)
        let y = float node.Bounds.Y + ascent
        let runs = Text.layout font (float fontSize) content
        [ DrawGlyphs(vec2 (float node.Bounds.X) y, runs, Solid color) ]

    | Image(buffer) ->
        let srcRect = rect 0.0 0.0 (float buffer.W) (float buffer.H)
        let dstRect = toRect node.Bounds
        [ DrawImage(buffer, srcRect, dstRect, true) ]

    | Canvas(cmds, _, _) ->
        if cmds.IsEmpty then []
        else [ Group(Matrix3x2.translate (float node.Bounds.X) (float node.Bounds.Y), 1.0, cmds) ]

    | Box(color, radius, _) ->
        let r = toRect node.Bounds
        let boxCmd =
            if color.A = 0uy then []
            elif radius > 0.0f then [ FillRoundedRect(r, float radius * 1.0<px>, color) ]
            else [ FillRect(r, color) ]
        let childCmds = node.Children |> List.collect paint
        boxCmd @ childCmds

    | Scrollable(state, _) ->
        let b = node.Bounds
        let clipPath = [ MoveTo(vec2 (float b.X) (float b.Y))
                         LineTo(vec2 (float (b.X + b.Width)) (float b.Y))
                         LineTo(vec2 (float (b.X + b.Width)) (float (b.Y + b.Height)))
                         LineTo(vec2 (float b.X) (float (b.Y + b.Height)))
                         PathSeg.Close ]
        let childCmds = node.Children |> List.collect paint
        let clipped = [ Clip(clipPath, NonZero, childCmds) ]

        let contentH = state.ContentHeight.Peek()
        let viewportH = state.ViewportHeight.Peek()
        let scrollbar =
            if contentH > viewportH then
                let trackW = 8.0
                let trackX = float (b.X + b.Width) - trackW
                let trackY = float b.Y
                let trackH = float b.Height
                let trackRect = rect trackX trackY trackW trackH
                let trackColor = Color.rgba 0uy 0uy 0uy 20uy

                let thumbH = max 20.0 (trackH * float viewportH / float contentH)
                let scrollRange = trackH - thumbH
                let maxOffset = max 1.0f (contentH - viewportH)
                let thumbY = trackY + scrollRange * float (state.Offset.Peek()) / float maxOffset
                let thumbRect = rect trackX thumbY trackW thumbH
                let thumbColor = Color.rgba 0uy 0uy 0uy 80uy

                [ FillRoundedRect(trackRect, 4.0<px>, trackColor)
                  FillRoundedRect(thumbRect, 4.0<px>, thumbColor) ]
            else []

        clipped @ scrollbar

    | _ ->
        // For all other widget types (Padding, Center, SizedBox, Expanded, Row, Column,
        // Clickable, Hoverable, Dynamic) - just render children
        node.Children |> List.collect paint

/// Build and render a widget tree within given bounds
let renderWidget (widget: Widget) (width: int) (height: int) : Cmd list =
    let bounds = { X = 0.0f; Y = 0.0f; Width = float32 width; Height = float32 height }
    let layoutNode = layout widget bounds
    paint layoutNode

/// Render a widget tree with a background clear
let renderWidgetWithBackground (widget: Widget) (width: int) (height: int) (bgColor: Color) : Cmd list =
    [ Clear bgColor ] @ renderWidget widget width height
