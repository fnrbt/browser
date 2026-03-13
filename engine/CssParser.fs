/// CSS parser with manual recursive descent
module Browser.CssParser

// ============================================================================
// AST
// ============================================================================

type GradientStop = { Color: byte * byte * byte * byte; Position: float option }
type GradientValue =
    | LinearGradientValue of angle: float * stops: GradientStop list * repeating: bool
    | RadialGradientValue of stops: GradientStop list * repeating: bool
    | ConicGradientValue of fromAngle: float * atX: float * atY: float * stops: GradientStop list * repeating: bool

/// Calc expression AST
type CalcExpr =
    | CalcNum of float                      // Plain number (for multiplication/division)
    | CalcLength of float * string          // Length with unit (10px, 50%, 2em)
    | CalcAdd of CalcExpr * CalcExpr        // a + b
    | CalcSub of CalcExpr * CalcExpr        // a - b
    | CalcMul of CalcExpr * CalcExpr        // a * b
    | CalcDiv of CalcExpr * CalcExpr        // a / b
    | CalcMin of CalcExpr list              // min(a, b, ...)
    | CalcMax of CalcExpr list              // max(a, b, ...)
    | CalcClamp of CalcExpr * CalcExpr * CalcExpr  // clamp(min, val, max)

type Value =
    | Keyword of string
    | Length of float * string
    | Color of byte * byte * byte * byte
    | CurrentColor                          // Special keyword: use element's computed color
    | Gradient of GradientValue
    | Calc of CalcExpr
    | Var of name: string * fallback: Value option

type NthPattern =
    | NthNumber of int      // nth-child(3) - specific position
    | NthOdd                // nth-child(odd)
    | NthEven               // nth-child(even)
    | NthFormula of int * int  // nth-child(2n+1) - (a, b) where position = an + b

/// Attribute selector operators
type AttributeOp =
    | AttrExists        // [attr] - has attribute
    | AttrEquals        // [attr=value] - exact match
    | AttrStartsWith    // [attr^=value] - starts with
    | AttrEndsWith      // [attr$=value] - ends with
    | AttrContains      // [attr*=value] - contains substring
    | AttrDashMatch     // [attr|=value] - exact or prefix with hyphen (lang attribute)

type PseudoElement =
    | Before
    | After

type Combinator =
    | Descendant       // space - matches descendants
    | Child            // > - matches direct children
    | AdjacentSibling  // + - matches immediately following sibling
    | GeneralSibling   // ~ - matches any following sibling

// PseudoClass and Selector are mutually recursive because :not(selector) references Selector
type PseudoClass =
    | Hover
    | Focus
    | FocusWithin                      // :focus-within - element or descendant has focus
    | Active
    | Link                             // :link - unvisited anchor
    | Visited                          // :visited - visited anchor (always matches since we don't track)
    | FirstChild
    | LastChild
    | NthChild of NthPattern
    | NthLastChild of NthPattern       // :nth-last-child(n) - from end
    | NthOfType of NthPattern          // :nth-of-type(n) - same tag siblings
    | NthLastOfType of NthPattern      // :nth-last-of-type(n) - same tag from end
    | FirstOfType                      // :first-of-type
    | LastOfType                       // :last-of-type
    | OnlyChild                        // :only-child - only child of parent
    | OnlyOfType                       // :only-of-type - only sibling of its type
    | Not of SimpleSelector            // :not(selector)
    | Is of SimpleSelector list        // :is(sel1, sel2) - matches any of the selectors
    | Where of SimpleSelector list     // :where(sel1, sel2) - like :is() but zero specificity
    | Has of SimpleSelector list       // :has(sel1, sel2) - matches if any selector matches a descendant
    | Lang of string                   // :lang(en) - matches elements with specific language
    | Enabled                          // :enabled - matches enabled form elements
    | Disabled                         // :disabled - matches disabled form elements
    | PlaceholderShown                 // :placeholder-shown - input with visible placeholder
    | ReadOnly                         // :read-only - matches read-only inputs
    | ReadWrite                        // :read-write - matches editable inputs
    | Required                         // :required - matches inputs with required attribute
    | Optional                         // :optional - matches inputs without required
    | Scope                            // :scope - matches the scoping root
    | AnyLink                          // :any-link - matches any anchor with href
    | Empty                            // :empty - element has no children
    | Root                             // :root - matches root element (html)
    | Checked                          // :checked - matches checked checkboxes/radios
    | Indeterminate                    // :indeterminate - matches indeterminate checkboxes/radios/progress
    | Target                           // :target - matches element with ID matching URL fragment
    | FocusVisible                     // :focus-visible - matches focused elements via keyboard navigation
    | Host                             // :host - matches shadow host element from within shadow DOM

and SimpleSelector =
    | SElement of string
    | SClass of string
    | SId of string
    | SUniversal
    | SAttribute of attrName: string * op: AttributeOp * value: string option
    | SPseudoClass of PseudoClass  // For :not(:hover) etc.

type Selector =
    | Element of string
    | Class of string
    | Id of string
    | Universal
    | Attribute of attrName: string * op: AttributeOp * value: string option
    | WithPseudoClass of Selector * PseudoClass
    | WithPseudoElement of Selector * PseudoElement
    | WithAttribute of Selector * attrName: string * op: AttributeOp * value: string option
    | Compound of Selector * Selector                 // e.g., ".btn.primary" = Compound(Class "btn", Class "primary")
    | Combined of Selector * Combinator * Selector    // e.g., "div > p" = Combined(Element "div", Child, Element "p")

type Declaration = {
    Property: string
    Value: Value
    Important: bool
}

type Rule = {
    Selectors: Selector list
    Declarations: Declaration list
}

type KeyframeSelector =
    | Percentage of float
    | From
    | To

type Keyframe = {
    Selectors: KeyframeSelector list
    Declarations: Declaration list
}

type KeyframesRule = {
    Name: string
    Keyframes: Keyframe list
}

type FontFaceRule = {
    Declarations: Declaration list
}

type ImportRule = {
    Url: string
    MediaQuery: string option
}

type PageRule = {
    Selector: string option
    Declarations: Declaration list
}

type PropertyRule = {
    Name: string
    Declarations: Declaration list
}

// MediaRule and StyleSheetItem are mutually recursive:
// MediaRule contains StyleSheetItem list (for nested @media etc.)
// StyleSheetItem has a MediaRule case.
type MediaRule = {
    Query: string
    Items: StyleSheetItem list
}
and SupportsRule = {
    Condition: string
    Items: StyleSheetItem list
}
and LayerRule = {
    Name: string option
    Items: StyleSheetItem list
}
and ContainerRule = {
    Query: string
    Items: StyleSheetItem list
}
and ScopeRule = {
    Root: string option
    Limit: string option
    Items: StyleSheetItem list
}
and StyleSheetItem =
    | NormalRule of Rule
    | KeyframesRule of KeyframesRule
    | MediaRule of MediaRule
    | FontFaceRule of FontFaceRule
    | ImportRule of ImportRule
    | SupportsRule of SupportsRule
    | PageRule of PageRule
    | LayerRule of LayerRule
    | ContainerRule of ContainerRule
    | PropertyRule of PropertyRule
    | ScopeRule of ScopeRule

type StyleSheet = StyleSheetItem list

// ============================================================================
// Named Colors (all 147 CSS named colors)
// ============================================================================

