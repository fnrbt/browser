/// Attribute grammar layout engine
/// Inherited attributes flow down, synthesized attributes bubble up
module Browser.Layout

open Browser.Dom
open Browser.Style
open Browser.DrawOp
open Browser.TextLayout
open Browser.StyleTree

// Module alias to disambiguate Element type from Element module
module E = Browser.Dom.Element

/// Inherited attributes (from parent to child)
type Inherited = {
    ContainingWidth: float  // Available width for this element
    ParentStyle: Style      // Parent's computed style
}

/// Synthesized attributes (from children to parent)
type Synthesized = {
    Width: float            // Actual width after layout
    Height: float           // Actual height after layout
}

/// Layout box with position and dimensions
type LayoutBox = {
    Element: Element
    Style: Style
    X: float
    Y: float
    Width: float
    Height: float
    Children: LayoutBox list
}

/// Layout text node
let layoutText (inh: Inherited) (style: Style) (text: string) : Synthesized * LayoutBox =
    let whiteSpace = parseWhiteSpace style.WhiteSpace
    let textAlign = parseTextAlign style.TextAlign

    // Apply text transformations
    let transformedText = applyTextTransform text style.TextTransform

    // Break into words and measure
    let words = breakWords transformedText whiteSpace
    let measuredWords = words |> List.map (measureWord style)

    // For simple text nodes, layout on single line
    let lines = layoutWords measuredWords inh.ContainingWidth textAlign whiteSpace style.WordSpacing

    // Calculate total dimensions
    let width = if lines.IsEmpty then 0.0 else lines |> List.map (fun l -> l.Width) |> List.max
    let height = lines |> List.sumBy (fun l -> l.Height)

    let syn = { Width = width; Height = height }
    let box = {
        Element = Text text
        Style = style
        X = 0.0
        Y = 0.0
        Width = width
        Height = height
        Children = []
    }
    (syn, box)

