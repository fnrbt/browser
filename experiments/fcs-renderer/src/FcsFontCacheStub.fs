module Browser.FontCache

let measureTextForStyle (style: Browser.Style.Style) (text: string) : float =
    let letterSpacing = style.LetterSpacing |> Option.defaultValue 0.0
    let baseWidth = float text.Length * style.FontSize * 0.55
    baseWidth + float (max 0 (text.Length - 1)) * letterSpacing
