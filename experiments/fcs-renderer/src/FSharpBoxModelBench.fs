module Browser.FSharpBoxModelBench

open Browser.BoxModel

let private scaled value =
    int64 (value * 10.0)

let private scoreBox (box: BoxModel) width height =
    let outer = BoxModel.contentToOuter box width
    let content = BoxModel.outerToContent box outer
    let constrainedWidth = BoxModel.constrainWidth box outer
    let constrainedHeight = BoxModel.constrainHeight box height
    scaled outer
    + scaled content
    + scaled constrainedWidth
    + scaled constrainedHeight
    + scaled (BoxModel.paddingWidth box)
    + scaled (BoxModel.paddingHeight box)
    + scaled (BoxModel.borderWidth box)
    + scaled (BoxModel.borderHeight box)
    + (if box.MarginLeftAuto then 17L else 0L)
    + (if box.MarginRightAuto then 31L else 0L)

let boxModelBench (iterations: int) =
    let solidBorder = { Border.none with Width = 2.0; Style = Solid }
    let dashedBorder = { Border.none with Width = 1.5; Style = Dashed }
    let contentBox =
        {
            BoxModel.defaults with
                Padding = { Top = 3.0; Right = 5.0; Bottom = 7.0; Left = 11.0 }
                Border = { Top = solidBorder; Right = solidBorder; Bottom = solidBorder; Left = solidBorder }
                Margin = { Top = 13.0; Right = 17.0; Bottom = 19.0; Left = 23.0 }
                MinWidth = Some 96.0
                MaxWidth = Some 260.0
                MinHeight = Some 24.0
                MaxHeight = Some 120.0
        }
    let borderBox =
        {
            BoxModel.defaults with
                Padding = { Top = 2.0; Right = 4.0; Bottom = 6.0; Left = 8.0 }
                Border = { Top = dashedBorder; Right = solidBorder; Bottom = dashedBorder; Left = solidBorder }
                Margin = { Top = 0.0; Right = 0.0; Bottom = 10.0; Left = 10.0 }
                MarginLeftAuto = true
                MarginRightAuto = true
                BoxSizing = BorderBox
                MinWidth = Some 80.0
                MaxWidth = Some 180.0
                MinHeight = Some 20.0
                MaxHeight = Some 90.0
        }

    let mutable checksum = 0L
    let mutable i = 0
    let mutable width = 72.0
    let mutable height = 18.0
    let mutable useContent = true
    while i < iterations do
        let box = if useContent then contentBox else borderBox
        checksum <- checksum + scoreBox box width height
        width <- width + 7.25
        height <- height + 3.5
        if width > 275.0 then
            width <- 72.0
        if height > 130.0 then
            height <- 18.0
        useContent <- if useContent then false else true
        i <- i + 1
    checksum