/// Table layout helpers
module TableHelpers =
    /// Extract colspan and rowspan from element attributes
    let getCellSpan (elem: Element) : int * int =
        let colSpan =
            match E.attr "colspan" elem with
            | Some s ->
                match System.Int32.TryParse(s : string) with
                | (true, n) when n > 0 -> n
                | _ -> 1
            | None -> 1

        let rowSpan =
            match E.attr "rowspan" elem with
            | Some s ->
                match System.Int32.TryParse(s : string) with
                | (true, n) when n > 0 -> n
                | _ -> 1
            | None -> 1

        (colSpan, rowSpan)

    /// Column specification from <col> or <colgroup>
    type ColumnSpec = {
        Width: float option
        BackgroundColor: DrawOp.Color option
        Span: int  // How many columns this spec applies to
    }

    /// Extract column specifications from table children
    let extractColumnSpecs (tableChildren: LayoutBox list) : ColumnSpec list =
        let rec extractFromElement (box: LayoutBox) : ColumnSpec list =
            match box.Element with
            | Dom.Colgroup _ ->
                // Colgroup can contain col elements or have a span attribute
                if List.isEmpty box.Children then
                    // No children, check span attribute
                    let span =
                        match E.attr "span" box.Element with
                        | Some s ->
                            match System.Int32.TryParse(s : string) with
                            | (true, n) when n > 0 -> n
                            | _ -> 1
                        | None -> 1
                    [{
                        Width = box.Style.Width
                        BackgroundColor = box.Style.BackgroundColor
                        Span = span
                    }]
                else
                    // Extract specs from col children
                    box.Children |> List.collect extractFromElement
            | Dom.Col _ ->
                let span =
                    match E.attr "span" box.Element with
                    | Some s ->
                        match System.Int32.TryParse(s : string) with
                        | (true, n) when n > 0 -> n
                        | _ -> 1
                    | None -> 1
                [{
                    Width = box.Style.Width
                    BackgroundColor = box.Style.BackgroundColor
                    Span = span
                }]
            | _ -> []

        tableChildren |> List.collect extractFromElement

    /// Expand column specs with span into individual column specs
    let expandColumnSpecs (specs: ColumnSpec list) : ColumnSpec list =
        specs
        |> List.collect (fun spec ->
            List.replicate spec.Span { spec with Span = 1 })

    /// Measure content width for a table cell
    let rec measureCellWidth (box: LayoutBox) : float =
        match box.Style.Width with
        | Some w -> w
        | None ->
            // Simple heuristic: sum children or default
            if List.isEmpty box.Children then
                100.0  // Default cell width
            else
                box.Children
                |> List.map measureCellWidth
                |> List.sum
                |> max 50.0

    /// Grid cell position tracking
    type GridCell = {
        RowIndex: int
        ColIndex: int
        Cell: LayoutBox
        ColSpan: int
        RowSpan: int
    }

    /// Build grid with spanning cells
    let buildCellGrid (rows: LayoutBox list) : GridCell list * int =
        let mutable grid = []
        let mutable maxCols = 0
        let mutable occupiedCells = Set.empty<int * int>  // (row, col) pairs

        for rowIdx = 0 to rows.Length - 1 do
            let row = rows.[rowIdx]
            let mutable colIdx = 0

            for cell in row.Children do
                // Find next unoccupied column
                while occupiedCells.Contains(rowIdx, colIdx) do
                    colIdx <- colIdx + 1

                let (colSpan, rowSpan) = getCellSpan cell.Element

                // Add to grid
                grid <- {
                    RowIndex = rowIdx
                    ColIndex = colIdx
                    Cell = cell
                    ColSpan = colSpan
                    RowSpan = rowSpan
                } :: grid

                // Mark cells as occupied
                for r = rowIdx to min (rowIdx + rowSpan - 1) (rows.Length - 1) do
                    for c = colIdx to (colIdx + colSpan - 1) do
                        occupiedCells <- occupiedCells.Add(r, c)

                maxCols <- max maxCols (colIdx + colSpan)
                colIdx <- colIdx + colSpan

        (List.rev grid, maxCols)

    /// Calculate column widths considering spanning cells and column specs
    let calculateColumnWidths (availableWidth: float) (rows: LayoutBox list) (tableLayout: Style.TableLayout option) (columnSpecs: ColumnSpec list) : float list =
        if List.isEmpty rows then []
        else
            let (grid, numCols) = buildCellGrid rows

            if numCols = 0 then []
            else
                // Initialize widths from column specs if provided
                let initialWidths = Array.create numCols 0.0
                for i = 0 to min (columnSpecs.Length - 1) (numCols - 1) do
                    match columnSpecs.[i].Width with
                    | Some w -> initialWidths.[i] <- w
                    | None -> ()

                // Continue with layout algorithm, using initialWidths as baseline
                match tableLayout with
                | Some Style.TableFixed ->
                    // Fixed layout: use column specs, then first row, then equal distribution
                    let widths = Array.copy initialWidths

                    // Fill in from first row if not specified by column specs
                    let firstRowCells =
                        grid
                        |> List.filter (fun cell -> cell.RowIndex = 0)
                        |> List.sortBy (fun cell -> cell.ColIndex)

                    if not (List.isEmpty firstRowCells) then
                        for cell in firstRowCells do
                            let cellWidth = measureCellWidth cell.Cell
                            if cell.ColSpan = 1 then
                                if widths.[cell.ColIndex] = 0.0 then
                                    widths.[cell.ColIndex] <- cellWidth
                            else
                                // Distribute across spanned columns
                                let perCol = cellWidth / float cell.ColSpan
                                for i = cell.ColIndex to (cell.ColIndex + cell.ColSpan - 1) do
                                    if i < numCols && widths.[i] = 0.0 then
                                        widths.[i] <- perCol

                    // Fill in any missing columns with equal width
                    let totalFixed = Array.sum widths
                    if totalFixed < availableWidth then
                        let remaining = availableWidth - totalFixed
                        let unsetCount = widths |> Array.filter (fun w -> w = 0.0) |> Array.length
                        if unsetCount > 0 then
                            let fillWidth = remaining / float unsetCount
                            for i = 0 to numCols - 1 do
                                if widths.[i] = 0.0 then
                                    widths.[i] <- fillWidth
                        else
                            // All widths set, scale proportionally
                            let scale = availableWidth / totalFixed
                            for i = 0 to numCols - 1 do
                                widths.[i] <- widths.[i] * scale

                    Array.toList widths

                | Some Style.TableAuto | None ->
                    // Auto layout: content-based, respecting column specs
                    let minWidths = Array.copy initialWidths

                    // First pass: non-spanning cells
                    for gridCell in grid do
                        if gridCell.ColSpan = 1 then
                            let cellWidth = measureCellWidth gridCell.Cell
                            minWidths.[gridCell.ColIndex] <- max minWidths.[gridCell.ColIndex] cellWidth

                    // Second pass: spanning cells - distribute their width
                    for gridCell in grid do
                        if gridCell.ColSpan > 1 then
                            let cellWidth = measureCellWidth gridCell.Cell
                            let spanCols = [gridCell.ColIndex .. (gridCell.ColIndex + gridCell.ColSpan - 1)]
                            let currentSpanWidth = spanCols |> List.sumBy (fun i -> minWidths.[i])

                            if cellWidth > currentSpanWidth then
                                // Distribute extra width evenly across spanned columns
                                let extraWidth = (cellWidth - currentSpanWidth) / float gridCell.ColSpan
                                for i in spanCols do
                                    minWidths.[i] <- minWidths.[i] + extraWidth

                    // Distribute available width
                    let totalMinWidth = Array.sum minWidths
                    if totalMinWidth <= availableWidth then
                        // Scale up to fill available width
                        minWidths
                        |> Array.map (fun w -> w * (availableWidth / totalMinWidth))
                        |> Array.toList
                    else
                        // Use min widths (will overflow)
                        Array.toList minWidths

    /// Layout table with auto-sizing and spanning support
    let layoutTableBox (availableWidth: float) (tableBox: LayoutBox) : LayoutBox =
        // Extract rows
        let rows = tableBox.Children

        if List.isEmpty rows then
            tableBox
        else
            // Get border spacing if border-collapse is separate
            let (hSpacing, vSpacing) =
                match tableBox.Style.BorderCollapse with
                | Some Style.Collapse ->
                    (0.0, 0.0)  // No spacing for collapsed borders
                | Some Style.Separate | None ->
                    match tableBox.Style.BorderSpacing with
                    | Some spacing -> (spacing.Horizontal, spacing.Vertical)
                    | None -> (2.0, 2.0)  // Default spacing

            // Extract column specifications from col/colgroup elements
            let columnSpecs =
                extractColumnSpecs tableBox.Children
                |> expandColumnSpecs

            // Calculate column widths (handles colspan, table-layout, and column specs)
            let columnWidths = calculateColumnWidths availableWidth rows tableBox.Style.TableLayout columnSpecs

            // Build grid with spanning information
            let (grid, numCols) = buildCellGrid rows

            // Calculate row heights (considering rowspan)
            let rowHeights = Array.create rows.Length 40.0

            for gridCell in grid do
                if gridCell.RowSpan = 1 then
                    let cellHeight = max 40.0 gridCell.Cell.Height
                    rowHeights.[gridCell.RowIndex] <- max rowHeights.[gridCell.RowIndex] cellHeight

            // Handle rowspan cells - distribute their height
            for gridCell in grid do
                if gridCell.RowSpan > 1 then
                    let cellHeight = max 40.0 gridCell.Cell.Height
                    let spanRows = [gridCell.RowIndex .. min (gridCell.RowIndex + gridCell.RowSpan - 1) (rows.Length - 1)]
                    let currentSpanHeight = spanRows |> List.sumBy (fun i -> rowHeights.[i])

                    if cellHeight > currentSpanHeight then
                        // Distribute extra height evenly across spanned rows
                        let extraHeight = (cellHeight - currentSpanHeight) / float gridCell.RowSpan
                        for i in spanRows do
                            rowHeights.[i] <- rowHeights.[i] + extraHeight

            // Calculate row Y positions with vertical spacing
            let rowYPositions = Array.create rows.Length 0.0
            let mutable currentY = vSpacing  // Start with spacing at top
            for i = 0 to rows.Length - 1 do
                rowYPositions.[i] <- currentY
                currentY <- currentY + rowHeights.[i] + vSpacing

            // Layout cells using grid
            let mutable occupiedCells = Set.empty<int * int>
            let layoutRows =
                rows
                |> List.mapi (fun rowIdx row ->
                    let mutable colIdx = 0
                    let cellsInRow =
                        row.Children
                        |> List.map (fun cell ->
                            // Find next unoccupied column
                            while occupiedCells.Contains(rowIdx, colIdx) do
                                colIdx <- colIdx + 1

                            let (colSpan, rowSpan) = getCellSpan cell.Element

                            // Calculate cell width (sum of spanned columns + spacing between them)
                            let cellWidth =
                                [colIdx .. min (colIdx + colSpan - 1) (columnWidths.Length - 1)]
                                |> List.sumBy (fun i -> columnWidths.[i])
                                // Add spacing between spanned columns (colSpan - 1 gaps)
                                |> fun w -> if colSpan > 1 then w + hSpacing * float (colSpan - 1) else w

                            // Calculate cell height (sum of spanned rows + spacing between them)
                            let cellHeight =
                                [rowIdx .. min (rowIdx + rowSpan - 1) (rows.Length - 1)]
                                |> List.sumBy (fun i -> rowHeights.[i])
                                // Add spacing between spanned rows (rowSpan - 1 gaps)
                                |> fun h -> if rowSpan > 1 then h + vSpacing * float (rowSpan - 1) else h

                            // Calculate X position with horizontal spacing
                            let cellX =
                                hSpacing +  // Start with spacing at left
                                ([0 .. colIdx - 1]
                                 |> List.sumBy (fun i ->
                                     if i < columnWidths.Length then
                                         columnWidths.[i] + hSpacing  // Column width + spacing
                                     else 0.0))

                            // Mark cells as occupied
                            for r = rowIdx to min (rowIdx + rowSpan - 1) (rows.Length - 1) do
                                for c = colIdx to (colIdx + colSpan - 1) do
                                    occupiedCells <- occupiedCells.Add(r, c)

                            // Apply column background color if cell doesn't have one
                            let cellStyle =
                                if cell.Style.BackgroundColor.IsNone && colIdx < columnSpecs.Length then
                                    match columnSpecs.[colIdx].BackgroundColor with
                                    | Some bgColor -> { cell.Style with BackgroundColor = Some bgColor }
                                    | None -> cell.Style
                                else
                                    cell.Style

                            let layoutCell = {
                                cell with
                                    X = cellX
                                    Y = 0.0
                                    Width = cellWidth
                                    Height = cellHeight
                                    Style = cellStyle
                            }

                            colIdx <- colIdx + colSpan
                            layoutCell)

                    // Create row box
                    let rowWidth = List.sum columnWidths + hSpacing * float (numCols + 1)
                    {
                        row with
                            X = 0.0
                            Y = rowYPositions.[rowIdx]
                            Width = rowWidth
                            Height = rowHeights.[rowIdx]
                            Children = cellsInRow
                    })

            // Return table box with laid out rows
            // Total width = sum of columns + spacing (left + right + between)
            let tableWidth = List.sum columnWidths + hSpacing * float (numCols + 1)
            {
                tableBox with
                    Width = tableWidth
                    Height = currentY
                    Children = layoutRows
            }

