/// Damage tracking: diff layout frames, compute dirty rectangles, clip painting
module Browser.DamageTracker

open Browser.MutableDom
open Browser.IncrementalLayout
open Browser.DrawOp
open Browser.BoxModel
/// Axis-aligned rectangle
type Rect = { x: float; y: float; width: float; height: float }

let unionRect (a: Rect) (b: Rect) : Rect =
    let x = min a.x b.x
    let y = min a.y b.y
    let right = max (a.x + a.width) (b.x + b.width)
    let bottom = max (a.y + a.height) (b.y + b.height)
    { x = x; y = y; width = right - x; height = bottom - y }

let intersects (a: Rect) (b: Rect) : bool =
    a.x < b.x + b.width &&
    a.x + a.width > b.x &&
    a.y < b.y + b.height &&
    a.y + a.height > b.y

/// Collect all boxes with absolute screen positions and recomputed flag
let rec collectAbsoluteUnder (parentRecomputed: bool) (box: MLayoutBox) (absX: float) (absY: float) : (NodeId * (Rect * bool)) list =
    let x = absX + box.x
    let y = absY + box.y
    let thisRect = { x = x; y = y; width = box.width; height = box.height }
    // A cache hit clears the flag on its root only: the boxes below it keep the flags of the pass
    // that computed them.
    let recomputed = parentRecomputed && box.recomputed
    let childRects = box.children |> List.collect (fun c -> collectAbsoluteUnder recomputed c x y)
    (box.nodeId, (thisRect, recomputed)) :: childRects

let collectAbsolute (box: MLayoutBox) (absX: float) (absY: float) : (NodeId * (Rect * bool)) list =
    collectAbsoluteUnder true box absX absY

/// Diff two layout trees, return dirty rectangles.
/// oldRoot = None means first frame (everything dirty).
let diffLayouts (oldRoot: MLayoutBox option) (newRoot: MLayoutBox) : Rect list =
    let newBoxes = collectAbsolute newRoot 0.0 0.0 |> Map.ofList

    match oldRoot with
    | None ->
        // First frame: entire page is dirty
        [{ x = newRoot.x; y = newRoot.y; width = newRoot.width; height = newRoot.height }]
    | Some oldRoot ->
        let oldBoxes = collectAbsolute oldRoot 0.0 0.0 |> Map.ofList
        let allIds = Set.union (oldBoxes |> Map.toSeq |> Seq.map fst |> Set.ofSeq)
                               (newBoxes |> Map.toSeq |> Seq.map fst |> Set.ofSeq)

        allIds |> Set.toList |> List.choose (fun id ->
            match Map.tryFind id oldBoxes, Map.tryFind id newBoxes with
            | Some (oldRect, _), Some (newRect, recomputed) when oldRect = newRect && not recomputed ->
                None  // Unchanged geometry and not recomputed
            | Some (oldRect, _), Some (newRect, _) ->
                Some (unionRect oldRect newRect)  // Geometry changed or style recomputed
            | None, Some (newRect, _) ->
                Some newRect  // Added node
            | Some (oldRect, _), None ->
                Some oldRect  // Removed node
            | None, None -> None
        )