let namedColors = Map.ofList [
    // Basic colors
    ("black", (0uy, 0uy, 0uy, 255uy))
    ("silver", (192uy, 192uy, 192uy, 255uy))
    ("gray", (128uy, 128uy, 128uy, 255uy))
    ("grey", (128uy, 128uy, 128uy, 255uy))
    ("white", (255uy, 255uy, 255uy, 255uy))
    ("maroon", (128uy, 0uy, 0uy, 255uy))
    ("red", (255uy, 0uy, 0uy, 255uy))
    ("purple", (128uy, 0uy, 128uy, 255uy))
    ("fuchsia", (255uy, 0uy, 255uy, 255uy))
    ("green", (0uy, 128uy, 0uy, 255uy))
    ("lime", (0uy, 255uy, 0uy, 255uy))
    ("olive", (128uy, 128uy, 0uy, 255uy))
    ("yellow", (255uy, 255uy, 0uy, 255uy))
    ("navy", (0uy, 0uy, 128uy, 255uy))
    ("blue", (0uy, 0uy, 255uy, 255uy))
    ("teal", (0uy, 128uy, 128uy, 255uy))
    ("aqua", (0uy, 255uy, 255uy, 255uy))

    // Extended colors - A
    ("aliceblue", (240uy, 248uy, 255uy, 255uy))
    ("antiquewhite", (250uy, 235uy, 215uy, 255uy))
    ("aquamarine", (127uy, 255uy, 212uy, 255uy))
    ("azure", (240uy, 255uy, 255uy, 255uy))

    // Extended colors - B
    ("beige", (245uy, 245uy, 220uy, 255uy))
    ("bisque", (255uy, 228uy, 196uy, 255uy))
    ("blanchedalmond", (255uy, 235uy, 205uy, 255uy))
    ("blueviolet", (138uy, 43uy, 226uy, 255uy))
    ("brown", (165uy, 42uy, 42uy, 255uy))
    ("burlywood", (222uy, 184uy, 135uy, 255uy))

    // Extended colors - C
    ("cadetblue", (95uy, 158uy, 160uy, 255uy))
    ("chartreuse", (127uy, 255uy, 0uy, 255uy))
    ("chocolate", (210uy, 105uy, 30uy, 255uy))
    ("coral", (255uy, 127uy, 80uy, 255uy))
    ("cornflowerblue", (100uy, 149uy, 237uy, 255uy))
    ("cornsilk", (255uy, 248uy, 220uy, 255uy))
    ("crimson", (220uy, 20uy, 60uy, 255uy))
    ("cyan", (0uy, 255uy, 255uy, 255uy))

    // Extended colors - D
    ("darkblue", (0uy, 0uy, 139uy, 255uy))
    ("darkcyan", (0uy, 139uy, 139uy, 255uy))
    ("darkgoldenrod", (184uy, 134uy, 11uy, 255uy))
    ("darkgray", (169uy, 169uy, 169uy, 255uy))
    ("darkgrey", (169uy, 169uy, 169uy, 255uy))
    ("darkgreen", (0uy, 100uy, 0uy, 255uy))
    ("darkkhaki", (189uy, 183uy, 107uy, 255uy))
    ("darkmagenta", (139uy, 0uy, 139uy, 255uy))
    ("darkolivegreen", (85uy, 107uy, 47uy, 255uy))
    ("darkorange", (255uy, 140uy, 0uy, 255uy))
    ("darkorchid", (153uy, 50uy, 204uy, 255uy))
    ("darkred", (139uy, 0uy, 0uy, 255uy))
    ("darksalmon", (233uy, 150uy, 122uy, 255uy))
    ("darkseagreen", (143uy, 188uy, 143uy, 255uy))
    ("darkslateblue", (72uy, 61uy, 139uy, 255uy))
    ("darkslategray", (47uy, 79uy, 79uy, 255uy))
    ("darkslategrey", (47uy, 79uy, 79uy, 255uy))
    ("darkturquoise", (0uy, 206uy, 209uy, 255uy))
    ("darkviolet", (148uy, 0uy, 211uy, 255uy))
    ("deeppink", (255uy, 20uy, 147uy, 255uy))
    ("deepskyblue", (0uy, 191uy, 255uy, 255uy))
    ("dimgray", (105uy, 105uy, 105uy, 255uy))
    ("dimgrey", (105uy, 105uy, 105uy, 255uy))
    ("dodgerblue", (30uy, 144uy, 255uy, 255uy))

    // Extended colors - F
    ("firebrick", (178uy, 34uy, 34uy, 255uy))
    ("floralwhite", (255uy, 250uy, 240uy, 255uy))
    ("forestgreen", (34uy, 139uy, 34uy, 255uy))

    // Extended colors - G
    ("gainsboro", (220uy, 220uy, 220uy, 255uy))
    ("ghostwhite", (248uy, 248uy, 255uy, 255uy))
    ("gold", (255uy, 215uy, 0uy, 255uy))
    ("goldenrod", (218uy, 165uy, 32uy, 255uy))
    ("greenyellow", (173uy, 255uy, 47uy, 255uy))

    // Extended colors - H
    ("honeydew", (240uy, 255uy, 240uy, 255uy))
    ("hotpink", (255uy, 105uy, 180uy, 255uy))

    // Extended colors - I
    ("indianred", (205uy, 92uy, 92uy, 255uy))
    ("indigo", (75uy, 0uy, 130uy, 255uy))
    ("ivory", (255uy, 255uy, 240uy, 255uy))

    // Extended colors - K
    ("khaki", (240uy, 230uy, 140uy, 255uy))

    // Extended colors - L
    ("lavender", (230uy, 230uy, 250uy, 255uy))
    ("lavenderblush", (255uy, 240uy, 245uy, 255uy))
    ("lawngreen", (124uy, 252uy, 0uy, 255uy))
    ("lemonchiffon", (255uy, 250uy, 205uy, 255uy))
    ("lightblue", (173uy, 216uy, 230uy, 255uy))
    ("lightcoral", (240uy, 128uy, 128uy, 255uy))
    ("lightcyan", (224uy, 255uy, 255uy, 255uy))
    ("lightgoldenrodyellow", (250uy, 250uy, 210uy, 255uy))
    ("lightgray", (211uy, 211uy, 211uy, 255uy))
    ("lightgrey", (211uy, 211uy, 211uy, 255uy))
    ("lightgreen", (144uy, 238uy, 144uy, 255uy))
    ("lightpink", (255uy, 182uy, 193uy, 255uy))
    ("lightsalmon", (255uy, 160uy, 122uy, 255uy))
    ("lightseagreen", (32uy, 178uy, 170uy, 255uy))
    ("lightskyblue", (135uy, 206uy, 250uy, 255uy))
    ("lightslategray", (119uy, 136uy, 153uy, 255uy))
    ("lightslategrey", (119uy, 136uy, 153uy, 255uy))
    ("lightsteelblue", (176uy, 196uy, 222uy, 255uy))
    ("lightyellow", (255uy, 255uy, 224uy, 255uy))
    ("limegreen", (50uy, 205uy, 50uy, 255uy))
    ("linen", (250uy, 240uy, 230uy, 255uy))

    // Extended colors - M
    ("magenta", (255uy, 0uy, 255uy, 255uy))
    ("mediumaquamarine", (102uy, 205uy, 170uy, 255uy))
    ("mediumblue", (0uy, 0uy, 205uy, 255uy))
    ("mediumorchid", (186uy, 85uy, 211uy, 255uy))
    ("mediumpurple", (147uy, 112uy, 219uy, 255uy))
    ("mediumseagreen", (60uy, 179uy, 113uy, 255uy))
    ("mediumslateblue", (123uy, 104uy, 238uy, 255uy))
    ("mediumspringgreen", (0uy, 250uy, 154uy, 255uy))
    ("mediumturquoise", (72uy, 209uy, 204uy, 255uy))
    ("mediumvioletred", (199uy, 21uy, 133uy, 255uy))
    ("midnightblue", (25uy, 25uy, 112uy, 255uy))
    ("mintcream", (245uy, 255uy, 250uy, 255uy))
    ("mistyrose", (255uy, 228uy, 225uy, 255uy))
    ("moccasin", (255uy, 228uy, 181uy, 255uy))

    // Extended colors - N
    ("navajowhite", (255uy, 222uy, 173uy, 255uy))

    // Extended colors - O
    ("oldlace", (253uy, 245uy, 230uy, 255uy))
    ("olivedrab", (107uy, 142uy, 35uy, 255uy))
    ("orange", (255uy, 165uy, 0uy, 255uy))
    ("orangered", (255uy, 69uy, 0uy, 255uy))
    ("orchid", (218uy, 112uy, 214uy, 255uy))

    // Extended colors - P
    ("palegoldenrod", (238uy, 232uy, 170uy, 255uy))
    ("palegreen", (152uy, 251uy, 152uy, 255uy))
    ("paleturquoise", (175uy, 238uy, 238uy, 255uy))
    ("palevioletred", (219uy, 112uy, 147uy, 255uy))
    ("papayawhip", (255uy, 239uy, 213uy, 255uy))
    ("peachpuff", (255uy, 218uy, 185uy, 255uy))
    ("peru", (205uy, 133uy, 63uy, 255uy))
    ("pink", (255uy, 192uy, 203uy, 255uy))
    ("plum", (221uy, 160uy, 221uy, 255uy))
    ("powderblue", (176uy, 224uy, 230uy, 255uy))

    // Extended colors - R
    ("rebeccapurple", (102uy, 51uy, 153uy, 255uy))
    ("rosybrown", (188uy, 143uy, 143uy, 255uy))
    ("royalblue", (65uy, 105uy, 225uy, 255uy))

    // Extended colors - S
    ("saddlebrown", (139uy, 69uy, 19uy, 255uy))
    ("salmon", (250uy, 128uy, 114uy, 255uy))
    ("sandybrown", (244uy, 164uy, 96uy, 255uy))
    ("seagreen", (46uy, 139uy, 87uy, 255uy))
    ("seashell", (255uy, 245uy, 238uy, 255uy))
    ("sienna", (160uy, 82uy, 45uy, 255uy))
    ("skyblue", (135uy, 206uy, 235uy, 255uy))
    ("slateblue", (106uy, 90uy, 205uy, 255uy))
    ("slategray", (112uy, 128uy, 144uy, 255uy))
    ("slategrey", (112uy, 128uy, 144uy, 255uy))
    ("snow", (255uy, 250uy, 250uy, 255uy))
    ("springgreen", (0uy, 255uy, 127uy, 255uy))
    ("steelblue", (70uy, 130uy, 180uy, 255uy))

    // Extended colors - T
    ("tan", (210uy, 180uy, 140uy, 255uy))
    ("thistle", (216uy, 191uy, 216uy, 255uy))
    ("tomato", (255uy, 99uy, 71uy, 255uy))
    ("turquoise", (64uy, 224uy, 208uy, 255uy))

    // Extended colors - V
    ("violet", (238uy, 130uy, 238uy, 255uy))

    // Extended colors - W
    ("wheat", (245uy, 222uy, 179uy, 255uy))
    ("whitesmoke", (245uy, 245uy, 245uy, 255uy))

    // Extended colors - Y
    ("yellowgreen", (154uy, 205uy, 50uy, 255uy))

    // Transparent
    ("transparent", (0uy, 0uy, 0uy, 0uy))
]

// ============================================================================
// Lexer (character-level)
// ============================================================================

type Token =
    | TIdent of string
    | THash of string
    | TNumber of float
    | TDot
    | TStar
    | TComma
    | TLParen
    | TRParen
    | TLBrace
    | TRBrace
    | TLBracket        // [  - attribute selector start
    | TRBracket        // ]  - attribute selector end
    | TEquals          // =  - attribute equals
    | TCaretEquals     // ^= - attribute starts with
    | TDollarEquals    // $= - attribute ends with
    | TStarEquals      // *= - attribute contains
    | TPipeEquals      // |= - attribute dash match
    | TColon
    | TDoubleColon
    | TSemi
    | TString of string
    | TAtKeyword of string
    | TGt              // >  - child combinator
    | TPlus            // +  - adjacent sibling
    | TTilde           // ~  - general sibling
    | TMinus           // -  - subtraction in calc, or negative number prefix
    | TSlash           // /  - division in calc
    | TPercent         // %  - percentage unit
    | TWhitespace      // Space between selectors (potential descendant combinator)
    | TExclamation     // ! - used in !important
    | TEof

type LexerState = {
    Input: string
    mutable Pos: int
}

let private atEnd (state: LexerState) =
    state.Pos >= state.Input.Length

let private peek (state: LexerState) =
    if atEnd state then '\000'
    else state.Input.[state.Pos]

let private peekNext (state: LexerState) =
    if state.Pos + 1 >= state.Input.Length then '\000'
    else state.Input.[state.Pos + 1]

let private advance (state: LexerState) =
    let c = peek state
    state.Pos <- state.Pos + 1
    c

let private isWhitespace c =
    c = ' ' || c = '\t' || c = '\n' || c = '\r'

let private isIdentStart c =
    System.Char.IsLetter c || c = '-' || c = '_'

let private isIdentChar c =
    System.Char.IsLetterOrDigit c || c = '-' || c = '_'

let private isDigit c =
    c >= '0' && c <= '9'