/// Layout rules (attribute grammar productions)
module Rules =
    /// Main layout function from styled node (preferred path)
    let rec layoutStyled (inh: Inherited) (node: StyledNode) : Synthesized * LayoutBox =
        let style = node.Style

        match node.Element with
        | Text text ->
            layoutText inh style text

        | Img _ | Dom.Col _ ->
            // Fixed size for images and column specs (col has no visual output)
            let w = style.Width |> Option.defaultValue 100.0
            let h = style.Height |> Option.defaultValue 0.0  // Col has no height
            let syn = { Width = w; Height = h }
            let box = {
                Element = node.Element
                Style = style
                X = 0.0
                Y = 0.0
                Width = w
                Height = h
                Children = []
            }
            (syn, box)

        | Dom.Table _ ->
            // Table layout - layout children as rows first
            let (childBoxes, _, _) = layoutBlockStyled inh style node.Children

            // Create temporary box for table layout algorithm
            let tempBox = {
                Element = node.Element
                Style = style
                X = 0.0
                Y = 0.0
                Width = inh.ContainingWidth
                Height = 0.0
                Children = childBoxes
            }

            // Run table layout algorithm
            let tableBox = TableHelpers.layoutTableBox inh.ContainingWidth tempBox

            let syn = { Width = tableBox.Width; Height = tableBox.Height }
            (syn, tableBox)

        | Dom.Colgroup _ | Dom.Thead _ | Dom.Tbody _ | Dom.Tfoot _ | Dom.Caption _ | Dom.Tr _ | Dom.Td _ | Dom.Th _ ->
            // Table structural elements - layout children normally
            let (childBoxes, contentWidth, contentHeight) = layoutBlockStyled inh style node.Children

            let width = style.Width |> Option.defaultValue contentWidth
            let height = style.Height |> Option.defaultValue contentHeight

            let syn = { Width = width; Height = height }
            let box = {
                Element = node.Element
                Style = style
                X = 0.0
                Y = 0.0
                Width = width
                Height = height
                Children = childBoxes
            }
            (syn, box)

        | Div _ | Span _ | H1 _ | H2 _ | H3 _ | H4 _ | H5 _ | H6 _ | P _ | Ul _ | Ol _ | Li _ | A _ | Header _ | Footer _ | Article _ | Section _ ->
            let (childBoxes, contentWidth, contentHeight) =
                match style.Display with
                | Flex -> layoutFlexStyled inh style node.Children
                | Grid -> layoutGridStyled inh style node.Children
                | Inline when Dom.Element.isInline node.Element -> layoutInlineStyled inh style node.Children
                | _ -> layoutBlockStyled inh style node.Children

            // Compute final dimensions
            let width = style.Width |> Option.defaultValue (min contentWidth inh.ContainingWidth)
            let height = style.Height |> Option.defaultValue contentHeight

            // Apply min/max constraints
            let width = BoxModel.BoxModel.constrainWidth style.BoxModel width
            let height = BoxModel.BoxModel.constrainHeight style.BoxModel height

            let syn = { Width = width; Height = height }
            let box = {
                Element = node.Element
                Style = style
                X = 0.0
                Y = 0.0
                Width = width
                Height = height
                Children = childBoxes
            }
            (syn, box)

    /// Layout flexbox styled children
    and layoutFlexStyled (inh: Inherited) (style: Style) (children: StyledNode list) =
        let paddingLeft = style.BoxModel.Padding.Left
        let paddingTop = style.BoxModel.Padding.Top
        let paddingRight = style.BoxModel.Padding.Right
        let paddingBottom = style.BoxModel.Padding.Bottom

        // Determine main/cross axis
        let flexDir = style.FlexDirection |> Option.defaultValue Row
        let isRow = match flexDir with Row | RowReverse -> true | Column | ColumnReverse -> false
        let isReverse = match flexDir with RowReverse | ColumnReverse -> true | _ -> false

        // Get flexbox properties
        let gap = style.Gap |> Option.defaultValue 0.0
        let flexWrap = style.FlexWrap |> Option.defaultValue NoWrap
        let justifyContent = style.JustifyContent |> Option.defaultValue JustifyFlexStart
        let alignItems = style.AlignItems |> Option.defaultValue AlignStretch
        let alignContent = style.AlignContent |> Option.defaultValue AlignContentStretch

        // Available space
        let availableWidth = inh.ContainingWidth - paddingLeft - paddingRight
        let availableHeight = style.Height |> Option.map (fun h -> h - paddingTop - paddingBottom)

        // Layout children to get their hypothetical sizes
        let childData =
            children
            |> List.map (fun child ->
                let childInh = {
                    ContainingWidth = availableWidth
                    ParentStyle = child.Style
                }
                let (syn, box) = layoutStyled childInh child

                let flexGrow = child.Style.FlexGrow |> Option.defaultValue 0.0
                let flexShrink = child.Style.FlexShrink |> Option.defaultValue 1.0
                let flexBasis =
                    match child.Style.FlexBasis with
                    | Some (FlexBasis.Pixels basis) -> basis
                    | _ ->
                        // Use main axis size or content size
                        if isRow then syn.Width else syn.Height
                let alignSelf = child.Style.AlignSelf |> Option.orElse (Some alignItems)

                (box, syn, flexGrow, flexShrink, flexBasis, alignSelf)
            )
            |> List.toArray

        // Resolve flexible lengths and create lines
        let lines =
            if flexWrap = NoWrap then
                // Single line
                let totalBasis = childData |> Array.sumBy (fun (_, _, _, _, basis, _) -> basis)
                let totalGaps = gap * float (childData.Length - 1)
                let totalWithGaps = totalBasis + totalGaps

                let containerSize = if isRow then availableWidth else (availableHeight |> Option.defaultValue 10000.0)
                let freeSpace = containerSize - totalWithGaps

                let items =
                    if freeSpace > 0.0 then
                        // Distribute extra space via flex-grow
                        let totalGrow = childData |> Array.sumBy (fun (_, _, grow, _, _, _) -> grow)
                        if totalGrow > 0.0 then
                            childData |> Array.map (fun (box, syn, grow, shrink, basis, alignSelf) ->
                                let mainSize = basis + (freeSpace * grow / totalGrow)
                                (box, syn, mainSize, alignSelf)
                            )
                        else
                            childData |> Array.map (fun (box, syn, grow, shrink, basis, alignSelf) ->
                                (box, syn, basis, alignSelf)
                            )
                    else
                        // Shrink via flex-shrink
                        let totalShrink = childData |> Array.sumBy (fun (_, _, _, shrink, basis, _) -> shrink * basis)
                        if totalShrink > 0.0 then
                            childData |> Array.map (fun (box, syn, grow, shrink, basis, alignSelf) ->
                                let mainSize = basis + (freeSpace * shrink * basis / totalShrink)
                                (box, syn, max 0.0 mainSize, alignSelf)
                            )
                        else
                            childData |> Array.map (fun (box, syn, grow, shrink, basis, alignSelf) ->
                                (box, syn, basis, alignSelf)
                            )

                [items |> Array.toList]
            else
                // Wrap into multiple lines
                let mutable currentLine = []
                let mutable currentSize = 0.0
                let mutable lines = []
                let containerSize = if isRow then availableWidth else (availableHeight |> Option.defaultValue 10000.0)

                for (box, syn, grow, shrink, basis, alignSelf) in childData do
                    let itemSize = basis
                    if currentSize + itemSize > containerSize && not (List.isEmpty currentLine) then
                        // Start new line
                        lines <- currentLine :: lines
                        currentLine <- [(box, syn, itemSize, alignSelf)]
                        currentSize <- itemSize + gap
                    else
                        currentLine <- (box, syn, itemSize, alignSelf) :: currentLine
                        currentSize <- currentSize + itemSize + gap

                if not (List.isEmpty currentLine) then
                    lines <- currentLine :: lines

                lines |> List.rev |> List.map List.rev

        // Position items in lines
        let mutable mainPos = paddingTop
        let mutable maxCross = 0.0
        let positionedLines = ResizeArray<_>()

        for line in lines do
            // Calculate line dimensions
            let lineMainSize =
                line
                |> List.sumBy (fun (_, _, mainSize, _) -> mainSize)
                |> fun total -> total + gap * float (line.Length - 1)

            let lineCrossSize =
                line
                |> List.map (fun (_, syn, _, _) -> if isRow then syn.Height else syn.Width)
                |> List.max

            // Apply justify-content on main axis
            let containerMainSize = if isRow then availableWidth else (availableHeight |> Option.defaultValue lineMainSize)
            let freeSpace = containerMainSize - lineMainSize
            let (startOffset, itemSpacing) =
                match justifyContent with
                | JustifyFlexStart -> (paddingLeft, gap)
                | JustifyFlexEnd -> (paddingLeft + freeSpace, gap)
                | JustifyCenter -> (paddingLeft + freeSpace / 2.0, gap)
                | SpaceBetween ->
                    if line.Length > 1 then
                        (paddingLeft, gap + freeSpace / float (line.Length - 1))
                    else
                        (paddingLeft, gap)
                | SpaceAround ->
                    let space = freeSpace / float line.Length
                    (paddingLeft + space / 2.0, gap + space)
                | SpaceEvenly ->
                    let space = freeSpace / float (line.Length + 1)
                    (paddingLeft + space, gap + space)

            // Position items in line
            let mutable crossPos = startOffset
            let positionedItems = ResizeArray<_>()

            for (box, syn, mainSize, alignSelf) in line do
                // Apply align-items/align-self on cross axis
                let crossAlign = alignSelf |> Option.defaultValue alignItems
                let crossOffset =
                    match crossAlign with
                    | AlignFlexStart -> 0.0
                    | AlignFlexEnd -> lineCrossSize - (if isRow then syn.Height else syn.Width)
                    | AlignCenter -> (lineCrossSize - (if isRow then syn.Height else syn.Width)) / 2.0
                    | AlignStretch -> 0.0
                    | AlignBaseline -> 0.0  // Simplified: treat as flex-start

                let finalBox =
                    if isRow then
                        { box with
                            X = crossPos
                            Y = mainPos + crossOffset
                            Width = mainSize
                            Height = if crossAlign = AlignStretch then lineCrossSize else syn.Height
                        }
                    else
                        { box with
                            X = mainPos + crossOffset
                            Y = crossPos
                            Width = if crossAlign = AlignStretch then lineCrossSize else syn.Width
                            Height = mainSize
                        }

                positionedItems.Add(finalBox)
                crossPos <- crossPos + mainSize + itemSpacing

            positionedLines.Add((positionedItems.ToArray() |> Array.toList, lineCrossSize))
            mainPos <- mainPos + lineCrossSize + gap
            maxCross <- max maxCross lineMainSize

        // Flatten positioned boxes
        let allBoxes = positionedLines |> Seq.collect fst |> Seq.toList

        // Apply reverse if needed
        let finalBoxes =
            if isReverse then List.rev allBoxes
            else allBoxes

        // Calculate container dimensions
        let contentWidth = if isRow then maxCross else mainPos
        let contentHeight = if isRow then mainPos else maxCross

        (finalBoxes, contentWidth + paddingLeft + paddingRight, contentHeight + paddingTop + paddingBottom)

    /// Layout grid styled children
    and layoutGridStyled (inh: Inherited) (style: Style) (children: StyledNode list) =
        let paddingLeft = style.BoxModel.Padding.Left
        let paddingTop = style.BoxModel.Padding.Top
        let paddingRight = style.BoxModel.Padding.Right
        let paddingBottom = style.BoxModel.Padding.Bottom

        // Get grid properties
        let colTracks = style.GridTemplateColumns |> Option.defaultValue [GridAuto]
        let rowTracks = style.GridTemplateRows |> Option.defaultValue [GridAuto]
        let gap = style.Gap |> Option.defaultValue 0.0

        let numCols = colTracks.Length
        let numRows = rowTracks.Length

        // Available space
        let availableWidth = inh.ContainingWidth - paddingLeft - paddingRight
        let availableHeight = style.Height |> Option.map (fun h -> h - paddingTop - paddingBottom)

        // Layout children and collect grid placement info
        let childData =
            children
            |> List.mapi (fun i child ->
                let childInh = {
                    ContainingWidth = availableWidth
                    ParentStyle = child.Style
                }
                let (syn, box) = layoutStyled childInh child

                // Determine grid placement (explicit or auto)
                let colPlacement = child.Style.GridColumn
                let rowPlacement = child.Style.GridRow

                (i, box, syn, colPlacement, rowPlacement)
            )

        // Auto-place items without explicit placement
        let mutable autoRow = 0
        let mutable autoCol = 0
        let mutable occupiedCells = Set.empty  // (row, col) pairs

        let placedItems =
            childData
            |> List.map (fun (i, box, syn, colPlacement, rowPlacement) ->
                match colPlacement, rowPlacement with
                | Some { Start = Some colStart; End = colEnd }, Some { Start = Some rowStart; End = rowEnd } ->
                    // Explicit placement
                    let colIdx = colStart - 1  // Convert to 0-based
                    let rowIdx = rowStart - 1
                    let colSpan = match colEnd with | Some e -> e - colStart | None -> 1
                    let rowSpan = match rowEnd with | Some e -> e - rowStart | None -> 1

                    // Mark cells as occupied
                    for r in rowIdx .. (rowIdx + rowSpan - 1) do
                        for c in colIdx .. (colIdx + colSpan - 1) do
                            occupiedCells <- Set.add (r, c) occupiedCells

                    (box, syn, rowIdx, colIdx, rowSpan, colSpan)
                | Some { Span = Some colSpan }, Some { Span = Some rowSpan } ->
                    // Span but no start position - auto-place
                    // Find next available cell
                    let mutable found = false
                    let mutable startRow = autoRow
                    let mutable startCol = autoCol
                    while not found do
                        if not (Set.contains (startRow, startCol) occupiedCells) then
                            // Check if span fits
                            let mutable canFit = true
                            for r in startRow .. (startRow + rowSpan - 1) do
                                for c in startCol .. (startCol + colSpan - 1) do
                                    if Set.contains (r, c) occupiedCells then
                                        canFit <- false
                            if canFit then
                                found <- true
                                for r in startRow .. (startRow + rowSpan - 1) do
                                    for c in startCol .. (startCol + colSpan - 1) do
                                        occupiedCells <- Set.add (r, c) occupiedCells
                            else
                                startCol <- startCol + 1
                                if startCol >= numCols then
                                    startCol <- 0
                                    startRow <- startRow + 1
                        else
                            startCol <- startCol + 1
                            if startCol >= numCols then
                                startCol <- 0
                                startRow <- startRow + 1

                    autoRow <- startRow
                    autoCol <- startCol + colSpan
                    if autoCol >= numCols then
                        autoCol <- 0
                        autoRow <- autoRow + 1

                    (box, syn, startRow, startCol, rowSpan, colSpan)
                | _ ->
                    // Auto-place
                    // Find next available cell
                    while Set.contains (autoRow, autoCol) occupiedCells do
                        autoCol <- autoCol + 1
                        if autoCol >= numCols then
                            autoCol <- 0
                            autoRow <- autoRow + 1

                    occupiedCells <- Set.add (autoRow, autoCol) occupiedCells
                    let currentRow = autoRow
                    let currentCol = autoCol

                    autoCol <- autoCol + 1
                    if autoCol >= numCols then
                        autoCol <- 0
                        autoRow <- autoRow + 1

                    (box, syn, currentRow, currentCol, 1, 1)
            )

        // Calculate actual row count (might be more than template if auto-placed)
        let actualNumRows = max numRows (if placedItems.IsEmpty then 0 else (placedItems |> List.map (fun (_, _, r, _, rs, _) -> r + rs) |> List.max))

        // Size tracks
        let sizeTrack (track: GridTrackSize) (available: float) (totalFr: float) : float =
            match track with
            | GridPx px -> px
            | GridPercent pct -> available * pct / 100.0
            | GridFr fr -> if totalFr > 0.0 then available * fr / totalFr else 0.0
            | GridAuto -> 100.0  // Default auto size
            | GridMinContent -> 50.0  // Simplified
            | GridMaxContent -> 200.0  // Simplified

        // Calculate column widths
        let totalFrCols = colTracks |> List.sumBy (fun t -> match t with GridFr fr -> fr | _ -> 0.0)
        let fixedColsWidth = colTracks |> List.sumBy (fun t -> match t with GridPx px -> px | GridPercent pct -> availableWidth * pct / 100.0 | _ -> 0.0)
        let gapsWidth = gap * float (numCols - 1)
        let availableForFr = availableWidth - fixedColsWidth - gapsWidth

        let colWidths =
            colTracks
            |> List.map (fun track -> sizeTrack track availableForFr totalFrCols)
            |> List.toArray

        // Calculate row heights (simplified - use fixed or auto)
        let rowHeights =
            Array.init actualNumRows (fun r ->
                if r < rowTracks.Length then
                    match rowTracks.[r] with
                    | GridPx px -> px
                    | GridAuto -> 100.0  // Default row height
                    | _ -> 100.0
                else
                    100.0  // Auto-created rows
            )

        // Position items in grid
        let finalBoxes =
            placedItems
            |> List.map (fun (box, syn, rowIdx, colIdx, rowSpan, colSpan) ->
                // Calculate position
                let x = paddingLeft + (colWidths.[0..colIdx-1] |> Array.sum) + gap * float colIdx
                let y = paddingTop + (rowHeights.[0..rowIdx-1] |> Array.sum) + gap * float rowIdx

                // Calculate size (sum of spanned tracks)
                let width = (colWidths.[colIdx..colIdx+colSpan-1] |> Array.sum) + gap * float (colSpan - 1)
                let height = (rowHeights.[rowIdx..rowIdx+rowSpan-1] |> Array.sum) + gap * float (rowSpan - 1)

                { box with X = x; Y = y; Width = width; Height = height }
            )

        // Calculate container dimensions
        let contentWidth = (colWidths |> Array.sum) + gapsWidth
        let contentHeight = (rowHeights |> Array.sum) + gap * float (actualNumRows - 1)

        (finalBoxes, contentWidth + paddingLeft + paddingRight, contentHeight + paddingTop + paddingBottom)

    /// Layout inline styled children (flows left-to-right, wraps)
    and layoutInlineStyled (inh: Inherited) (style: Style) (children: StyledNode list) =
        let paddingLeft = style.BoxModel.Padding.Left
        let paddingTop = style.BoxModel.Padding.Top
        let mutable x = paddingLeft
        let mutable y = paddingTop
        let mutable lineHeight = 0.0
        let mutable maxWidth = 0.0
        let boxes = ResizeArray<LayoutBox>()

        for child in children do
            let childInh = { inh with ParentStyle = child.Style }
            let (syn, box) = layoutStyled childInh child

            // Line wrap if needed
            if x + syn.Width > inh.ContainingWidth - paddingLeft && x > paddingLeft then
                y <- y + lineHeight
                x <- paddingLeft
                lineHeight <- 0.0

            boxes.Add({ box with X = x; Y = y })
            x <- x + syn.Width
            lineHeight <- max lineHeight syn.Height
            maxWidth <- max maxWidth x

        let totalHeight = y + lineHeight + paddingTop
        (boxes.ToArray() |> Array.toList, maxWidth + paddingLeft, totalHeight)

    /// Layout block styled children (stacks vertically)
    and layoutBlockStyled (inh: Inherited) (style: Style) (children: StyledNode list) =
        let paddingLeft = style.BoxModel.Padding.Left
        let paddingTop = style.BoxModel.Padding.Top
        let mutable y = paddingTop
        let mutable maxWidth = 0.0
        let boxes = ResizeArray<LayoutBox>()

        for child in children do
            let childInh = {
                ContainingWidth = inh.ContainingWidth - paddingLeft - style.BoxModel.Padding.Right
                ParentStyle = child.Style
            }
            let (syn, box) = layoutStyled childInh child

            boxes.Add({ box with X = paddingLeft; Y = y })
            y <- y + syn.Height + child.Style.BoxModel.Margin.Bottom
            maxWidth <- max maxWidth (syn.Width + paddingLeft + style.BoxModel.Padding.Right)

        (boxes.ToArray() |> Array.toList, maxWidth, y + style.BoxModel.Padding.Bottom)

    /// Compute element style (inherited attribute) - legacy path
    let rec computeStyle (inh: Inherited) (elem: Element) : Style =
        match elem with
        | Text _ -> inh.ParentStyle
        | Div (attrs, _) | Span (attrs, _) | Img attrs
        | H1 (attrs, _) | H2 (attrs, _) | H3 (attrs, _) | H4 (attrs, _) | H5 (attrs, _) | H6 (attrs, _) | P (attrs, _)
        | Ul (attrs, _) | Ol (attrs, _) | Li (attrs, _) | A (attrs, _)
        | Header (attrs, _) | Footer (attrs, _) | Article (attrs, _) | Section (attrs, _)
        | Dom.Table (attrs, _) | Dom.Colgroup (attrs, _) | Dom.Col attrs
        | Dom.Thead (attrs, _) | Dom.Tbody (attrs, _) | Dom.Tfoot (attrs, _) | Dom.Caption (attrs, _)
        | Dom.Tr (attrs, _) | Dom.Td (attrs, _) | Dom.Th (attrs, _) ->
            Style.fromAttrs attrs inh.ParentStyle

    /// Main layout function (legacy Element path)
    and layout (inh: Inherited) (elem: Element) : Synthesized * LayoutBox =
        let style = computeStyle inh elem

        match elem with
        | Text text ->
            layoutText inh style text

        | Img _ ->
            // Fixed size for images
            let w = style.Width |> Option.defaultValue 100.0
            let h = style.Height |> Option.defaultValue 100.0
            let syn = { Width = w; Height = h }
            let box = {
                Element = elem
                Style = style
                X = 0.0
                Y = 0.0
                Width = w
                Height = h
                Children = []
            }
            (syn, box)

        | Div (_, children) | Span (_, children) | H1 (_, children) | H2 (_, children) | H3 (_, children) | H4 (_, children) | H5 (_, children) | H6 (_, children) | P (_, children)
        | Ul (_, children) | Ol (_, children) | Li (_, children) | A (_, children)
        | Header (_, children) | Footer (_, children) | Article (_, children) | Section (_, children)
        | Dom.Table (_, children) | Dom.Colgroup (_, children)
        | Dom.Thead (_, children) | Dom.Tbody (_, children) | Dom.Tfoot (_, children) | Dom.Caption (_, children)
        | Dom.Tr (_, children) | Dom.Td (_, children) | Dom.Th (_, children) ->
            let (childBoxes, contentWidth, contentHeight) =
                if Dom.Element.isInline elem || style.Display = Inline then
                    layoutInline inh style children
                else
                    layoutBlock inh style children

            // Compute final dimensions
            let width = style.Width |> Option.defaultValue (min contentWidth inh.ContainingWidth)
            let height = style.Height |> Option.defaultValue contentHeight

            // Apply min/max constraints
            let width = BoxModel.BoxModel.constrainWidth style.BoxModel width
            let height = BoxModel.BoxModel.constrainHeight style.BoxModel height

            let syn = { Width = width; Height = height }
            let box = {
                Element = elem
                Style = style
                X = 0.0
                Y = 0.0
                Width = width
                Height = height
                Children = childBoxes
            }
            (syn, box)

    /// Layout inline children (legacy Element path)
    and layoutInline (inh: Inherited) (style: Style) (children: Element list) =
        let paddingLeft = style.BoxModel.Padding.Left
        let paddingTop = style.BoxModel.Padding.Top
        let mutable x = paddingLeft
        let mutable y = paddingTop
        let mutable lineHeight = 0.0
        let mutable maxWidth = 0.0
        let boxes = ResizeArray<LayoutBox>()

        for child in children do
            let childStyle = computeStyle inh child
            let childInh = { inh with ParentStyle = childStyle }
            let (syn, box) = layout childInh child

            // Line wrap if needed
            if x + syn.Width > inh.ContainingWidth - paddingLeft && x > paddingLeft then
                y <- y + lineHeight
                x <- paddingLeft
                lineHeight <- 0.0

            boxes.Add({ box with X = x; Y = y })
            x <- x + syn.Width
            lineHeight <- max lineHeight syn.Height
            maxWidth <- max maxWidth x

        let totalHeight = y + lineHeight + paddingTop
        (boxes.ToArray() |> Array.toList, maxWidth + paddingLeft, totalHeight)

    /// Layout block children (legacy Element path)
    and layoutBlock (inh: Inherited) (style: Style) (children: Element list) =
        let paddingLeft = style.BoxModel.Padding.Left
        let paddingTop = style.BoxModel.Padding.Top
        let mutable y = paddingTop
        let mutable maxWidth = 0.0
        let boxes = ResizeArray<LayoutBox>()

        for child in children do
            let childStyle = computeStyle inh child
            let childInh = {
                ContainingWidth = inh.ContainingWidth - paddingLeft - style.BoxModel.Padding.Right
                ParentStyle = childStyle
            }
            let (syn, box) = layout childInh child

            boxes.Add({ box with X = paddingLeft; Y = y })
            y <- y + syn.Height + childStyle.BoxModel.Margin.Bottom
            maxWidth <- max maxWidth (syn.Width + paddingLeft + style.BoxModel.Padding.Right)

        (boxes.ToArray() |> Array.toList, maxWidth, y + style.BoxModel.Padding.Bottom)