/// Paint a layout tree, clipped to dirty rectangles.
/// Skips subtrees entirely outside all dirty rects.
let rec paintClipped (box: MLayoutBox) (dirtyRects: Rect list) (absX: float) (absY: float) : DrawOp list =
    let x = absX + box.x
    let y = absY + box.y
    let thisRect = { x = x; y = y; width = box.width; height = box.height }

    // Skip if entirely outside all dirty rects
    if not (dirtyRects |> List.exists (intersects thisRect)) then
        []
    else
        let ops = ResizeArray<DrawOp>()

        // Background
        match box.style.BackgroundColor with
        | Some bg ->
            ops.Add(SetFillColor bg)
            ops.Add(FillRect(x, y, box.width, box.height))
        | None -> ()

        // Borders
        let borders = box.style.BoxModel.Border
        if borders.Top.Style <> NoBorder && borders.Top.Width > 0.0 then
            ops.Add(SetStrokeColor borders.Top.Color)
            ops.Add(SetLineWidth borders.Top.Width)
            ops.Add(DrawLine(x, y, x + box.width, y, DrawOp.Solid))
        if borders.Right.Style <> NoBorder && borders.Right.Width > 0.0 then
            ops.Add(SetStrokeColor borders.Right.Color)
            ops.Add(SetLineWidth borders.Right.Width)
            ops.Add(DrawLine(x + box.width, y, x + box.width, y + box.height, DrawOp.Solid))
        if borders.Bottom.Style <> NoBorder && borders.Bottom.Width > 0.0 then
            ops.Add(SetStrokeColor borders.Bottom.Color)
            ops.Add(SetLineWidth borders.Bottom.Width)
            ops.Add(DrawLine(x, y + box.height, x + box.width, y + box.height, DrawOp.Solid))
        if borders.Left.Style <> NoBorder && borders.Left.Width > 0.0 then
            ops.Add(SetStrokeColor borders.Left.Color)
            ops.Add(SetLineWidth borders.Left.Width)
            ops.Add(DrawLine(x, y, x, y + box.height, DrawOp.Solid))

        // Text content
        match box.text with
        | Some text ->
            // Selection highlight
            match Browser.Selection.getSelection() with
            | Some sel ->
                match Browser.Selection.getDomRoot() with
                | Some root ->
                    let norm = Browser.Selection.normalize root sel
                    match Browser.Selection.getSelectionForNode norm box.nodeId text.Length root with
                    | Some (startChar, endChar) ->
                        let charWidth = box.style.FontSize * 0.6
                        let letterSpacing = box.style.LetterSpacing |> Option.defaultValue 0.0
                        let highlightX = x + float startChar * (charWidth + letterSpacing)
                        let highlightW = float (endChar - startChar) * (charWidth + letterSpacing)
                        ops.Add(SetFillColor (Color.rgba 51uy 144uy 255uy 102uy))
                        ops.Add(FillRect(highlightX, y, highlightW, box.style.FontSize * 1.15))
                    | None -> ()
                | None -> ()
            | None -> ()

            // Caret rendering
            match Browser.Selection.getCaretForNode box.nodeId text.Length with
            | Some caretOffset when Browser.Selection.caretVisible ->
                let charWidth = box.style.FontSize * 0.6
                let letterSpacing = box.style.LetterSpacing |> Option.defaultValue 0.0
                let caretX = x + float caretOffset * (charWidth + letterSpacing)
                ops.Add(SetFillColor Color.black)
                ops.Add(FillRect(caretX, y, 1.5, box.style.FontSize * 1.15))
            | _ -> ()

            ops.Add(SetFillColor box.style.Color)
            // Use default weight and style for damage tracker (simplified)
            for op in Browser.Fonts.fallbackTextOps box.style.FontFamily box.style.FontSize 400 false text x (y + box.style.FontSize) do
                ops.Add op
        | None -> ()

        // Apply clipping if overflow is hidden/scroll/auto
        let hasOverflowClip =
            box.style.OverflowX = Some Style.Clip || box.style.OverflowY = Some Style.Clip

        let shouldClip =
            match box.style.OverflowX, box.style.OverflowY with
            | Some Style.Hidden, _ | _, Some Style.Hidden
            | Some Style.Scroll, _ | _, Some Style.Scroll
            | Some Style.Auto, _ | _, Some Style.Auto
            | Some Style.Clip, _ | _, Some Style.Clip -> true
            | _ -> false

        if shouldClip then
            let border = box.style.BoxModel.Border
            let padding = box.style.BoxModel.Padding
            let clipBox = if hasOverflowClip then box.style.OverflowClipBox |> Option.defaultValue Style.ClipPaddingBox else Style.ClipPaddingBox
            let clipMargin = if hasOverflowClip then box.style.OverflowClipMargin |> Option.defaultValue 0.0 else 0.0
            let (originX, originY, originWidth, originHeight) =
                match clipBox with
                | Style.ClipBorderBox ->
                    (x, y, box.width, box.height)
                | Style.ClipPaddingBox | Style.ClipText ->
                    (x + border.Left.Width,
                     y + border.Top.Width,
                     max 0.0 (box.width - border.Left.Width - border.Right.Width),
                     max 0.0 (box.height - border.Top.Width - border.Bottom.Width))
                | Style.ClipContentBox ->
                    (x + border.Left.Width + padding.Left,
                     y + border.Top.Width + padding.Top,
                     max 0.0 (box.width - border.Left.Width - border.Right.Width - padding.Left - padding.Right),
                     max 0.0 (box.height - border.Top.Width - border.Bottom.Width - padding.Top - padding.Bottom))
            let clipX = originX - clipMargin
            let clipY = originY - clipMargin
            let clipWidth = originWidth + clipMargin * 2.0
            let clipHeight = originHeight + clipMargin * 2.0
            ops.Add(SaveClip(clipX, clipY, clipWidth, clipHeight))

        // Children (recursively, still clipped)
        for child in box.children do
            ops.AddRange(paintClipped child dirtyRects x y)

        if shouldClip then
            ops.Add(RestoreClip)

        ops |> List.ofSeq

/// Draw dirty rect outlines for visualization
let paintDirtyRects (dirtyRects: Rect list) : DrawOp list =
    dirtyRects |> List.collect (fun rect ->
        [
            SetStrokeColor (Color.rgba 255uy 0uy 0uy 200uy)
            SetLineWidth 3.0
            StrokeRect(rect.x, rect.y, rect.width, rect.height)
        ]
    )
