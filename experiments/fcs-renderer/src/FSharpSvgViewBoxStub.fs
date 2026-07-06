module Browser.Svg

type ViewBox = {
    MinX: float
    MinY: float
    Width: float
    Height: float
}

let parseViewBox (_s: string) : ViewBox option =
    None