/// Apply absolute/fixed positioning to a box
let rec applyPositioning (viewportWidth: float) (viewportHeight: float) (containingX: float) (containingY: float) (containingWidth: float) (containingHeight: float) (box: LayoutBox) : LayoutBox =
    // Apply positioning to this box
    let (newX, newY) =
        match box.Style.Position with
        | Absolute ->
            // Position relative to containing block (for now, just the parent)
            let x = match box.Style.Left with
                    | Some left -> containingX + left
                    | None -> match box.Style.Right with
                              | Some right -> containingX + containingWidth - box.Width - right
                              | None -> box.X
            let y = match box.Style.Top with
                    | Some top -> containingY + top
                    | None -> match box.Style.Bottom with
                              | Some bottom -> containingY + containingHeight - box.Height - bottom
                              | None -> box.Y
            (x, y)
        | Fixed ->
            // Position relative to viewport
            let x = match box.Style.Left with
                    | Some left -> left
                    | None -> match box.Style.Right with
                              | Some right -> viewportWidth - box.Width - right
                              | None -> box.X
            let y = match box.Style.Top with
                    | Some top -> top
                    | None -> match box.Style.Bottom with
                              | Some bottom -> viewportHeight - box.Height - bottom
                              | None -> box.Y
            (x, y)
        | Relative ->
            // Position relative to normal position
            let offsetX = box.Style.Left |> Option.defaultValue 0.0
            let offsetY = box.Style.Top |> Option.defaultValue 0.0
            (box.X + offsetX, box.Y + offsetY)
        | Static | Sticky ->
            (box.X, box.Y)

    // Recursively apply to children
    let newChildren =
        box.Children
        |> List.map (applyPositioning viewportWidth viewportHeight newX newY box.Width box.Height)

    { box with X = newX; Y = newY; Children = newChildren }

/// Public API (preferred - uses styled tree) - with positioning support
let layoutStyledWithViewport (width: float) (height: float) (styledTree: StyleTree.StyledNode) : LayoutBox =
    let inh = {
        ContainingWidth = width
        ParentStyle = Style.defaults
    }
    let (_, box) = Rules.layoutStyled inh styledTree
    // Apply positioning as post-process
    applyPositioning width height 0.0 0.0 width height box

/// Public API (preferred - uses styled tree) - backward compatible
let layoutStyled (width: float) (styledTree: StyleTree.StyledNode) : LayoutBox =
    // Default height to reasonable value for backward compat
    layoutStyledWithViewport width 600.0 styledTree

// Old immutable Element path removed - use IncrementalLayout.layoutIncremental instead