let private isHexDigit c =
    (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')

let private skipWhitespace (state: LexerState) =
    while not (atEnd state) && isWhitespace (peek state) do
        advance state |> ignore

let private skipComments (state: LexerState) =
    let mutable cont = true
    while cont && not (atEnd state) do
        skipWhitespace state
        if peek state = '/' && peekNext state = '*' then
            advance state |> ignore
            advance state |> ignore
            while not (atEnd state) && not (peek state = '*' && peekNext state = '/') do
                advance state |> ignore
            if not (atEnd state) then
                advance state |> ignore
                advance state |> ignore
        else
            cont <- false

let private readIdent (state: LexerState) =
    let start = state.Pos
    while not (atEnd state) && isIdentChar (peek state) do
        advance state |> ignore
    state.Input.Substring(start, state.Pos - start)

let private readNumber (state: LexerState) =
    let start = state.Pos
    // Handle optional leading minus sign
    if not (atEnd state) && peek state = '-' then
        advance state |> ignore
    // Read digits and decimal point
    while not (atEnd state) && (isDigit (peek state) || peek state = '.') do
        advance state |> ignore
    let numStr = state.Input.Substring(start, state.Pos - start)
    match System.Double.TryParse(numStr) with
    | true, n -> n
    | false, _ -> 0.0

let private readString (state: LexerState) quote =
    advance state |> ignore
    let sb = System.Text.StringBuilder()
    while not (atEnd state) && peek state <> quote do
        if peek state = '\\' then
            advance state |> ignore // skip backslash
            if not (atEnd state) then
                let c = peek state
                if isHexDigit c then
                    // CSS Unicode escape: \XXXXXX (1-6 hex digits)
                    let hexStart = state.Pos
                    let mutable hexCount = 0
                    while not (atEnd state) && hexCount < 6 && isHexDigit (peek state) do
                        advance state |> ignore
                        hexCount <- hexCount + 1
                    let hexStr = state.Input.Substring(hexStart, state.Pos - hexStart)
                    match System.Int32.TryParse(hexStr, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture) with
                    | true, codePoint when codePoint > 0 && codePoint <= 0x10FFFF ->
                        sb.Append(System.Char.ConvertFromUtf32(codePoint)) |> ignore
                    | _ ->
                        sb.Append('\\').Append(hexStr) |> ignore
                    // Skip optional single trailing whitespace after hex escape
                    if not (atEnd state) && (peek state = ' ' || peek state = '\t' || peek state = '\n' || peek state = '\r') then
                        advance state |> ignore
                else
                    // Simple escape: \char -> char
                    sb.Append(c) |> ignore
                    advance state |> ignore
        else
            sb.Append(peek state) |> ignore
            advance state |> ignore
    if not (atEnd state) then advance state |> ignore
    sb.ToString()

let rec private nextToken (state: LexerState) =
    // Consume all contiguous whitespace and CSS comments as a group.
    // If any were consumed, emit a single TWhitespace token.
    let startPos = state.Pos
    let mutable wsLoop = true
    while wsLoop && not (atEnd state) do
        if isWhitespace (peek state) then
            skipWhitespace state
        elif peek state = '/' && peekNext state = '*' then
            advance state |> ignore // skip /
            advance state |> ignore // skip *
            while not (atEnd state) && not (peek state = '*' && peekNext state = '/') do
                advance state |> ignore
            if not (atEnd state) then
                advance state |> ignore // skip *
                advance state |> ignore // skip /
        else
            wsLoop <- false
    if state.Pos > startPos then
        if atEnd state then TEof else TWhitespace
    elif atEnd state then TEof
    else
        let c = peek state
        match c with
        | '.' when state.Pos + 1 < state.Input.Length && isDigit state.Input.[state.Pos + 1] ->
            // .9em style numbers - don't consume the dot, readNumber handles it
            TNumber (readNumber state)
        | '.' -> advance state |> ignore; TDot
        | '*' ->
            advance state |> ignore
            if peek state = '=' then
                advance state |> ignore
                TStarEquals
            else
                TStar
        | ',' -> advance state |> ignore; TComma
        | '(' -> advance state |> ignore; TLParen
        | ')' -> advance state |> ignore; TRParen
        | '{' -> advance state |> ignore; TLBrace
        | '}' -> advance state |> ignore; TRBrace
        | '[' -> advance state |> ignore; TLBracket
        | ']' -> advance state |> ignore; TRBracket
        | '=' -> advance state |> ignore; TEquals
        | '^' ->
            advance state |> ignore
            if peek state = '=' then
                advance state |> ignore
                TCaretEquals
            else
                // Fallback - just skip unknown char
                nextToken state
        | '$' ->
            advance state |> ignore
            if peek state = '=' then
                advance state |> ignore
                TDollarEquals
            else
                nextToken state
        | '|' ->
            advance state |> ignore
            if peek state = '=' then
                advance state |> ignore
                TPipeEquals
            else
                nextToken state
        | '>' -> advance state |> ignore; TGt
        | '+' -> advance state |> ignore; TPlus
        | '~' ->
            advance state |> ignore
            if peek state = '=' then
                advance state |> ignore
                // ~= is an alternative for contains - treat as TStarEquals for now
                TStarEquals
            else
                TTilde
        | '%' -> advance state |> ignore; TPercent
        | '/' -> advance state |> ignore; TSlash
        | '-' ->
            // Check if this is a negative number, CSS custom property (--name), or minus operator
            let start = state.Pos
            advance state |> ignore
            if not (atEnd state) && peek state = '-' then
                // Possible CSS custom property: --name
                advance state |> ignore
                if not (atEnd state) && (isIdentStart (peek state) || isDigit (peek state)) then
                    // Read the rest of the identifier
                    while not (atEnd state) && (System.Char.IsLetterOrDigit(peek state) || peek state = '-' || peek state = '_') do
                        advance state |> ignore
                    TIdent (state.Input.Substring(start, state.Pos - start))
                else
                    // Just "--" without identifier, back up and return TMinus for the first -
                    state.Pos <- start + 1
                    TMinus
            else
                let isNegNum =
                    not (atEnd state) &&
                    (isDigit (peek state) ||
                     (peek state = '.' && state.Pos + 1 < state.Input.Length && isDigit state.Input.[state.Pos + 1]))
                if isNegNum then
                    // Negative number - read the digits (including leading dot like -.9)
                    let numStart = state.Pos - 1  // Include the minus sign
                    while not (atEnd state) && (isDigit (peek state) || peek state = '.') do
                        advance state |> ignore
                    let numStr = state.Input.Substring(numStart, state.Pos - numStart)
                    match System.Double.TryParse(numStr) with
                    | true, n -> TNumber n
                    | false, _ -> TMinus  // Fallback to minus operator
                elif not (atEnd state) && isIdentStart (peek state) then
                    // Vendor-prefixed identifier: -webkit-foo, -moz-bar
                    while not (atEnd state) && isIdentChar (peek state) do
                        advance state |> ignore
                    TIdent (state.Input.Substring(start, state.Pos - start))
                else
                    TMinus
        | ':' ->
            advance state |> ignore
            if peek state = ':' then
                advance state |> ignore
                TDoubleColon
            else
                TColon
        | ';' -> advance state |> ignore; TSemi
        | '"' -> TString (readString state '"')
        | '\'' -> TString (readString state '\'')
        | '#' ->
            advance state |> ignore
            THash (readIdent state)
        | '@' ->
            advance state |> ignore
            TAtKeyword (readIdent state)
        | '!' -> advance state |> ignore; TExclamation
        | c when isDigit c ->
            TNumber (readNumber state)
        | c when isIdentStart c ->
            let ident = readIdent state
            // Handle url() specially: read content as raw URL token
            if ident.ToLower() = "url" && not (atEnd state) && peek state = '(' then
                advance state |> ignore  // skip '('
                // Skip whitespace
                while not (atEnd state) && System.Char.IsWhiteSpace(peek state) do
                    advance state |> ignore
                if not (atEnd state) && (peek state = '"' || peek state = '\'') then
                    // Quoted URL: read the string, skip to ')'
                    let urlStr = readString state (peek state)
                    while not (atEnd state) && peek state <> ')' do
                        advance state |> ignore
                    if not (atEnd state) then advance state |> ignore  // skip ')'
                    TIdent (sprintf "url(\"%s\")" urlStr)
                else
                    // Unquoted URL: read until ')'
                    let urlStart = state.Pos
                    while not (atEnd state) && peek state <> ')' do
                        advance state |> ignore
                    let urlContent = state.Input.Substring(urlStart, state.Pos - urlStart).Trim()
                    if not (atEnd state) then advance state |> ignore  // skip ')'
                    TIdent (sprintf "url(\"%s\")" urlContent)
            else
                TIdent ident
        | _ ->
            advance state |> ignore
            nextToken state

let tokenize (input: string) =
    let state = { Input = input; Pos = 0 }
    let rec loop acc =
        let tok = nextToken state
        if tok = TEof then List.rev (tok :: acc)
        else loop (tok :: acc)
    loop []

// ============================================================================
// Parser (token-level, using ParserCombinators)
// ============================================================================

open Browser.ParserCombinators

/// Skip TWhitespace tokens in the parser state
let private skipWS (state: ParserState<Token>) =
    while check state TWhitespace do
        ParserCombinators.advance state |> ignore

let parseValueTokens tokens =
    // Reconstruct value string, preserving function call syntax
    // Track if previous was a number to avoid spacing before units like "px", "em", "fr"
    let rec loop acc prevWasNumber tokens =
        match tokens with
        | [] -> String.concat "" (List.rev acc)
        | (TIdent s) :: rest ->
            // No space if previous was a number AND this looks like a unit (px, em, %, etc.)
            // But keep space if it's a keyword like "auto", "solid", "center"
            let isUnit = s.Length <= 4 && s <> "auto" && s <> "none" && s <> "left" && s <> "right" && s <> "top" && s <> "bottom" && s <> "both"
            let prefix = if acc.IsEmpty || List.head acc = "(" || (prevWasNumber && isUnit) then "" else " "
            loop ((prefix + s) :: acc) false rest
        | (TString s) :: rest ->
            let prefix = if acc.IsEmpty || List.head acc = "(" then "" else " "
            loop ((prefix + "\"" + s + "\"") :: acc) false rest
        | (THash s) :: rest ->
            let prefix = if acc.IsEmpty || List.head acc = "(" then "" else " "
            loop ((prefix + "#" + s) :: acc) false rest
        | (TNumber n) :: rest ->
            let prefix = if acc.IsEmpty || List.head acc = "(" then "" else " "
            loop ((prefix + string n) :: acc) true rest
        | TLParen :: rest -> loop ("(" :: acc) false rest
        | TRParen :: rest -> loop (")" :: acc) false rest
        | TComma :: rest -> loop (", " :: acc) false rest
        | TPercent :: rest -> loop ("%" :: acc) false rest  // % attaches to previous number
        | TMinus :: rest -> loop (" - " :: acc) false rest   // Subtraction operator
        | TSlash :: rest -> loop (" / " :: acc) false rest   // Division operator
        | TPlus :: rest -> loop (" + " :: acc) false rest    // Addition operator (also used in calc)
        | TStar :: rest -> loop (" * " :: acc) false rest    // Multiplication operator
        | _ :: rest -> loop acc false rest
    loop [] false tokens

/// Parse a color component value (number or percentage) to byte
let private parseColorComponent (s: string) (maxVal: float) : byte option =
    let s = s.Trim()
    if s.EndsWith("%") then
        match System.Double.TryParse(s.Substring(0, s.Length - 1)) with
        | (true, pct) -> Some (byte (pct / 100.0 * maxVal))
        | _ -> None
    else
        match System.Double.TryParse(s) with
        | (true, v) -> Some (byte (min maxVal (max 0.0 v)))
        | _ -> None

/// Parse alpha component (0-1 float or percentage)
let private parseAlphaComponent (s: string) : byte option =
    let s = s.Trim()
    if s.EndsWith("%") then
        match System.Double.TryParse(s.Substring(0, s.Length - 1)) with
        | (true, pct) -> Some (byte (pct / 100.0 * 255.0))
        | _ -> None
    else
        match System.Double.TryParse(s) with
        | (true, v) -> Some (byte (v * 255.0))
        | _ -> None

/// Convert HSL to RGB
let private hslToRgb (h: float) (s: float) (l: float) : byte * byte * byte =
    // h is 0-360, s and l are 0-100 (percentages)
    let h = h / 360.0
    let s = s / 100.0
    let l = l / 100.0

    if s = 0.0 then
        let v = byte (l * 255.0)
        (v, v, v)
    else
        let hue2rgb p q t =
            let t = if t < 0.0 then t + 1.0 elif t > 1.0 then t - 1.0 else t
            if t < 1.0/6.0 then p + (q - p) * 6.0 * t
            elif t < 1.0/2.0 then q
            elif t < 2.0/3.0 then p + (q - p) * (2.0/3.0 - t) * 6.0
            else p

        let q = if l < 0.5 then l * (1.0 + s) else l + s - l * s
        let p = 2.0 * l - q

        let r = hue2rgb p q (h + 1.0/3.0)
        let g = hue2rgb p q h
        let b = hue2rgb p q (h - 1.0/3.0)

        (byte (r * 255.0), byte (g * 255.0), byte (b * 255.0))

/// Parse rgb()/rgba() color function - supports both comma and space syntax
let private parseRgbFunction (inner: string) : (byte * byte * byte * byte) option =
    // Modern syntax: rgb(255 128 0) or rgb(255 128 0 / 50%) or rgb(255 128 0 / 0.5)
    // Legacy syntax: rgb(255, 128, 0) or rgba(255, 128, 0, 0.5)
    let inner = inner.Trim()

    // Check for slash (modern alpha syntax)
    if inner.Contains("/") then
        let parts = inner.Split([|'/'|], 2)
        let colorPart = parts.[0].Trim()
        let alphaPart = parts.[1].Trim()

        // Parse color components (space-separated)
        let colorComponents = colorPart.Split([|' '; ','|], System.StringSplitOptions.RemoveEmptyEntries)
        if colorComponents.Length >= 3 then
            match parseColorComponent colorComponents.[0] 255.0,
                  parseColorComponent colorComponents.[1] 255.0,
                  parseColorComponent colorComponents.[2] 255.0,
                  parseAlphaComponent alphaPart with
            | Some r, Some g, Some b, Some a -> Some (r, g, b, a)
            | _ -> None
        else None
    else
        // Split by comma or space
        let components = inner.Split([|','; ' '|], System.StringSplitOptions.RemoveEmptyEntries)
        match components.Length with
        | 3 ->
            // rgb(r, g, b) or rgb(r g b)
            match parseColorComponent components.[0] 255.0,
                  parseColorComponent components.[1] 255.0,
                  parseColorComponent components.[2] 255.0 with
            | Some r, Some g, Some b -> Some (r, g, b, 255uy)
            | _ -> None
        | 4 ->
            // rgba(r, g, b, a) or rgb(r g b a) - last is alpha
            match parseColorComponent components.[0] 255.0,
                  parseColorComponent components.[1] 255.0,
                  parseColorComponent components.[2] 255.0,
                  parseAlphaComponent components.[3] with
            | Some r, Some g, Some b, Some a -> Some (r, g, b, a)
            | _ -> None
        | _ -> None

/// Parse hsl()/hsla() color function - supports both comma and space syntax
let private parseHslFunction (inner: string) : (byte * byte * byte * byte) option =
    // Modern syntax: hsl(360 100% 50%) or hsl(360 100% 50% / 50%)
    // Legacy syntax: hsl(360, 100%, 50%) or hsla(360, 100%, 50%, 0.5)
    let inner = inner.Trim()

    // Parse hue (degrees, can have deg suffix or none)
    let parseHue (s: string) : float option =
        let s = s.Trim().ToLower()
        let s = if s.EndsWith("deg") then s.Substring(0, s.Length - 3) else s
        match System.Double.TryParse(s) with
        | (true, v) -> Some v
        | _ -> None

    // Parse saturation/lightness (always percentage)
    let parsePercent (s: string) : float option =
        let s = s.Trim()
        let s = if s.EndsWith("%") then s.Substring(0, s.Length - 1) else s
        match System.Double.TryParse(s) with
        | (true, v) -> Some v
        | _ -> None

    // Check for slash (modern alpha syntax)
    if inner.Contains("/") then
        let parts = inner.Split([|'/'|], 2)
        let colorPart = parts.[0].Trim()
        let alphaPart = parts.[1].Trim()

        let colorComponents = colorPart.Split([|' '; ','|], System.StringSplitOptions.RemoveEmptyEntries)
        if colorComponents.Length >= 3 then
            match parseHue colorComponents.[0],
                  parsePercent colorComponents.[1],
                  parsePercent colorComponents.[2],
                  parseAlphaComponent alphaPart with
            | Some h, Some s, Some l, Some a ->
                let (r, g, b) = hslToRgb h s l
                Some (r, g, b, a)
            | _ -> None
        else None
    else
        let components = inner.Split([|','; ' '|], System.StringSplitOptions.RemoveEmptyEntries)
        match components.Length with
        | 3 ->
            // hsl(h, s%, l%)
            match parseHue components.[0],
                  parsePercent components.[1],
                  parsePercent components.[2] with
            | Some h, Some s, Some l ->
                let (r, g, b) = hslToRgb h s l
                Some (r, g, b, 255uy)
            | _ -> None
        | 4 ->
            // hsla(h, s%, l%, a)
            match parseHue components.[0],
                  parsePercent components.[1],
                  parsePercent components.[2],
                  parseAlphaComponent components.[3] with
            | Some h, Some s, Some l, Some a ->
                let (r, g, b) = hslToRgb h s l
                Some (r, g, b, a)
            | _ -> None
        | _ -> None

/// Parse a color from string (hex, named, rgb/rgba, hsl/hsla)
let parseColorValue (s: string) : (byte * byte * byte * byte) option =
    let s = s.Trim().ToLower()
    if s.StartsWith("#") then
        let hex = s.Substring(1)
        match hex.Length with
        | 3 ->
            Some (System.Convert.ToByte(string hex.[0] + string hex.[0], 16),
                  System.Convert.ToByte(string hex.[1] + string hex.[1], 16),
                  System.Convert.ToByte(string hex.[2] + string hex.[2], 16),
                  255uy)
        | 6 ->
            Some (System.Convert.ToByte(hex.Substring(0, 2), 16),
                  System.Convert.ToByte(hex.Substring(2, 2), 16),
                  System.Convert.ToByte(hex.Substring(4, 2), 16),
                  255uy)
        | 8 ->
            Some (System.Convert.ToByte(hex.Substring(0, 2), 16),
                  System.Convert.ToByte(hex.Substring(2, 2), 16),
                  System.Convert.ToByte(hex.Substring(4, 2), 16),
                  System.Convert.ToByte(hex.Substring(6, 2), 16))
        | _ -> None
    elif s.StartsWith("rgb(") && s.EndsWith(")") then
        parseRgbFunction (s.Substring(4, s.Length - 5))
    elif s.StartsWith("rgba(") && s.EndsWith(")") then
        parseRgbFunction (s.Substring(5, s.Length - 6))
    elif s.StartsWith("hsl(") && s.EndsWith(")") then
        parseHslFunction (s.Substring(4, s.Length - 5))
    elif s.StartsWith("hsla(") && s.EndsWith(")") then
        parseHslFunction (s.Substring(5, s.Length - 6))
    else
        Map.tryFind s namedColors

/// Parse linear-gradient direction
let parseGradientDirection (s: string) : float =
    match s.Trim().ToLower() with
    | "to top" -> 0.0
    | "to right" -> 90.0
    | "to bottom" -> 180.0
    | "to left" -> 270.0
    | "to top right" | "to right top" -> 45.0
    | "to bottom right" | "to right bottom" -> 135.0
    | "to bottom left" | "to left bottom" -> 225.0
    | "to top left" | "to left top" -> 315.0
    | deg when deg.EndsWith("deg") ->
        match System.Double.TryParse(deg.Replace("deg", "").Trim()) with
        | (true, v) -> v
        | _ -> 180.0  // default to bottom
    | _ -> 180.0  // default to bottom

/// Split a string on commas at paren depth 0 (so commas inside rgb() etc. are preserved)
let private splitTopLevelCommas (s: string) =
    let parts = ResizeArray<string>()
    let mutable depth = 0
    let mutable start = 0
    for i in 0 .. s.Length - 1 do
        match s.[i] with
        | '(' -> depth <- depth + 1
        | ')' -> depth <- max 0 (depth - 1)
        | ',' when depth = 0 ->
            parts.Add(s.Substring(start, i - start).Trim())
            start <- i + 1
        | _ -> ()
    parts.Add(s.Substring(start).Trim())
    parts |> Seq.toArray

/// Parse gradient color stops from content string
let parseGradientStops (content: string) : GradientStop list =
    let parts = splitTopLevelCommas content
    let mutable stops = []
    let mutable idx = 0
    for part in parts do
        // Each part can be "color" or "color position%"
        let words = part.Split(' ') |> Array.filter (fun s -> s.Length > 0)
        if words.Length >= 1 then
            match parseColorValue words.[0] with
            | Some (r, g, b, a) ->
                let pos =
                    if words.Length >= 2 then
                        let posStr = words.[1].Replace("%", "").Trim()
                        match System.Double.TryParse(posStr) with
                        | (true, v) -> Some (v / 100.0)
                        | _ -> None
                    else None
                stops <- { Color = (r, g, b, a); Position = pos } :: stops
            | None -> ()
        idx <- idx + 1
    List.rev stops

/// Parse a linear-gradient() or repeating-linear-gradient() value
let parseLinearGradient (s: string) (repeating: bool) : GradientValue option =
    // Format: linear-gradient(direction, color1, color2, ...)
    // or: linear-gradient(color1, color2, ...) with default direction
    let prefix = if repeating then "repeating-linear-gradient(" else "linear-gradient("
    let inner = s.Substring(prefix.Length, s.Length - prefix.Length - 1).Trim()
    let parts = splitTopLevelCommas inner |> Array.toList
    match parts with
    | [] -> None
    | first :: rest ->
        // Check if first part is a direction or a color
        let (angle, colorParts) =
            if first.StartsWith("to ") || first.EndsWith("deg") then
                (parseGradientDirection first, rest)
            else
                (180.0, parts)  // default direction is "to bottom" = 180deg
        let stops = parseGradientStops (String.concat ", " colorParts)
        if stops.Length >= 2 then
            Some (LinearGradientValue (angle, stops, repeating))
        else None

/// Parse a radial-gradient() or repeating-radial-gradient() value
let parseRadialGradient (s: string) (repeating: bool) : GradientValue option =
    // Format: radial-gradient(color1, color2, ...)
    let prefix = if repeating then "repeating-radial-gradient(" else "radial-gradient("
    let inner = s.Substring(prefix.Length, s.Length - prefix.Length - 1).Trim()
    let stops = parseGradientStops inner
    if stops.Length >= 2 then
        Some (RadialGradientValue (stops, repeating))
    else None

/// Parse a conic-gradient() or repeating-conic-gradient() value
/// Format: conic-gradient(from <angle> at <position>, color-stop1, color-stop2, ...)
let parseConicGradient (s: string) (repeating: bool) : GradientValue option =
    let prefix = if repeating then "repeating-conic-gradient(" else "conic-gradient("
    let inner = s.Substring(prefix.Length, s.Length - prefix.Length - 1).Trim()

    // Parse optional "from <angle>" and "at <position>"
    let mutable fromAngle = 0.0
    let mutable atX = 50.0  // Default center
    let mutable atY = 50.0

    // Split on first comma to separate config from color stops
    let parts = inner.Split([|','|], 2)
    let (configPart, stopsPart) =
        if parts.Length = 2 then
            let firstPart = parts.[0].Trim().ToLower()
            // Check if first part contains position/angle keywords
            if firstPart.StartsWith("from ") || firstPart.StartsWith("at ") || firstPart.Contains(" at ") then
                (firstPart, parts.[1])
            else
                ("", inner)
        else
            ("", inner)

    // Parse config part
    if configPart.Length > 0 then
        // Parse "from <angle>"
        if configPart.Contains("from ") then
            let fromIdx = configPart.IndexOf("from ")
            let afterFrom = configPart.Substring(fromIdx + 5).Trim()
            // Find the angle value (ends at "at" or end of string)
            let angleEnd = afterFrom.IndexOf(" at ")
            let angleStr = if angleEnd > 0 then afterFrom.Substring(0, angleEnd) else afterFrom
            if angleStr.EndsWith("deg") then
                match System.Double.TryParse(angleStr.Replace("deg", "").Trim()) with
                | (true, v) -> fromAngle <- v
                | _ -> ()
            elif angleStr.EndsWith("turn") then
                match System.Double.TryParse(angleStr.Replace("turn", "").Trim()) with
                | (true, v) -> fromAngle <- v * 360.0
                | _ -> ()

        // Parse "at <position>"
        if configPart.Contains(" at ") then
            let atIdx = configPart.IndexOf(" at ")
            let posStr = configPart.Substring(atIdx + 4).Trim()
            let posParts = posStr.Split(' ') |> Array.filter (fun s -> s.Length > 0)
            if posParts.Length >= 1 then
                // Parse X position
                let xStr = posParts.[0]
                match xStr with
                | "left" -> atX <- 0.0
                | "center" -> atX <- 50.0
                | "right" -> atX <- 100.0
                | _ when xStr.EndsWith("%") ->
                    match System.Double.TryParse(xStr.Replace("%", "")) with
                    | (true, v) -> atX <- v
                    | _ -> ()
                | _ -> ()
            if posParts.Length >= 2 then
                // Parse Y position
                let yStr = posParts.[1]
                match yStr with
                | "top" -> atY <- 0.0
                | "center" -> atY <- 50.0
                | "bottom" -> atY <- 100.0
                | _ when yStr.EndsWith("%") ->
                    match System.Double.TryParse(yStr.Replace("%", "")) with
                    | (true, v) -> atY <- v
                    | _ -> ()
                | _ -> ()

    let stops = parseGradientStops stopsPart
    if stops.Length >= 2 then
        Some (ConicGradientValue (fromAngle, atX, atY, stops, repeating))
    else None

/// Parse a calc/min/max/clamp expression with shared parser
/// Supports: calc(100% - 20px), min(10px, 50%), max(100px, 10vw), clamp(10px, 50%, 100px)
let private parseMathExpr (inner: string) : CalcExpr option =
    // Simple recursive descent parser for calc expressions
    // Grammar: expr = term (('+' | '-') term)*
    //          term = factor (('*' | '/') factor)*
    //          factor = number | length | '(' expr ')' | min(...) | max(...) | clamp(...)

    let mutable pos = 0
    let len = inner.Length

    let skipWhitespace () =
        while pos < len && System.Char.IsWhiteSpace(inner.[pos]) do
            pos <- pos + 1

    let parseNumber () : (float * string) option =
        skipWhitespace ()
        if pos >= len then None
        else
            let start = pos
            // Parse sign
            if pos < len && (inner.[pos] = '-' || inner.[pos] = '+') then
                pos <- pos + 1
            // Parse digits and decimal
            while pos < len && (System.Char.IsDigit(inner.[pos]) || inner.[pos] = '.') do
                pos <- pos + 1
            if pos = start then None
            else
                let numStr = inner.Substring(start, pos - start)
                // Parse unit
                let unitStart = pos
                while pos < len && System.Char.IsLetter(inner.[pos]) || (pos < len && inner.[pos] = '%') do
                    pos <- pos + 1
                let unit = if pos > unitStart then inner.Substring(unitStart, pos - unitStart) else ""
                match System.Double.TryParse(numStr) with
                | (true, num) -> Some (num, unit)
                | _ -> None

    let tryParseIdent () : string option =
        skipWhitespace ()
        if pos >= len || not (System.Char.IsLetter(inner.[pos])) then None
        else
            let start = pos
            while pos < len && (System.Char.IsLetterOrDigit(inner.[pos]) || inner.[pos] = '-') do
                pos <- pos + 1
            Some (inner.Substring(start, pos - start).ToLower())

    let rec parseExpr () : CalcExpr option =
        match parseTerm () with
        | None -> None
        | Some left ->
            let rec loop acc =
                skipWhitespace ()
                if pos >= len then Some acc
                elif inner.[pos] = '+' then
                    pos <- pos + 1
                    match parseTerm () with
                    | Some right -> loop (CalcAdd (acc, right))
                    | None -> Some acc
                elif inner.[pos] = '-' then
                    pos <- pos + 1
                    match parseTerm () with
                    | Some right -> loop (CalcSub (acc, right))
                    | None -> Some acc
                else Some acc
            loop left

    and parseTerm () : CalcExpr option =
        match parseFactor () with
        | None -> None
        | Some left ->
            let rec loop acc =
                skipWhitespace ()
                if pos >= len then Some acc
                elif inner.[pos] = '*' then
                    pos <- pos + 1
                    match parseFactor () with
                    | Some right -> loop (CalcMul (acc, right))
                    | None -> Some acc
                elif inner.[pos] = '/' then
                    pos <- pos + 1
                    match parseFactor () with
                    | Some right -> loop (CalcDiv (acc, right))
                    | None -> Some acc
                else Some acc
            loop left

    and parseArgList () : CalcExpr list =
        // Parse comma-separated arguments inside function call
        let mutable args = []
        let mutable cont = true
        while cont do
            match parseExpr () with
            | Some expr ->
                args <- expr :: args
                skipWhitespace ()
                if pos < len && inner.[pos] = ',' then
                    pos <- pos + 1
                else
                    cont <- false
            | None -> cont <- false
        List.rev args

    and parseFactor () : CalcExpr option =
        skipWhitespace ()
        if pos >= len then None
        elif inner.[pos] = '(' then
            pos <- pos + 1
            let result = parseExpr ()
            skipWhitespace ()
            if pos < len && inner.[pos] = ')' then
                pos <- pos + 1
            result
        elif System.Char.IsLetter(inner.[pos]) then
            // Could be a function call: min(), max(), clamp(), calc()
            let savedPos = pos
            match tryParseIdent () with
            | Some funcName ->
                skipWhitespace ()
                if pos < len && inner.[pos] = '(' then
                    pos <- pos + 1
                    match funcName with
                    | "min" ->
                        let args = parseArgList ()
                        skipWhitespace ()
                        if pos < len && inner.[pos] = ')' then pos <- pos + 1
                        if args.Length >= 1 then Some (CalcMin args) else None
                    | "max" ->
                        let args = parseArgList ()
                        skipWhitespace ()
                        if pos < len && inner.[pos] = ')' then pos <- pos + 1
                        if args.Length >= 1 then Some (CalcMax args) else None
                    | "clamp" ->
                        let args = parseArgList ()
                        skipWhitespace ()
                        if pos < len && inner.[pos] = ')' then pos <- pos + 1
                        if args.Length = 3 then Some (CalcClamp (args.[0], args.[1], args.[2])) else None
                    | "calc" ->
                        let result = parseExpr ()
                        skipWhitespace ()
                        if pos < len && inner.[pos] = ')' then pos <- pos + 1
                        result
                    | _ ->
                        // Unknown function, rollback
                        pos <- savedPos
                        None
                else
                    // Not a function call, rollback
                    pos <- savedPos
                    None
            | None ->
                pos <- savedPos
                None
        else
            match parseNumber () with
            | Some (num, "") -> Some (CalcNum num)
            | Some (num, unit) -> Some (CalcLength (num, unit))
            | None -> None

    parseExpr ()

/// Parse a calc() expression
/// Supports: calc(100% - 20px), calc(50% + 10px), calc(2 * 10px), etc.
let parseCalc (s: string) : CalcExpr option =
    // Remove "calc(" prefix and ")" suffix
    let inner = s.Substring(5, s.Length - 6).Trim()
    parseMathExpr inner

/// Parse a min() expression
/// Supports: min(10px, 50%, 100vw)
let parseMin (s: string) : CalcExpr option =
    // Remove "min(" prefix and ")" suffix
    let inner = s.Substring(4, s.Length - 5).Trim()
    let args = inner.Split(',') |> Array.toList |> List.choose (fun arg -> parseMathExpr (arg.Trim()))
    if args.Length >= 1 then Some (CalcMin args) else None

/// Parse a max() expression
/// Supports: max(10px, 50%, 100vw)
let parseMax (s: string) : CalcExpr option =
    // Remove "max(" prefix and ")" suffix
    let inner = s.Substring(4, s.Length - 5).Trim()
    let args = inner.Split(',') |> Array.toList |> List.choose (fun arg -> parseMathExpr (arg.Trim()))
    if args.Length >= 1 then Some (CalcMax args) else None

/// Parse a clamp() expression
/// Supports: clamp(10px, 50%, 100px)
let parseClamp (s: string) : CalcExpr option =
    // Remove "clamp(" prefix and ")" suffix
    let inner = s.Substring(6, s.Length - 7).Trim()
    let args = inner.Split(',') |> Array.toList |> List.choose (fun arg -> parseMathExpr (arg.Trim()))
    if args.Length = 3 then Some (CalcClamp (args.[0], args.[1], args.[2])) else None

let rec parseValue (s: string) : Value =
    let s = s.Trim()
    let sLower = s.ToLower()
    if s.Length = 0 then Keyword ""
    elif sLower.StartsWith("calc(") && s.EndsWith(")") then
        match parseCalc s with
        | Some expr -> Calc expr
        | None -> Keyword s
    elif sLower.StartsWith("min(") && s.EndsWith(")") then
        match parseMin s with
        | Some expr -> Calc expr
        | None -> Keyword s
    elif sLower.StartsWith("max(") && s.EndsWith(")") then
        match parseMax s with
        | Some expr -> Calc expr
        | None -> Keyword s
    elif sLower.StartsWith("clamp(") && s.EndsWith(")") then
        match parseClamp s with
        | Some expr -> Calc expr
        | None -> Keyword s
    elif sLower.StartsWith("repeating-linear-gradient(") && s.EndsWith(")") then
        match parseLinearGradient s true with
        | Some g -> Gradient g
        | None -> Keyword s
    elif sLower.StartsWith("linear-gradient(") && s.EndsWith(")") then
        match parseLinearGradient s false with
        | Some g -> Gradient g
        | None -> Keyword s
    elif sLower.StartsWith("repeating-radial-gradient(") && s.EndsWith(")") then
        match parseRadialGradient s true with
        | Some g -> Gradient g
        | None -> Keyword s
    elif sLower.StartsWith("radial-gradient(") && s.EndsWith(")") then
        match parseRadialGradient s false with
        | Some g -> Gradient g
        | None -> Keyword s
    elif sLower.StartsWith("repeating-conic-gradient(") && s.EndsWith(")") then
        match parseConicGradient s true with
        | Some g -> Gradient g
        | None -> Keyword s
    elif sLower.StartsWith("conic-gradient(") && s.EndsWith(")") then
        match parseConicGradient s false with
        | Some g -> Gradient g
        | None -> Keyword s
    elif sLower.StartsWith("var(") && s.EndsWith(")") then
        let inner = s.Substring(4, s.Length - 5).Trim()
        match inner.IndexOf(',') with
        | -1 -> Var(inner.Trim(), None)
        | commaIdx ->
            let name = inner.Substring(0, commaIdx).Trim()
            let fallback = inner.Substring(commaIdx + 1).Trim()
            Var(name, Some (parseValue fallback))
    elif sLower.StartsWith("rgb(") || sLower.StartsWith("rgba(") ||
         sLower.StartsWith("hsl(") || sLower.StartsWith("hsla(") then
        match parseColorValue sLower with
        | Some (r, g, b, a) -> Color (r, g, b, a)
        | None -> Keyword s
    elif s.StartsWith("#") then
        match parseColorValue s with
        | Some (r, g, b, a) -> Color (r, g, b, a)
        | None -> Keyword s
    elif s.Contains(" ") then
        // Multi-value property (like "0 auto" or "10px 20px") - keep as keyword for shorthand expansion
        Keyword s
    elif s.Length > 0 && (System.Char.IsDigit(s.[0]) || s.[0] = '-') then
        let mutable i = 0
        while i < s.Length && (System.Char.IsDigit(s.[i]) || s.[i] = '.' || s.[i] = '-') do
            i <- i + 1
        let numStr = if i > 0 then s.Substring(0, i) else s
        let unit = (if i < s.Length then s.Substring(i) else "").TrimStart()
        // If unit contains space, this is a compound value (like "5px solid black")
        // Treat it as a Keyword so expandShorthand can parse it properly
        if unit.Contains(" ") then
            Keyword s
        else
            match System.Double.TryParse(numStr) with
            | (true, num) -> Length (num, unit)
            | _ -> Keyword s
    else
        // Check for currentColor keyword
        if sLower = "currentcolor" then
            CurrentColor
        else
            // Check named colors
            match Map.tryFind sLower namedColors with
            | Some (r, g, b, a) -> Color (r, g, b, a)
            | None -> Keyword s

/// Parse an attribute selector: [attr], [attr=value], [attr^=value], etc.
let rec private parseAttributeSelector state : (string * AttributeOp * string option) =
    // Expect attribute name first
    skipWS state
    match ParserCombinators.peek state with
    | Some (TIdent attrName) ->
        ParserCombinators.advance state |> ignore
        skipWS state
        // Check for operator
        match ParserCombinators.peek state with
        | Some TRBracket ->
            // Just [attr] - exists check
            ParserCombinators.advance state |> ignore
            (attrName, AttrExists, None)
        | Some TEquals ->
            ParserCombinators.advance state |> ignore
            let value = parseAttributeValue state
            matchTok state TRBracket |> ignore
            (attrName, AttrEquals, Some value)
        | Some TCaretEquals ->
            ParserCombinators.advance state |> ignore
            let value = parseAttributeValue state
            matchTok state TRBracket |> ignore
            (attrName, AttrStartsWith, Some value)
        | Some TDollarEquals ->
            ParserCombinators.advance state |> ignore
            let value = parseAttributeValue state
            matchTok state TRBracket |> ignore
            (attrName, AttrEndsWith, Some value)
        | Some TStarEquals ->
            ParserCombinators.advance state |> ignore
            let value = parseAttributeValue state
            matchTok state TRBracket |> ignore
            (attrName, AttrContains, Some value)
        | Some TPipeEquals ->
            ParserCombinators.advance state |> ignore
            let value = parseAttributeValue state
            matchTok state TRBracket |> ignore
            (attrName, AttrDashMatch, Some value)
        | _ ->
            // Skip to closing bracket
            while not (check state TRBracket) && not (check state TEof) do
                ParserCombinators.advance state |> ignore
            matchTok state TRBracket |> ignore
            (attrName, AttrExists, None)
    | _ ->
        // Skip to closing bracket
        while not (check state TRBracket) && not (check state TEof) do
            ParserCombinators.advance state |> ignore
        matchTok state TRBracket |> ignore
        ("", AttrExists, None)

and private parseAttributeValue state : string =
    skipWS state
    match ParserCombinators.peek state with
    | Some (TString s) ->
        ParserCombinators.advance state |> ignore
        s
    | Some (TIdent s) ->
        ParserCombinators.advance state |> ignore
        s
    | _ -> ""

let rec private parseBaseSelector state =
    match ParserCombinators.peek state with
    | Some TStar ->
        ParserCombinators.advance state |> ignore
        Universal
    | Some (TIdent name) ->
        ParserCombinators.advance state |> ignore
        Element name
    | Some TDot ->
        ParserCombinators.advance state |> ignore
        match ParserCombinators.peek state with
        | Some (TIdent name) ->
            ParserCombinators.advance state |> ignore
            Class name
        | _ -> failwith "Expected class name after '.'"
    | Some (THash id) ->
        ParserCombinators.advance state |> ignore
        Id id
    | Some TLBracket ->
        // Standalone attribute selector: [attr=value]
        ParserCombinators.advance state |> ignore
        let (attrName, op, value) = parseAttributeSelector state
        Attribute (attrName, op, value)
    | Some TColon ->
        // Pseudo-class without base selector (e.g., :nth-child) - treat as universal
        Universal
    | _ -> failwith "Expected selector"

and private parsePseudoClass name =
    match name with
    | "hover" -> Hover
    | "focus" -> Focus
    | "focus-within" -> FocusWithin
    | "active" -> Active
    | "link" -> Link
    | "visited" -> Visited
    | "first-child" -> FirstChild
    | "last-child" -> LastChild
    | "first-of-type" -> FirstOfType
    | "last-of-type" -> LastOfType
    | "only-child" -> OnlyChild
    | "only-of-type" -> OnlyOfType
    | "empty" -> Empty
    | "root" -> Root
    | "enabled" -> Enabled
    | "disabled" -> Disabled
    | "placeholder-shown" -> PlaceholderShown
    | "read-only" -> ReadOnly
    | "read-write" -> ReadWrite
    | "required" -> Required
    | "optional" -> Optional
    | "scope" -> Scope
    | "any-link" -> AnyLink
    | "checked" -> Checked
    | "indeterminate" -> Indeterminate
    | "target" -> Target
    | "focus-visible" -> FocusVisible
    | "host" -> Host
    | _ -> failwith (sprintf "Unknown pseudo-class: %s" name)

/// Parse a simple selector for :not() argument
and private parseSimpleSelectorArg (arg: string) : SimpleSelector =
    let arg = arg.Trim()
    if arg.StartsWith(".") then
        SClass (arg.Substring(1))
    elif arg.StartsWith("#") then
        SId (arg.Substring(1))
    elif arg = "*" then
        SUniversal
    elif arg.StartsWith("[") && arg.EndsWith("]") then
        // Simple attribute selector parsing
        let inner = arg.Substring(1, arg.Length - 2)
        if inner.Contains("=") then
            let idx = inner.IndexOf('=')
            let attrName = inner.Substring(0, idx).TrimEnd([|'^'; '$'; '*'; '|'|])
            let op =
                if inner.[idx - 1] = '^' then AttrStartsWith
                elif inner.[idx - 1] = '$' then AttrEndsWith
                elif inner.[idx - 1] = '*' then AttrContains
                elif inner.[idx - 1] = '|' then AttrDashMatch
                else AttrEquals
            let value = inner.Substring(idx + 1).Trim([|'"'; '\''|])
            SAttribute (attrName, op, Some value)
        else
            SAttribute (inner, AttrExists, None)
    elif arg.StartsWith(":") then
        // Pseudo-class inside :not()
        let pseudoName = arg.Substring(1)
        SPseudoClass (parsePseudoClass pseudoName)
    else
        SElement arg

and private parseNthPattern (arg: string) : NthPattern =
    let arg = arg.Trim().ToLower()
    match arg with
    | "odd" -> NthOdd
    | "even" -> NthEven
    | _ ->
        // Try parsing as simple number first
        match System.Int32.TryParse(arg) with
        | (true, n) -> NthNumber n
        | _ ->
            // Try parsing an+b formula
            // Examples: "2n", "2n+1", "-n+3", "3n-2"
            let mutable a = 0
            let mutable b = 0
            let argClean = arg.Replace(" ", "")

            if argClean.Contains("n") then
                let nIdx = argClean.IndexOf('n')
                // Parse coefficient before 'n'
                let aPart = argClean.Substring(0, nIdx)
                a <- match aPart with
                     | "" | "+" -> 1
                     | "-" -> -1
                     | _ -> match System.Int32.TryParse(aPart) with (true, v) -> v | _ -> 1

                // Parse offset after 'n'
                let bPart = argClean.Substring(nIdx + 1)
                if bPart.Length > 0 then
                    b <- match System.Int32.TryParse(bPart) with (true, v) -> v | _ -> 0

                NthFormula (a, b)
            else
                // Default to 0 (no match)
                NthNumber 0

and private parsePseudoElement name =
    match name with
    | "before" -> Before
    | "after" -> After
    | _ -> failwith (sprintf "Unknown pseudo-element: %s" name)

and private parseSimpleSelector state =
    let mutable selector = parseBaseSelector state

    // Parse any following compound parts (.class, #id), attribute selectors, pseudo-classes, or pseudo-elements
    let mutable cont = true
    while cont do
        match ParserCombinators.peek state with
        | Some TDot ->
            // Additional class in compound selector (e.g., .btn.primary)
            ParserCombinators.advance state |> ignore
            match ParserCombinators.peek state with
            | Some (TIdent name) ->
                ParserCombinators.advance state |> ignore
                selector <- Compound (selector, Class name)
            | _ -> failwith "Expected class name after '.'"
        | Some (THash id) ->
            // Additional ID in compound selector (e.g., .btn#main) - rare but valid
            ParserCombinators.advance state |> ignore
            selector <- Compound (selector, Id id)
        | Some TLBracket ->
            // Attribute selector following element/class/id
            ParserCombinators.advance state |> ignore
            let (attrName, op, value) = parseAttributeSelector state
            selector <- WithAttribute (selector, attrName, op, value)
        | Some TDoubleColon ->
            ParserCombinators.advance state |> ignore
            match ParserCombinators.peek state with
            | Some (TIdent name) ->
                ParserCombinators.advance state |> ignore
                selector <- WithPseudoElement (selector, parsePseudoElement name)
            | _ -> failwith "Expected pseudo-element name after '::'"
        | Some TColon ->
            ParserCombinators.advance state |> ignore
            match ParserCombinators.peek state with
            | Some (TIdent name) ->
                ParserCombinators.advance state |> ignore
                // Check for functional pseudo-class like nth-child(...), not(...)
                if name = "nth-child" || name = "nth-last-child" || name = "nth-of-type" || name = "nth-last-of-type" then
                    match ParserCombinators.peek state with
                    | Some TLParen ->
                        ParserCombinators.advance state |> ignore
                        // Collect tokens until closing paren
                        let mutable argTokens = []
                        while not (check state TRParen) && not (check state TEof) do
                            match ParserCombinators.advance state with
                            | Some tok -> argTokens <- tok :: argTokens
                            | None -> ()
                        matchTok state TRParen |> ignore
                        // Convert tokens to string for parsing
                        let argStr =
                            argTokens
                            |> List.rev
                            |> List.choose (function
                                | TIdent s -> Some s
                                | TNumber n -> Some (string (int n))
                                | _ -> None)
                            |> String.concat ""
                        let pattern = parseNthPattern argStr
                        let pseudoClass =
                            match name with
                            | "nth-child" -> NthChild pattern
                            | "nth-last-child" -> NthLastChild pattern
                            | "nth-of-type" -> NthOfType pattern
                            | "nth-last-of-type" -> NthLastOfType pattern
                            | _ -> NthChild pattern  // fallback
                        selector <- WithPseudoClass (selector, pseudoClass)
                    | _ -> failwith (sprintf "Expected '(' after :%s" name)
                elif name = "not" then
                    match ParserCombinators.peek state with
                    | Some TLParen ->
                        ParserCombinators.advance state |> ignore
                        // Collect tokens until matching closing paren (tracking depth)
                        let mutable argTokens = []
                        let mutable parenDepth = 1
                        while parenDepth > 0 && not (check state TEof) do
                            match ParserCombinators.advance state with
                            | Some TLParen ->
                                parenDepth <- parenDepth + 1
                                argTokens <- TLParen :: argTokens
                            | Some TRParen ->
                                parenDepth <- parenDepth - 1
                                if parenDepth > 0 then
                                    argTokens <- TRParen :: argTokens
                            | Some tok -> argTokens <- tok :: argTokens
                            | None -> ()
                        // Convert tokens to string for parsing
                        let argStr =
                            argTokens
                            |> List.rev
                            |> List.choose (function
                                | TIdent s -> Some s
                                | THash s -> Some ("#" + s)
                                | TDot -> Some "."
                                | TColon -> Some ":"
                                | TLBracket -> Some "["
                                | TRBracket -> Some "]"
                                | TEquals -> Some "="
                                | TNumber n -> Some (string n)
                                | _ -> None)
                            |> String.concat ""
                        selector <- WithPseudoClass (selector, Not (parseSimpleSelectorArg argStr))
                    | _ -> failwith "Expected '(' after :not"
                elif name = "is" || name = "where" || name = "has" then
                    match ParserCombinators.peek state with
                    | Some TLParen ->
                        ParserCombinators.advance state |> ignore
                        // Collect tokens until closing paren, split by comma
                        let mutable selectorArgs = []
                        let mutable currentArg = []
                        let mutable parenDepth = 1
                        while parenDepth > 0 && not (check state TEof) do
                            match ParserCombinators.advance state with
                            | Some TLParen ->
                                parenDepth <- parenDepth + 1
                                currentArg <- TLParen :: currentArg
                            | Some TRParen ->
                                parenDepth <- parenDepth - 1
                                if parenDepth > 0 then
                                    currentArg <- TRParen :: currentArg
                            | Some TComma when parenDepth = 1 ->
                                // End of this selector, start new one
                                if not currentArg.IsEmpty then
                                    selectorArgs <- (List.rev currentArg) :: selectorArgs
                                    currentArg <- []
                            | Some tok ->
                                currentArg <- tok :: currentArg
                            | None -> ()
                        // Add last selector
                        if not currentArg.IsEmpty then
                            selectorArgs <- (List.rev currentArg) :: selectorArgs
                        // Parse each selector argument
                        let parseTokensToString tokens =
                            tokens
                            |> List.choose (function
                                | TIdent s -> Some s
                                | THash s -> Some ("#" + s)
                                | TDot -> Some "."
                                | TColon -> Some ":"
                                | TLBracket -> Some "["
                                | TRBracket -> Some "]"
                                | TEquals -> Some "="
                                | TNumber n -> Some (string n)
                                | _ -> None)
                            |> String.concat ""
                        let selectors =
                            selectorArgs
                            |> List.rev
                            |> List.map parseTokensToString
                            |> List.filter (fun s -> s.Length > 0)
                            |> List.map parseSimpleSelectorArg
                        let pseudoClass =
                            match name with
                            | "is" -> Is selectors
                            | "has" -> Has selectors
                            | _ -> Where selectors
                        selector <- WithPseudoClass (selector, pseudoClass)
                    | _ -> failwith (sprintf "Expected '(' after :%s" name)
                elif name = "lang" then
                    match ParserCombinators.peek state with
                    | Some TLParen ->
                        ParserCombinators.advance state |> ignore
                        // Collect language identifier tokens
                        let mutable langTokens = []
                        while not (check state TRParen) && not (check state TEof) do
                            match ParserCombinators.advance state with
                            | Some tok -> langTokens <- tok :: langTokens
                            | None -> ()
                        matchTok state TRParen |> ignore
                        let langStr =
                            langTokens
                            |> List.rev
                            |> List.choose (function
                                | TIdent s -> Some s
                                | TMinus -> Some "-"
                                | _ -> None)
                            |> String.concat ""
                        selector <- WithPseudoClass (selector, Lang langStr)
                    | _ -> failwith "Expected '(' after :lang"
                elif name = "before" || name = "after" then
                    // Legacy single-colon pseudo-element syntax (:before, :after)
                    selector <- WithPseudoElement (selector, parsePseudoElement name)
                else
                    selector <- WithPseudoClass (selector, parsePseudoClass name)
            | _ -> failwith "Expected pseudo-class name after ':'"
        | _ -> cont <- false

    selector

and private isSelectorStart tok =
    match tok with
    | TIdent _ | THash _ | TDot | TStar | TLBracket | TColon -> true
    | _ -> false

and private parseCompoundSelector state =
    // Parse a simple selector, then check for combinators.
    // TWhitespace tokens distinguish descendant combinators (li .link)
    // from compound selectors (li.link) which are handled by parseSimpleSelector.
    let rec loop left =
        // Consume any whitespace, tracking whether we saw it
        let hadWhitespace =
            if check state TWhitespace then
                while check state TWhitespace do
                    ParserCombinators.advance state |> ignore
                true
            else
                false
        match ParserCombinators.peek state with
        | Some TGt ->
            ParserCombinators.advance state |> ignore
            skipWS state
            let right = parseSimpleSelector state
            loop (Combined (left, Child, right))
        | Some TPlus ->
            ParserCombinators.advance state |> ignore
            skipWS state
            let right = parseSimpleSelector state
            loop (Combined (left, AdjacentSibling, right))
        | Some TTilde ->
            ParserCombinators.advance state |> ignore
            skipWS state
            let right = parseSimpleSelector state
            loop (Combined (left, GeneralSibling, right))
        | Some tok when isSelectorStart tok && hadWhitespace ->
            // Whitespace before a selector-start token = descendant combinator
            let right = parseSimpleSelector state
            loop (Combined (left, Descendant, right))
        | _ -> left

    skipWS state
    let first = parseSimpleSelector state
    loop first

and private parseSelectorList state =
    sepByUntil state TLBrace TComma parseCompoundSelector

and private parseDeclaration state =
    skipWS state
    match ParserCombinators.peek state with
    | Some (TIdent prop) ->
        ParserCombinators.advance state |> ignore
        skipWS state
        expect state TColon
        let mutable valueTokens = []
        while not (check state TSemi) && not (check state TRBrace) && not (check state TEof) do
            match ParserCombinators.advance state with
            | Some tok -> valueTokens <- tok :: valueTokens
            | None -> ()
        // Detect !important: last two tokens would be TExclamation, TIdent "important"
        // Strip trailing whitespace from reversed list before checking
        let valueTokensRev = valueTokens |> List.skipWhile (fun t -> t = TWhitespace)
        let important, cleanTokens =
            match valueTokensRev with
            | TIdent "important" :: TExclamation :: rest -> true, rest
            | TIdent "important" :: TWhitespace :: TExclamation :: rest -> true, rest
            | _ -> false, valueTokensRev
        let valueStr = parseValueTokens (List.rev cleanTokens)
        matchTok state TSemi |> ignore
        { Property = prop.ToLower(); Value = parseValue valueStr; Important = important }
    | _ ->
        // Skip unknown token in declaration block (error recovery)
        while not (check state TSemi) && not (check state TRBrace) && not (check state TEof) do
            ParserCombinators.advance state |> ignore
        matchTok state TSemi |> ignore
        { Property = ""; Value = Keyword ""; Important = false }

and private parseDeclarations state =
    manyUntil state TRBrace parseDeclaration
    |> List.filter (fun d -> d.Property <> "")

and private parseRule state : Rule =
    let selectors = parseSelectorList state
    skipWS state
    expect state TLBrace
    let declarations = parseDeclarations state
    skipWS state
    expect state TRBrace
    { Rule.Selectors = selectors; Rule.Declarations = declarations }

and private skipUntil state endTok =
    let rec loop depth =
        match ParserCombinators.peek state with
        | Some TEof -> ()
        | Some TLBrace ->
            ParserCombinators.advance state |> ignore
            loop (depth + 1)
        | Some TRBrace when depth > 0 ->
            ParserCombinators.advance state |> ignore
            loop (depth - 1)
        | Some tok when tok = endTok && depth = 0 ->
            ParserCombinators.advance state |> ignore
        | _ ->
            ParserCombinators.advance state |> ignore
            loop depth
    loop 0

and private parseMediaRule state =
    // Read query until {
    let mutable queryTokens = []
    while not (check state TLBrace) && not (check state TEof) do
        match ParserCombinators.advance state with
        | Some tok -> queryTokens <- tok :: queryTokens
        | None -> ()

    let query =
        queryTokens
        |> List.rev
        |> List.choose (function
            | TIdent s -> Some s
            | TNumber n -> Some (string n)
            | TColon -> Some ":"
            | THash h -> Some ("#" + h)
            | TString s -> Some s
            | TLParen -> Some "("
            | TRParen -> Some ")"
            | _ -> None)
        |> String.concat " "

    expect state TLBrace
    // Parse items inside @media block using the same top-level parser,
    // so nested @media and other @-rules are handled recursively.
    let items = ResizeArray<StyleSheetItem>()
    skipWS state
    while not (check state TRBrace) && not (check state TEof) && not (ParserCombinators.atEnd state) do
        let posBefore = state.Pos
        try
            match parseStyleSheetItem state with
            | Some item -> items.Add(item)
            | None -> ()
        with _ ->
            // Error recovery: skip one rule
            let mutable depth = 0
            let mutable found = false
            while not found do
                match ParserCombinators.peek state with
                | None | Some TEof -> found <- true
                | Some TLBrace ->
                    ParserCombinators.advance state |> ignore
                    depth <- depth + 1
                | Some TRBrace ->
                    if depth > 0 then
                        ParserCombinators.advance state |> ignore
                        depth <- depth - 1
                        if depth = 0 then found <- true
                    else
                        found <- true // Don't consume - might be our closing }
                | _ ->
                    ParserCombinators.advance state |> ignore
        // Ensure progress
        if state.Pos = posBefore then
            ParserCombinators.advance state |> ignore
        skipWS state
    expect state TRBrace

    MediaRule { Query = query.Trim(); Items = List.ofSeq items }

and private parseBlockItems state =
    let items = ResizeArray<StyleSheetItem>()
    skipWS state
    while not (check state TRBrace) && not (check state TEof) && not (ParserCombinators.atEnd state) do
        let posBefore = state.Pos
        try
            match parseStyleSheetItem state with
            | Some item -> items.Add(item)
            | None -> ()
        with _ ->
            let mutable depth = 0
            let mutable found = false
            while not found do
                match ParserCombinators.peek state with
                | None | Some TEof -> found <- true
                | Some TLBrace ->
                    ParserCombinators.advance state |> ignore
                    depth <- depth + 1
                | Some TRBrace ->
                    if depth > 0 then
                        ParserCombinators.advance state |> ignore
                        depth <- depth - 1
                        if depth = 0 then found <- true
                    else
                        found <- true
                | _ ->
                    ParserCombinators.advance state |> ignore
        if state.Pos = posBefore then
            ParserCombinators.advance state |> ignore
        skipWS state
    expect state TRBrace
    List.ofSeq items

and private parseSupportsRule state =
    skipWS state
    // Read condition tokens until '{'
    let mutable tokens = []
    while not (check state TLBrace) && not (check state TEof) do
        match ParserCombinators.advance state with
        | Some tok -> tokens <- tok :: tokens
        | None -> ()
    let condition =
        tokens
        |> List.rev
        |> List.choose (function
            | TIdent s -> Some s
            | TNumber n -> Some (string n)
            | TColon -> Some ":"
            | TSemi -> Some ";"
            | TComma -> Some ","
            | TLParen -> Some "("
            | TRParen -> Some ")"
            | TString s -> Some s
            | _ -> None)
        |> String.concat " "
    expect state TLBrace
    let items = parseBlockItems state
    SupportsRule { Condition = condition.Trim(); Items = items }

and private parseFontFaceRule state =
    skipWS state
    expect state TLBrace
    let decls = parseDeclarations state
    skipWS state
    expect state TRBrace
    FontFaceRule { Declarations = decls }

and private parseLayerRule state =
    skipWS state
    // Check if block form (@layer name { ... }) or statement form (@layer name;)
    let mutable name = ""
    match ParserCombinators.peek state with
    | Some (TIdent n) ->
        ParserCombinators.advance state |> ignore
        name <- n
    | _ -> ()
    skipWS state
    match ParserCombinators.peek state with
    | Some TLBrace ->
        expect state TLBrace
        let items = parseBlockItems state
        Some (LayerRule { Name = (if name = "" then None else Some name); Items = items })
    | Some TSemi ->
        ParserCombinators.advance state |> ignore
        None  // Statement form - just ordering declaration, skip
    | _ ->
        // Skip to next semicolon or brace block
        skipUntil state TSemi
        None

and private parseContainerRule state =
    skipWS state
    let mutable tokens = []
    while not (check state TLBrace) && not (check state TEof) do
        match ParserCombinators.advance state with
        | Some tok -> tokens <- tok :: tokens
        | None -> ()
    let query =
        tokens
        |> List.rev
        |> List.choose (function
            | TIdent s -> Some s
            | TNumber n -> Some (string n)
            | TColon -> Some ":"
            | TLParen -> Some "("
            | TRParen -> Some ")"
            | TString s -> Some s
            | _ -> None)
        |> String.concat " "
    expect state TLBrace
    let items = parseBlockItems state
    ContainerRule { Query = query.Trim(); Items = items }

and private parseKeyframesRule state =
    skipWS state
    let name = match ParserCombinators.advance state with
               | Some (TIdent s) -> s
               | Some (TString s) -> s
               | _ -> ""
    skipWS state
    expect state TLBrace
    let keyframes = manyUntil state TRBrace (fun s ->
        skipWS s
        let mutable selectors = []
        while not (check s TLBrace) && not (check s TEof) && not (check s TRBrace) do
            match ParserCombinators.peek s with
            | Some (TIdent "from") ->
                ParserCombinators.advance s |> ignore
                selectors <- From :: selectors
            | Some (TIdent "to") ->
                ParserCombinators.advance s |> ignore
                selectors <- To :: selectors
            | Some (TNumber n) ->
                ParserCombinators.advance s |> ignore
                matchTok s TPercent |> ignore
                selectors <- Percentage n :: selectors
            | Some TComma ->
                ParserCombinators.advance s |> ignore
            | _ ->
                ParserCombinators.advance s |> ignore
        if check s TLBrace then
            expect s TLBrace
            let decls = parseDeclarations s
            skipWS s
            expect s TRBrace
            { Selectors = List.rev selectors; Declarations = decls }
        else
            { Selectors = []; Declarations = [] })
    skipWS state
    expect state TRBrace
    KeyframesRule { Name = name; Keyframes = keyframes |> List.filter (fun kf -> not kf.Selectors.IsEmpty) }

and private parseStyleSheetItem state =
    skipWS state
    match ParserCombinators.peek state with
    | Some (TAtKeyword "media") ->
        ParserCombinators.advance state |> ignore
        Some (parseMediaRule state)
    | Some (TAtKeyword "keyframes") | Some (TAtKeyword "-webkit-keyframes") ->
        ParserCombinators.advance state |> ignore
        Some (parseKeyframesRule state)
    | Some (TAtKeyword "supports") ->
        ParserCombinators.advance state |> ignore
        Some (parseSupportsRule state)
    | Some (TAtKeyword "font-face") ->
        ParserCombinators.advance state |> ignore
        Some (parseFontFaceRule state)
    | Some (TAtKeyword "layer") ->
        ParserCombinators.advance state |> ignore
        parseLayerRule state
    | Some (TAtKeyword "container") ->
        ParserCombinators.advance state |> ignore
        Some (parseContainerRule state)
    | Some (TAtKeyword "import") ->
        ParserCombinators.advance state |> ignore
        skipWS state
        // Extract URL from: @import url("..."); or @import "...";
        // The tokenizer converts url("x") into TIdent "url(\"x\")"
        let mutable url = ""
        match ParserCombinators.peek state with
        | Some (TString s) ->
            url <- s
            ParserCombinators.advance state |> ignore
        | Some (TIdent s) when s.StartsWith("url(") ->
            let inner = s.Substring(4).TrimEnd(')')
            url <- inner.Trim('"').Trim('\'')
            ParserCombinators.advance state |> ignore
        | _ -> ()
        // Collect optional media query tokens until semicolon
        let mutable media = ""
        while not (check state TSemi) && not (check state TEof) do
            match ParserCombinators.advance state with
            | Some (TIdent s) -> media <- if media = "" then s else media + " " + s
            | _ -> ()
        if check state TSemi then expect state TSemi
        if url <> "" then
            Some (ImportRule { Url = url; MediaQuery = if media = "" then None else Some media })
        else
            None
    | Some (TAtKeyword name) ->
        // Skip other @-rules
        ParserCombinators.advance state |> ignore
        // @charset, @namespace are semicolon-terminated (no block)
        // Other at-rules are brace-terminated
        match name with
        | "charset" | "namespace" ->
            skipUntil state TSemi
        | _ ->
            skipUntil state TRBrace
        None
    | Some TRBrace ->
        // Stray closing brace at top level — consume it to avoid infinite loop
        ParserCombinators.advance state |> ignore
        None
    | Some TEof | None ->
        None
    | _ ->
        Some (NormalRule (parseRule state))

let parse (css: string) : StyleSheet =
    try
        let tokens = tokenize css
        let state = create tokens
        let items = ResizeArray<StyleSheetItem>()
        while not (check state TEof) && not (ParserCombinators.atEnd state) do
            let posBefore = state.Pos
            try
                match parseStyleSheetItem state with
                | Some item -> items.Add(item)
                | None -> ()
            with _ ->
                // Error recovery: skip the current rule.
                // If the error happened before '{' was consumed, we need to
                // skip the selector tokens, the '{', and the block body.
                // If the error happened after '{', we just need the closing '}'.
                // Track depth so nested {} inside the block are handled correctly.
                let mutable depth = 0
                let mutable found = false
                while not found do
                    match ParserCombinators.peek state with
                    | None | Some TEof -> found <- true
                    | Some TLBrace ->
                        ParserCombinators.advance state |> ignore
                        depth <- depth + 1
                    | Some TRBrace ->
                        ParserCombinators.advance state |> ignore
                        if depth > 0 then
                            depth <- depth - 1
                            if depth = 0 then found <- true
                        else
                            found <- true
                    | _ ->
                        ParserCombinators.advance state |> ignore
            // Ensure progress to avoid infinite loops on unexpected tokens
            if state.Pos = posBefore then
                ParserCombinators.advance state |> ignore
        items |> Seq.filter (function
            | NormalRule r when List.isEmpty r.Selectors -> false
            | NormalRule r when r.Declarations |> List.forall (fun d -> d.Property = "") -> false
            | _ -> true)
        |> List.ofSeq
    with ex ->
        eprintfn "CSS parse error: %s" ex.Message
        []
