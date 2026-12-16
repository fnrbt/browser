/// CSS parser with manual recursive descent
module Browser.CssParser

// ============================================================================
// AST
// ============================================================================

// Position is a fraction (0..1) parsed from a percentage stop; PositionPx is a
// length stop (px, resolved against the gradient line at paint time). At most one
// is Some; both None means auto-distribute. InterpolationHint is a bare
// percentage color hint following this stop, e.g. `red 0%, 25%, blue 100%`.
type GradientStop = { Color: byte * byte * byte * byte; Position: float option; PositionPx: float option; InterpolationHint: float option }
type GradientValue =
    | LinearGradientValue of angle: float * stops: GradientStop list * repeating: bool
    // isCircle; atX/atY are position percentages; sizeKeyword is the ending-shape
    // size ("farthest-corner" default); radiusPx is an explicit px extent (from a
    // length color-stop or explicit length size) when one is given.
    | RadialGradientValue of isCircle: bool * atX: float * atY: float * sizeKeyword: string * radiusPx: float option * stops: GradientStop list * repeating: bool
    | ConicGradientValue of fromAngle: float * atX: float * atY: float * stops: GradientStop list * repeating: bool

/// Calc expression AST
type CalcUnaryFunction =
    | CalcAbs
    | CalcSign
    | CalcSin
    | CalcCos
    | CalcTan
    | CalcAsin
    | CalcAcos
    | CalcAtan
    | CalcSqrt
    | CalcExp
    | CalcLog

type CalcBinaryFunction =
    | CalcPow
    | CalcMod
    | CalcRem
    | CalcLogBase
    | CalcAtan2

type CalcVariadicFunction =
    | CalcHypot

type CalcRoundStrategy =
    | RoundNearest
    | RoundUp
    | RoundDown
    | RoundToZero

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
    | CalcUnary of CalcUnaryFunction * CalcExpr
    | CalcBinary of CalcBinaryFunction * CalcExpr * CalcExpr
    | CalcVariadic of CalcVariadicFunction * CalcExpr list
    | CalcRound of CalcRoundStrategy * CalcExpr * CalcExpr option

/// A component value of a declaration (CSS Syntax §5.4); see "CSS Syntax-3 component-value tree".
/// Function names and dimension units are ASCII-lowercased by parseComponentValues (they are
/// case-insensitive); identifiers keep their case until normalizeComponents.
type ComponentValue =
    | CvIdent of string
    | CvNumber of value: float * raw: string
    | CvDimension of value: float * raw: string * unit: string
    | CvPercentage of value: float * raw: string
    | CvString of string
    | CvHash of string
    | CvUrl of source: string * address: string option   // url(...) as written; None when bad
    | CvComma
    | CvDelim of string                      // a single preserved delimiter (-, +, *, /, >, ~, =, .)
    | CvWhitespace
    | CvFunction of string * ComponentValue list   // name + argument component values (incl commas/ws)
    | CvBlock of string * ComponentValue list      // "(" | "[" | "{" + contents

type Value =
    | Keyword of string
    | Length of float * string
    | Color of byte * byte * byte * byte
    | CurrentColor                          // Special keyword: use element's computed color
    | Gradient of GradientValue
    | Gradients of GradientValue list       // Multi-layer background (first layer paints on top)
    | Calc of CalcExpr
    /// A declared value holding var() or light-dark(): parsed for the property only after
    /// substitution, at computed-value time (CSS Variables 1 §3).
    | Unresolved of ComponentValue list
    /// A longhand of a shorthand whose value held var(): the shorthand and its tokens, expanded
    /// after substitution (CSS Variables 1 §3.2).
    | PendingShorthand of shorthand: string * ComponentValue list
    | WithUrlBase of baseUrl: string * value: Value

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
    | AttrIncludes      // [attr~=value] - one item in a whitespace-separated list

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
    | Not of Selector list             // :not(sel1, sel2) - matches if none of the selectors match
    | Is of Selector list              // :is(sel1, sel2) - matches any of the selectors
    | Where of Selector list           // :where(sel1, sel2) - like :is() but zero specificity
    | Has of (Combinator option * Selector) list  // :has(sel) / :has(> sel) / :has(+ sel) — None = descendant
    | Lang of string list              // :lang(en, fr, *-Latn) - language ranges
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
    | Modal                            // :modal - an element in the top layer (a modal dialog)
    | PopoverOpen                     // :popover-open - a popover element that is showing
    | Defined                          // :defined - not an undefined / failed custom element
    | Indeterminate                    // :indeterminate - matches indeterminate checkboxes/radios/progress
    | Target                           // :target - matches element with ID matching URL fragment
    | FocusVisible                     // :focus-visible - matches focused elements via keyboard navigation
    | Host                             // :host - matches shadow host element from within shadow DOM
    | HostFn of Selector               // :host(compound) - the shadow host when it matches the compound
    | HostContext of Selector          // :host-context(compound) - the host when it or an ancestor matches
    | UnknownPseudo of string          // any unrecognized pseudo-class; never matches (keeps the rule valid)

and SimpleSelector =
    | SElement of string
    | SClass of string
    | SId of string
    | SUniversal
    | SAttribute of attrName: string * op: AttributeOp * value: (string * bool) option
    | SPseudoClass of PseudoClass  // For :not(:hover) etc.

and Selector =
    | Element of string
    | Class of string
    | Id of string
    | Universal
    | Attribute of attrName: string * op: AttributeOp * value: (string * bool) option
    | WithPseudoClass of Selector * PseudoClass
    | WithPseudoElement of Selector * PseudoElement
    | WithAttribute of Selector * attrName: string * op: AttributeOp * value: (string * bool) option
    | Compound of Selector * Selector                 // e.g., ".btn.primary" = Compound(Class "btn", Class "primary")
    | Combined of Selector * Combinator * Selector    // e.g., "div > p" = Combined(Element "div", Child, Element "p")

and PseudoElement =
    | Before
    | After
    | Backdrop                         // ::backdrop - the box under an element in the top layer
    | WebKitScrollbar                  // ::-webkit-scrollbar - the scroll container's control
    | Placeholder                      // ::placeholder - an input's or textarea's placeholder text
    | Slotted of Selector              // ::slotted(<compound>) - an element assigned to the slot (CSS Scoping 1 §3.2.2)
    | UnknownPseudoElement of string   // unrecognized pseudo-element; generates no box (never matches)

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

type ImportLayer =
    | AnonymousImportLayer
    | NamedImportLayer of string

type ImportRule = {
    Url: string
    Layer: ImportLayer option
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
    /// Statement-form @layer a, b, c; — declares layer order without a block.
    | LayerStatement of string list
    | ContainerRule of ContainerRule
    | PropertyRule of PropertyRule
    | ScopeRule of ScopeRule
    /// Internal intermediate produced by parseRuleBodyWithNesting: a nested
    /// selector string (containing `&`) and its decls; parseRuleAllowNesting
    /// substitutes `&` with the outer selector and rewrites to NormalRule.
    | NestedSelectorRule of selectorString:string * Declaration list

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

    // CSS Color 4 §7 system colors (resolved to light-scheme defaults; keys are lowercased
    // by the caller, so these match case-insensitively).
    ("canvas", (255uy, 255uy, 255uy, 255uy))
    ("canvastext", (0uy, 0uy, 0uy, 255uy))
    ("linktext", (0uy, 0uy, 238uy, 255uy))
    ("visitedtext", (85uy, 26uy, 139uy, 255uy))
    ("activetext", (255uy, 0uy, 0uy, 255uy))
    ("buttonface", (239uy, 239uy, 239uy, 255uy))
    ("buttontext", (0uy, 0uy, 0uy, 255uy))
    ("buttonborder", (118uy, 118uy, 118uy, 255uy))
    ("field", (255uy, 255uy, 255uy, 255uy))
    ("fieldtext", (0uy, 0uy, 0uy, 255uy))
    ("highlight", (181uy, 213uy, 255uy, 255uy))
    ("highlighttext", (0uy, 0uy, 0uy, 255uy))
    ("selecteditem", (181uy, 213uy, 255uy, 255uy))
    ("selecteditemtext", (0uy, 0uy, 0uy, 255uy))
    ("mark", (255uy, 255uy, 0uy, 255uy))
    ("marktext", (0uy, 0uy, 0uy, 255uy))
    ("graytext", (128uy, 128uy, 128uy, 255uy))
    ("accentcolor", (26uy, 115uy, 232uy, 255uy))
    ("accentcolortext", (255uy, 255uy, 255uy, 255uy))
]

// ============================================================================
// Lexer (character-level)
// ============================================================================

type Token =
    | TIdent of string
    | TUrl of source: string * address: string option
    | THash of string * idType: bool
    | TNumber of value: float * raw: string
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
    | TTildeEquals     // ~= - attribute whitespace-list includes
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
    | TCDO             // <!-- top-level legacy HTML comment opener
    | TCDC             // --> top-level legacy HTML comment closer
    | TDelim of string // preserved delimiter token for otherwise-unclassified punctuation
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
    c = ' ' || c = '\t' || c = '\n' || c = '\r' || c = '\u000C'

let private isIdentStart c =
    System.Char.IsLetter c || c = '-' || c = '_'

let private isIdentChar c =
    System.Char.IsLetterOrDigit c || c = '-' || c = '_'

let private isDigit c =
    c >= '0' && c <= '9'

// CSS Syntax: a sign is optional, and a leading decimal point needs a digit after it.
let private startsNumber (input: string) pos =
    let p = if input.[pos] = '+' || input.[pos] = '-' then pos + 1 else pos
    p < input.Length &&
        (isDigit input.[p] || (input.[p] = '.' && p + 1 < input.Length && isDigit input.[p + 1]))

let private isHexDigit c =
    (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')

let private skipWhitespace (state: LexerState) =
    let input = state.Input
    let length = input.Length
    let mutable pos = state.Pos
    while pos < length && isWhitespace input.[pos] do
        pos <- pos + 1
    state.Pos <- pos

let private skipComments (state: LexerState) =
    let mutable cont = true
    while cont && not (atEnd state) do
        skipWhitespace state
        let input = state.Input
        let length = input.Length
        if state.Pos + 1 < length && input.[state.Pos] = '/' && input.[state.Pos + 1] = '*' then
            let mutable pos = state.Pos + 2
            while pos + 1 < length && not (input.[pos] = '*' && input.[pos + 1] = '/') do
                pos <- pos + 1
            if pos + 1 < length then
                pos <- pos + 2
            state.Pos <- pos
        else
            cont <- false

let private readIdent (state: LexerState) =
    // CSS identifiers can contain escapes for characters that would otherwise
    // be illegal (`.h-\[5rem\]`, `.max-w-\(--w\)`, etc.). Tailwind v4 leans on
    // this heavily. We resolve escapes inline so the returned string is the
    // *unescaped* class name (matches HTML class attribute values).
    let input = state.Input
    let length = input.Length
    let start = state.Pos
    let mutable pos = start
    while pos < length && isIdentChar input.[pos] do
        pos <- pos + 1
    if pos >= length || input.[pos] <> '\\' || pos + 1 >= length then
        state.Pos <- pos
        if start = 0 && pos = length then input
        elif pos = start then ""
        else input.Substring(start, pos - start)
    else
        let sb = System.Text.StringBuilder()
        if pos > start then
            sb.Append(input, start, pos - start) |> ignore
        state.Pos <- pos
        let mutable cont = true
        while cont && not (atEnd state) do
            let c = peek state
            if c = '\\' && state.Pos + 1 < input.Length then
                let next = input.[state.Pos + 1]
                if isHexDigit next then
                    advance state |> ignore  // consume backslash
                    let hexStart = state.Pos
                    let mutable hexCount = 0
                    while not (atEnd state) && hexCount < 6 && isHexDigit (peek state) do
                        advance state |> ignore
                        hexCount <- hexCount + 1
                    let hexStr = input.Substring(hexStart, state.Pos - hexStart)
                    match System.Int32.TryParse(hexStr, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture) with
                    | true, codePoint when codePoint > 0 && codePoint <= 0x10FFFF ->
                        sb.Append(System.Char.ConvertFromUtf32(codePoint)) |> ignore
                    | _ -> ()
                    if not (atEnd state) && (peek state = ' ' || peek state = '\t') then
                        advance state |> ignore
                else
                    advance state |> ignore  // consume backslash
                    sb.Append(next) |> ignore
                    advance state |> ignore  // consume escaped char
            elif isIdentChar c then
                sb.Append(c) |> ignore
                advance state |> ignore
            else
                cont <- false
        sb.ToString()

let private readNumber (state: LexerState) =
    let input = state.Input
    let length = input.Length
    let start = state.Pos
    let mutable pos = start
    // Handle optional leading sign
    if pos < length && (input.[pos] = '-' || input.[pos] = '+') then
        pos <- pos + 1
    while pos < length && isDigit input.[pos] do pos <- pos + 1
    if pos + 1 < length && input.[pos] = '.' && isDigit input.[pos + 1] then
        pos <- pos + 2
        while pos < length && isDigit input.[pos] do pos <- pos + 1
    // Scientific notation: e/E, optional sign, one or more digits (CSS Syntax §4.3.12)
    if pos < length && (input.[pos] = 'e' || input.[pos] = 'E') then
        let mutable ep = pos + 1
        if ep < length && (input.[ep] = '+' || input.[ep] = '-') then ep <- ep + 1
        if ep < length && isDigit input.[ep] then
            pos <- ep
            while pos < length && isDigit input.[pos] do pos <- pos + 1
    state.Pos <- pos
    let numStr = if start = 0 && pos = length then input else input.Substring(start, pos - start)
    match System.Double.TryParse(numStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
    | true, n -> n, numStr
    | false, _ -> 0.0, numStr

// Both a string token and an unquoted URL can carry CSS escapes.
let private readEscape (input: string) pos (sb: System.Text.StringBuilder) =
    if pos >= input.Length then
        sb.Append('\uFFFD') |> ignore
        pos
    elif isHexDigit input.[pos] then
        let mutable stop = pos
        let mutable codePoint = 0
        while stop < input.Length && stop - pos < 6 && isHexDigit input.[stop] do
            let c = input.[stop]
            let digit = if isDigit c then int c - int '0' else int (System.Char.ToLowerInvariant c) - int 'a' + 10
            codePoint <- codePoint * 16 + digit
            stop <- stop + 1
        if codePoint = 0 || codePoint > 0x10FFFF || (codePoint >= 0xD800 && codePoint <= 0xDFFF) then
            sb.Append('\uFFFD') |> ignore
        else sb.Append(System.Char.ConvertFromUtf32(codePoint)) |> ignore
        if stop + 1 < input.Length && input.[stop] = '\r' && input.[stop + 1] = '\n' then stop + 2
        elif stop < input.Length && isWhitespace input.[stop] then stop + 1
        else stop
    else
        sb.Append(input.[pos]) |> ignore
        pos + 1

let private readString (state: LexerState) quote =
    let input = state.Input
    let length = input.Length
    let start = state.Pos + 1
    let mutable pos = start
    // CSS Syntax §4.3.5: a raw (unescaped) newline ends a *bad-string*; it is NOT part of the
    // string and must be left for the tokenizer (an escaped newline, handled below, is a line
    // continuation). Stopping here prevents an unterminated string from swallowing the rest of
    // the stylesheet.
    while pos < length && input.[pos] <> quote && input.[pos] <> '\n' && input.[pos] <> '\r' && input.[pos] <> '\u000C' && input.[pos] <> '\\' do
        pos <- pos + 1
    if pos >= length || input.[pos] <> '\\' then
        let endPos = pos
        if pos < length && input.[pos] = quote then
            pos <- pos + 1
        state.Pos <- pos
        if endPos <= start then ""
        else input.Substring(start, endPos - start)
    else
        let sb = System.Text.StringBuilder()
        if pos > start then
            sb.Append(input, start, pos - start) |> ignore
        while pos < length && input.[pos] <> quote && input.[pos] <> '\n' && input.[pos] <> '\r' && input.[pos] <> '\u000C' do
            if input.[pos] = '\\' then
                pos <- pos + 1
                if pos + 1 < length && input.[pos] = '\r' && input.[pos + 1] = '\n' then pos <- pos + 2
                elif pos < length && (input.[pos] = '\n' || input.[pos] = '\r' || input.[pos] = '\u000C') then pos <- pos + 1
                elif pos < length then pos <- readEscape input pos sb
            else
                sb.Append(input.[pos]) |> ignore
                pos <- pos + 1
        // Consume the closing quote only if we actually stopped on it; a newline (bad-string) or
        // EOF is left in place so the next token resumes correctly.
        if pos < length && input.[pos] = quote then
            pos <- pos + 1
        state.Pos <- pos
        sb.ToString()

let private readUrl (state: LexerState) start =
    // Enter at the opening parenthesis; retain the URL token's exact source for CSSOM.
    let input = state.Input
    let length = input.Length
    state.Pos <- state.Pos + 1
    skipWhitespace state
    let mutable pos = state.Pos
    let mutable bad = false
    let mutable address = ""
    if pos < length && (input.[pos] = '"' || input.[pos] = '\'') then
        let quote = input.[pos]
        let quoteStart = pos
        address <- readString state quote
        bad <- state.Pos <= quoteStart + 1 || input.[state.Pos - 1] <> quote
        skipWhitespace state
        pos <- state.Pos
        if pos < length && input.[pos] = ')' then pos <- pos + 1
        elif pos < length then bad <- true
    else
        let sb = System.Text.StringBuilder()
        let mutable ended = false
        let mutable whitespace = false
        while pos < length && not ended do
            let c = input.[pos]
            if c = ')' then
                pos <- pos + 1
                ended <- true
            elif isWhitespace c then
                whitespace <- true
                pos <- pos + 1
            elif c = '\\' && not (pos + 1 < length && (input.[pos + 1] = '\n' || input.[pos + 1] = '\r' || input.[pos + 1] = '\u000C')) then
                if whitespace then bad <- true
                pos <- readEscape input (pos + 1) sb
            else
                if whitespace || c = '(' || c = '"' || c = '\'' || c = '\\' || int c < 32 || c = '\u007F' then bad <- true
                sb.Append(c) |> ignore
                pos <- pos + 1
        address <- sb.ToString()
    state.Pos <- pos
    TUrl (input.Substring(start, pos - start), if bad then None else Some address)

let rec private nextToken (state: LexerState) =
    // Consume all contiguous whitespace and CSS comments as a group.
    // If any were consumed, emit a single TWhitespace token.
    let startPos = state.Pos
    let mutable wsLoop = true
    while wsLoop && not (atEnd state) do
        let input = state.Input
        let length = input.Length
        let pos = state.Pos
        if pos < length && isWhitespace input.[pos] then
            let mutable p = pos
            while p < length && isWhitespace input.[p] do
                p <- p + 1
            state.Pos <- p
        elif pos + 1 < length && input.[pos] = '/' && input.[pos + 1] = '*' then
            let mutable p = pos + 2
            while p + 1 < length && not (input.[p] = '*' && input.[p + 1] = '/') do
                p <- p + 1
            if p + 1 < length then
                p <- p + 2
            state.Pos <- p
        else
            wsLoop <- false
    if state.Pos > startPos then
        if atEnd state then TEof else TWhitespace
    elif atEnd state then TEof
    else
        let input = state.Input
        let length = input.Length
        let pos = state.Pos
        let c = input.[pos]
        match c with
        | ('.' | '+' | '-') when startsNumber input pos ->
            TNumber (readNumber state)
        | '.' -> state.Pos <- pos + 1; TDot
        | '*' ->
            if pos + 1 < length && input.[pos + 1] = '=' then
                state.Pos <- pos + 2
                TStarEquals
            else
                state.Pos <- pos + 1
                TStar
        | ',' -> state.Pos <- pos + 1; TComma
        | '(' -> state.Pos <- pos + 1; TLParen
        | ')' -> state.Pos <- pos + 1; TRParen
        | '{' -> state.Pos <- pos + 1; TLBrace
        | '}' -> state.Pos <- pos + 1; TRBrace
        | '[' -> state.Pos <- pos + 1; TLBracket
        | ']' -> state.Pos <- pos + 1; TRBracket
        | '=' -> state.Pos <- pos + 1; TEquals
        | '^' ->
            if pos + 1 < length && input.[pos + 1] = '=' then
                state.Pos <- pos + 2
                TCaretEquals
            else
                state.Pos <- pos + 1
                TDelim "^"
        | '$' ->
            if pos + 1 < length && input.[pos + 1] = '=' then
                state.Pos <- pos + 2
                TDollarEquals
            else
                state.Pos <- pos + 1
                TDelim "$"
        | '|' ->
            if pos + 1 < length && input.[pos + 1] = '=' then
                state.Pos <- pos + 2
                TPipeEquals
            else
                state.Pos <- pos + 1
                TDelim "|"
        | '&' ->
            // CSS Nesting parent selector marker — emit as identifier so we
            // can detect and substitute it in parseRuleBodyWithNesting.
            advance state |> ignore
            TIdent "&"
        | '>' ->
            advance state |> ignore
            if not (atEnd state) && peek state = '=' then
                advance state |> ignore
                TIdent ">="
            else TGt
        | '<' ->
            if pos + 3 < length && input.[pos + 1] = '!' && input.[pos + 2] = '-' && input.[pos + 3] = '-' then
                state.Pos <- pos + 4
                TCDO
            else
                advance state |> ignore
                if not (atEnd state) && peek state = '=' then
                    advance state |> ignore
                    TIdent "<="
                else TDelim "<"
        | '-' when pos + 2 < length && input.[pos + 1] = '-' && input.[pos + 2] = '>' ->
            state.Pos <- pos + 3
            TCDC
        | '+' ->
            advance state |> ignore
            TPlus
        | '~' ->
            if pos + 1 < length && input.[pos + 1] = '=' then
                state.Pos <- pos + 2
                TTildeEquals  // ~= whitespace-list includes
            else
                state.Pos <- pos + 1
                TTilde
        | '%' -> state.Pos <- pos + 1; TPercent
        | '/' -> state.Pos <- pos + 1; TSlash
        | '-' ->
            // CSS custom property (--name), prefixed identifier, or minus operator
            let start = pos
            let p = pos + 1
            if p < length && input.[p] = '-' then
                // Possible CSS custom property: --name
                state.Pos <- pos + 2
                if not (atEnd state) && (isIdentStart (peek state) || isDigit (peek state)) then
                    // Read the rest of the identifier (escapes handled by readIdent)
                    let suffix = readIdent state
                    TIdent ("--" + suffix)
                else
                    // Just "--" without identifier, back up and return TMinus for the first -
                    state.Pos <- start + 1
                    TMinus
            elif p < length && (isIdentStart input.[p] || input.[p] = '\\') then
                // Use readIdent so backslash escapes inside prefixed identifiers are honored.
                state.Pos <- p
                let suffix = readIdent state
                TIdent ("-" + suffix)
            else
                state.Pos <- start + 1
                TMinus
        | ':' ->
            if pos + 1 < length && input.[pos + 1] = ':' then
                state.Pos <- pos + 2
                TDoubleColon
            else
                state.Pos <- pos + 1
                TColon
        | ';' -> state.Pos <- pos + 1; TSemi
        | '"' -> TString (readString state '"')
        | '\'' -> TString (readString state '\'')
        | '#' ->
            state.Pos <- pos + 1
            let idType = state.Pos < length && (isIdentStart input.[state.Pos] || input.[state.Pos] = '\\')
            THash (readIdent state, idType)
        | '@' ->
            state.Pos <- pos + 1
            TAtKeyword (readIdent state)
        | '!' -> state.Pos <- pos + 1; TExclamation
        | c when isDigit c ->
            TNumber (readNumber state)
        | c when isIdentStart c || c = '\\' && pos + 1 < length ->
            let ident = readIdent state
            if ident.Equals("url", System.StringComparison.OrdinalIgnoreCase) && state.Pos < length && input.[state.Pos] = '(' then
                readUrl state pos
            else
                TIdent ident
        | _ ->
            state.Pos <- pos + 1
            TDelim (string c)

let private tokenizeResizeArray (input: string) =
    let state = { Input = input; Pos = 0 }
    let tokens = ResizeArray<Token>()
    let mutable done' = false
    while not done' do
        let tok = nextToken state
        tokens.Add(tok)
        if tok = TEof then
            done' <- true
    tokens

let private tokenizeArray (input: string) =
    (tokenizeResizeArray input).ToArray()

let tokenize (input: string) =
    tokenizeResizeArray input |> List.ofSeq

let private tokenKindBenchmarkCode tok =
    match tok with
    | TIdent _ -> 1
    | THash _ -> 2
    | TNumber _ -> 3
    | TDot -> 4
    | TStar -> 5
    | TComma -> 6
    | TLParen -> 7
    | TRParen -> 8
    | TLBrace -> 9
    | TRBrace -> 10
    | TLBracket -> 11
    | TRBracket -> 12
    | TEquals -> 13
    | TCaretEquals -> 14
    | TDollarEquals -> 15
    | TStarEquals -> 16
    | TPipeEquals -> 17
    | TColon -> 18
    | TDoubleColon -> 19
    | TSemi -> 20
    | TString _ -> 28
    | TAtKeyword _ -> 29
    | TGt -> 21
    | TPlus -> 22
    | TTilde -> 23
    | TMinus -> 24
    | TSlash -> 25
    | TPercent -> 26
    | TWhitespace -> 27
    | TExclamation -> 30
    | TEof -> 31
    | TTildeEquals -> 32
    | TCDO -> 33
    | TCDC -> 34
    | TDelim _ -> 35
    | TUrl _ -> 36

let private nextTokenWindowFromBenchmarkShape (css: string) startIndex =
    let state = { Input = css; Pos = 0 }
    let mutable idx = 0
    let mutable c0 = 0
    let mutable c1 = 0
    let mutable c2 = 0
    let mutable c3 = 0
    let mutable c4 = 0
    while idx <= startIndex + 4 do
        let code = tokenKindBenchmarkCode (nextToken state)
        if idx = startIndex then c0 <- code
        elif idx = startIndex + 1 then c1 <- code
        elif idx = startIndex + 2 then c2 <- code
        elif idx = startIndex + 3 then c3 <- code
        elif idx = startIndex + 4 then c4 <- code
        idx <- idx + 1
    ((((c0 * 40 + c1) * 40 + c2) * 40 + c3) * 40 + c4)

let nextTokenWindow0BenchmarkShape (css: string) =
    nextTokenWindowFromBenchmarkShape css 0

let nextTokenWindow5BenchmarkShape (css: string) =
    nextTokenWindowFromBenchmarkShape css 5

let nextTokenWindowBenchmarkShape (css: string) =
    nextTokenWindowFromBenchmarkShape css 10

let nextTokenWindowPosBenchmarkShape (css: string) =
    let state = { Input = css; Pos = 0 }
    let mutable idx = 0
    let mutable p10 = 0
    let mutable p11 = 0
    let mutable p12 = 0
    let mutable p13 = 0
    let mutable p14 = 0
    while idx <= 14 do
        nextToken state |> ignore
        if idx = 10 then p10 <- state.Pos
        elif idx = 11 then p11 <- state.Pos
        elif idx = 12 then p12 <- state.Pos
        elif idx = 13 then p13 <- state.Pos
        elif idx = 14 then p14 <- state.Pos
        idx <- idx + 1
    ((((p10 * 64 + p11) * 64 + p12) * 64 + p13) * 64 + p14)

let nextTokenCode12BenchmarkShape (css: string) =
    let state = { Input = css; Pos = 0 }
    let mutable idx = 0
    let mutable result = 0
    while idx <= 12 do
        let code = tokenKindBenchmarkCode (nextToken state)
        if idx = 12 then result <- code
        idx <- idx + 1
    result

let nextTokenCharCode12BenchmarkShape (css: string) =
    let state = { Input = css; Pos = 0 }
    let mutable idx = 0
    while idx < 12 do
        nextToken state |> ignore
        idx <- idx + 1
    int css.[state.Pos]

// ============================================================================
// Parser (token-level, using ParserCombinators)
// ============================================================================

open Browser.ParserCombinators

let private createTokenState css =
    tokenizeArray css |> createArray

let private cssParserAtEnd (state: ParserState<Token>) =
    state.Pos >= state.Tokens.Length

let private cssPeekToken (state: ParserState<Token>) =
    if cssParserAtEnd state then TEof
    else state.Tokens.[state.Pos]

let private cssAdvanceToken (state: ParserState<Token>) =
    let tok = cssPeekToken state
    if not (cssParserAtEnd state) then
        state.Pos <- state.Pos + 1
    tok

let private cssTokenEquals left right =
    match left, right with
    | TIdent a, TIdent b -> a = b
    | THash (a, ai), THash (b, bi) -> a = b && ai = bi
    | TNumber (av, ar), TNumber (bv, br) -> av = bv && ar = br
    | TDot, TDot
    | TStar, TStar
    | TComma, TComma
    | TLParen, TLParen
    | TRParen, TRParen
    | TLBrace, TLBrace
    | TRBrace, TRBrace
    | TLBracket, TLBracket
    | TRBracket, TRBracket
    | TEquals, TEquals
    | TCaretEquals, TCaretEquals
    | TDollarEquals, TDollarEquals
    | TStarEquals, TStarEquals
    | TPipeEquals, TPipeEquals
    | TTildeEquals, TTildeEquals
    | TColon, TColon
    | TDoubleColon, TDoubleColon
    | TSemi, TSemi
    | TGt, TGt
    | TPlus, TPlus
    | TTilde, TTilde
    | TMinus, TMinus
    | TSlash, TSlash
    | TPercent, TPercent
    | TWhitespace, TWhitespace
    | TExclamation, TExclamation
    | TEof, TEof -> true
    | TString a, TString b -> a = b
    | TAtKeyword a, TAtKeyword b -> a = b
    | _ -> false

let private cssCheck (state: ParserState<Token>) tok =
    cssTokenEquals (cssPeekToken state) tok

let private cssAtEof (state: ParserState<Token>) =
    match cssPeekToken state with
    | TEof -> true
    | _ -> false

let private cssAtWhitespace (state: ParserState<Token>) =
    match cssPeekToken state with
    | TWhitespace -> true
    | _ -> false

let private cssAtLBrace (state: ParserState<Token>) =
    match cssPeekToken state with
    | TLBrace -> true
    | _ -> false

let private cssAtRBrace (state: ParserState<Token>) =
    match cssPeekToken state with
    | TRBrace -> true
    | _ -> false

let private cssAtRBracket (state: ParserState<Token>) =
    match cssPeekToken state with
    | TRBracket -> true
    | _ -> false

let private cssAtLParen (state: ParserState<Token>) =
    match cssPeekToken state with
    | TLParen -> true
    | _ -> false

let private cssAtRParen (state: ParserState<Token>) =
    match cssPeekToken state with
    | TRParen -> true
    | _ -> false

let private cssAtComma (state: ParserState<Token>) =
    match cssPeekToken state with
    | TComma -> true
    | _ -> false

let private cssAtSemi (state: ParserState<Token>) =
    match cssPeekToken state with
    | TSemi -> true
    | _ -> false

let private cssMatchRBracket (state: ParserState<Token>) =
    if cssAtRBracket state then
        cssAdvanceToken state |> ignore
        true
    else false

let private cssMatchSemi (state: ParserState<Token>) =
    if cssAtSemi state then
        cssAdvanceToken state |> ignore
        true
    else false

let private cssMatchRParen (state: ParserState<Token>) =
    if cssAtRParen state then
        cssAdvanceToken state |> ignore
        true
    else false

let private cssExpectColon (state: ParserState<Token>) =
    match cssPeekToken state with
    | TColon -> cssAdvanceToken state |> ignore
    | tok -> failwithf "Expected %A but got %A at position %d" TColon tok state.Pos

let private cssExpectLBrace (state: ParserState<Token>) =
    match cssPeekToken state with
    | TLBrace -> cssAdvanceToken state |> ignore
    | tok -> failwithf "Expected %A but got %A at position %d" TLBrace tok state.Pos

let private cssExpectRBrace (state: ParserState<Token>) =
    match cssPeekToken state with
    | TRBrace -> cssAdvanceToken state |> ignore
    | tok -> failwithf "Expected %A but got %A at position %d" TRBrace tok state.Pos

let private cssMatchTok (state: ParserState<Token>) tok =
    if cssCheck state tok then
        cssAdvanceToken state |> ignore
        true
    else false

let private cssExpect (state: ParserState<Token>) tok =
    if not (cssMatchTok state tok) then
        failwithf "Expected %A but got %A at position %d" tok (cssPeekToken state) state.Pos

let private cssRecoverRule (state: ParserState<Token>) consumeOuterClose =
    let mutable depth = 0
    let mutable found = false
    while not found do
        match cssPeekToken state with
        | TEof -> found <- true
        | TLBrace ->
            cssAdvanceToken state |> ignore
            depth <- depth + 1
        | TRBrace ->
            if depth > 0 then
                cssAdvanceToken state |> ignore
                depth <- depth - 1
                if depth = 0 then
                    found <- true
            elif consumeOuterClose then
                cssAdvanceToken state |> ignore
                found <- true
            else
                found <- true
        | _ ->
            cssAdvanceToken state |> ignore

/// The text of an @media prelude, rebuilt from its tokens with the source's spacing: a space only
/// where the source had whitespace, so a value reads back as written (calc(1120px - 1px), not
/// "calc ( 1120 px 1 px )"), and its operators and commas are kept (Wikipedia's
/// (max-width:calc(1120px - 1px)) lost its minus and never matched).
let private mediaQueryText (tokens: Token list) : string =
    let sb = System.Text.StringBuilder()
    let mutable spaceBefore = false
    for token in tokens do
        let part =
            match token with
            | TIdent s -> s
            | TNumber (_, raw) -> raw
            | TColon -> ":"
            | THash (h, _) -> "#" + h
            | TString s -> s
            | TGt -> ">"  // bare `>` in a media range, e.g. (width > 600px)
            | TDelim d -> d
            | TLParen -> "("
            | TRParen -> ")"
            | TMinus -> "-"
            | TPlus -> "+"
            | TStar -> "*"
            | TSlash -> "/"
            | TComma -> ","
            | TPercent -> "%"
            | _ -> ""
        match token with
        | TWhitespace -> spaceBefore <- true
        | _ when part <> "" ->
            if spaceBefore && sb.Length > 0 then sb.Append(' ') |> ignore
            sb.Append(part) |> ignore
            spaceBefore <- false
        | _ -> spaceBefore <- true
    sb.ToString().Trim()

/// Skip TWhitespace tokens in the parser state
let private skipWS (state: ParserState<Token>) =
    while cssAtWhitespace state do
        cssAdvanceToken state |> ignore

// ============================================================================
// CSS Syntax-3 component-value tree
// ============================================================================
// A structured representation of a declaration value (CSS Syntax §5.4): instead
// of heuristically restringifying the token stream (parseValueTokens, which drops
// the author's whitespace and re-inserts it — producing `translate(-5px,  -5px)`
// double-spaces and unit-whitelist gluing), values parse into a faithful tree of
// preserved tokens, functions, and simple blocks. serializeComponentValues then
// round-trips it losslessly. This is the canonical value model; the typed `Value`
// parser still consumes the (now-faithful) serialization.


/// Format a CSS number without a trailing ".0" (5.0 → "5", 0.5 → "0.5", -5.0 → "-5").
let private fmtCssNumber (n: float) : string =
    if System.Double.IsNaN n || System.Double.IsInfinity n then "0"
    elif n = floor n && abs n < 1e15 then sprintf "%d" (int64 n)
    else n.ToString("0.################", System.Globalization.CultureInfo.InvariantCulture)

/// `s` with ASCII letters lowercased (CSS's case-insensitive matching); `s` when it has none.
let lowerAscii (s: string) =
    let mutable upper = false
    for c in s do
        if c >= 'A' && c <= 'Z' then upper <- true
    if upper then s.ToLowerInvariant() else s

/// Parse a declaration value's token list into a component-value tree
/// (CSS Syntax §5.4.7 "consume a list of component values").
let parseComponentValues (tokens: Token list) : ComponentValue list =
    let arr = List.toArray tokens
    let n = arr.Length
    // Consume component values from `start` until `closer` (or EOF). Returns
    // (values, indexAfterCloser). Functions/blocks recurse.
    let rec consume (start: int) (closer: Token option) : ComponentValue list * int =
        let out = ResizeArray<ComponentValue>()
        let mutable i = start
        let mutable stop = false
        while not stop && i < n do
            let tok = arr.[i]
            match closer with
            | Some c when tok = c -> i <- i + 1; stop <- true
            | _ ->
                match tok with
                | TWhitespace -> out.Add CvWhitespace; i <- i + 1
                | TComma -> out.Add CvComma; i <- i + 1
                | TString s -> out.Add (CvString s); i <- i + 1
                | TUrl (source, address) -> out.Add (CvUrl (source, address)); i <- i + 1
                | THash (s, _) -> out.Add (CvHash s); i <- i + 1
                | TLParen -> let (inner, ni) = consume (i + 1) (Some TRParen) in out.Add (CvBlock ("(", inner)); i <- ni
                | TLBracket -> let (inner, ni) = consume (i + 1) (Some TRBracket) in out.Add (CvBlock ("[", inner)); i <- ni
                | TLBrace -> let (inner, ni) = consume (i + 1) (Some TRBrace) in out.Add (CvBlock ("{", inner)); i <- ni
                | TRParen | TRBracket | TRBrace -> i <- i + 1   // unmatched closer: drop (error recovery)
                | TNumber (num, raw) ->
                    // A number immediately followed (no whitespace token) by an ident is a
                    // <dimension>; by '%' is a <percentage>; otherwise a bare <number>.
                    if i + 1 < n && (match arr.[i + 1] with TIdent _ -> true | _ -> false) then
                        let unit = match arr.[i + 1] with TIdent u -> lowerAscii u | _ -> ""
                        out.Add (CvDimension (num, raw, unit)); i <- i + 2
                    elif i + 1 < n && arr.[i + 1] = TPercent then
                        out.Add (CvPercentage (num, raw)); i <- i + 2
                    else
                        out.Add (CvNumber (num, raw)); i <- i + 1
                | TIdent name ->
                    // An ident immediately followed by '(' is a function.
                    if i + 1 < n && arr.[i + 1] = TLParen then
                        let (args, ni) = consume (i + 2) (Some TRParen)
                        out.Add (CvFunction (lowerAscii name, args)); i <- ni
                    else
                        out.Add (CvIdent name); i <- i + 1
                | TPercent -> out.Add (CvDelim "%"); i <- i + 1   // stray % (no preceding number)
                | TMinus -> out.Add (CvDelim "-"); i <- i + 1
                | TPlus -> out.Add (CvDelim "+"); i <- i + 1
                | TStar -> out.Add (CvDelim "*"); i <- i + 1
                | TSlash -> out.Add (CvDelim "/"); i <- i + 1
                | TDot -> out.Add (CvDelim "."); i <- i + 1
                | TColon -> out.Add (CvDelim ":"); i <- i + 1
                | TGt -> out.Add (CvDelim ">"); i <- i + 1
                | TTilde -> out.Add (CvDelim "~"); i <- i + 1
                | TEquals -> out.Add (CvDelim "="); i <- i + 1
                | TExclamation -> out.Add (CvDelim "!"); i <- i + 1
                | TDelim d -> out.Add (CvDelim d); i <- i + 1
                | TEof -> stop <- true
                | _ -> i <- i + 1   // TSemi/TAt*/attribute-ops shouldn't appear inside a value; skip
        (List.ofSeq out, i)
    fst (consume 0 None)

/// Serialize a component-value tree back to a faithful CSS string (CSS Syntax §"serialization").
let rec serializeComponentValues (cvs: ComponentValue list) : string =
    let sb = System.Text.StringBuilder()
    let closeOf op = match op with "(" -> ")" | "[" -> "]" | "{" -> "}" | _ -> ""
    for cv in cvs do
        match cv with
        | CvIdent s -> sb.Append s |> ignore
        | CvNumber (_, raw) -> sb.Append raw |> ignore
        | CvDimension (_, raw, unit) -> sb.Append raw |> ignore; sb.Append unit |> ignore
        | CvPercentage (_, raw) -> sb.Append raw |> ignore; sb.Append '%' |> ignore
        | CvString s -> sb.Append '"' |> ignore; sb.Append s |> ignore; sb.Append '"' |> ignore
        | CvHash s -> sb.Append '#' |> ignore; sb.Append s |> ignore
        | CvUrl (source, Some _) -> sb.Append source |> ignore
        | CvUrl (_, None) -> sb.Append "url()" |> ignore
        | CvComma -> sb.Append ',' |> ignore
        | CvDelim d -> sb.Append d |> ignore
        | CvWhitespace -> sb.Append ' ' |> ignore
        | CvFunction (name, args) -> sb.Append name |> ignore; sb.Append '(' |> ignore; sb.Append (serializeComponentValues args) |> ignore; sb.Append ')' |> ignore
        | CvBlock (op, inner) -> sb.Append op |> ignore; sb.Append (serializeComponentValues inner) |> ignore; sb.Append (closeOf op) |> ignore
    sb.ToString()

/// Whether the tree holds an arbitrary substitution function, var() or light-dark(): such a
/// value is parsed only after substitution (CSS Variables 1 §3).
let rec hasSubstitution (cvs: ComponentValue list) =
    cvs |> List.exists (fun cv ->
        match cv with
        | CvFunction (("var" | "light-dark" | "env"), _) -> true
        | CvFunction (_, args) -> hasSubstitution args
        | CvBlock (_, inner) -> hasSubstitution inner
        | _ -> false)

/// Properties whose values hold author-named identifiers (<custom-ident>, family names) that
/// keep their case; every other property's identifiers are ASCII case-insensitive keywords.
let private caseSensitiveValueProperties =
    set [ "font-family"; "font"; "font-feature-settings"; "font-variation-settings"; "font-palette"
          "font-variant-alternates"; "animation"; "animation-name"; "animation-timeline"
          "counter-reset"; "counter-increment"; "counter-set"; "list-style"; "list-style-type"
          "content"; "quotes"; "grid"; "grid-area"; "grid-row"; "grid-column"; "grid-row-start"
          "grid-row-end"; "grid-column-start"; "grid-column-end"; "grid-template"
          "grid-template-areas"; "grid-template-rows"; "grid-template-columns"; "container"
          "container-name"; "view-transition-name"; "view-transition-class"; "anchor-name"
          "position-anchor"; "position-try"; "position-try-fallbacks"; "scroll-timeline"
          "scroll-timeline-name"; "view-timeline"; "view-timeline-name"; "timeline-scope"; "page" ]

/// A property's value with its keywords in lowercase (CSS keywords are ASCII case-insensitive),
/// so everything after the parser compares them exactly. Dashed idents (custom property names)
/// and the identifiers of properties that name things keep their case.
/// Whether a property's identifiers are all keywords (ASCII case-insensitive).
let identifiersAreKeywords (property: string) =
    not (property.StartsWith("--", System.StringComparison.Ordinal) || caseSensitiveValueProperties.Contains property)

let rec normalizeComponents (property: string) (cvs: ComponentValue list) : ComponentValue list =
    if not (identifiersAreKeywords property) then cvs
    else
        cvs |> List.map (fun cv ->
            match cv with
            | CvIdent name when not (name.StartsWith("--", System.StringComparison.Ordinal)) -> CvIdent (lowerAscii name)
            | CvFunction (name, args) -> CvFunction (name, normalizeComponents property args)
            | CvBlock (opener, inner) -> CvBlock (opener, normalizeComponents property inner)
            | other -> other)

/// The tree with its url()s resolved against `baseUrl` (fragment-only and data: URLs stay), as
/// CssScan.rewriteUrls does for text.
let rec rebaseUrls (rewrite: string -> string) (cvs: ComponentValue list) : ComponentValue list =
    cvs |> List.map (fun cv ->
        match cv with
        | CvUrl (_, Some address) when address <> "" && not (address.StartsWith("#")) && not (address.StartsWith("data:", System.StringComparison.OrdinalIgnoreCase)) ->
            let resolved = rewrite address
            let escaped = resolved.Replace("\\", "\\\\").Replace("\"", "\\\"")
            CvUrl ("url(\"" + escaped + "\")", Some resolved)
        | CvFunction (name, args) -> CvFunction (name, rebaseUrls rewrite args)
        | CvBlock (opener, inner) -> CvBlock (opener, rebaseUrls rewrite inner)
        | other -> other)

/// Round a float channel value to the nearest 8-bit value, clamped to [0,255].
/// CSS Color 4 serializes channels by rounding to nearest (not truncating).
let private roundByte (x: float) : byte =
    let r = System.Math.Round(x, System.MidpointRounding.AwayFromZero)
    byte (min 255.0 (max 0.0 r))

/// Parse a CSS <angle> (or bare <number>, treated as degrees) to degrees.
/// Supports deg, grad, rad, turn per CSS Values 4 §7.1.
let parseAngleDegrees (s: string) : float option =
    let s = s.Trim().ToLowerInvariant()
    let num (str: string) =
        match System.Double.TryParse(str, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, v) -> Some v
        | _ -> None
    if s.EndsWith("grad") then num (s.Substring(0, s.Length - 4)) |> Option.map (fun v -> v * 0.9)
    elif s.EndsWith("turn") then num (s.Substring(0, s.Length - 4)) |> Option.map (fun v -> v * 360.0)
    elif s.EndsWith("deg") then num (s.Substring(0, s.Length - 3))
    elif s.EndsWith("rad") then num (s.Substring(0, s.Length - 3)) |> Option.map (fun v -> v * 180.0 / System.Math.PI)
    else num s

/// Parse a color component value (number or percentage) to byte
let private parseColorComponent (s: string) (maxVal: float) : byte option =
    let s = s.Trim()
    if s = "none" then Some 0uy  // CSS Color 4 'none' channel renders as 0
    elif s.EndsWith("%") then
        match System.Double.TryParse(s.Substring(0, s.Length - 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, pct) -> Some (roundByte (pct / 100.0 * maxVal))
        | _ -> None
    else
        match System.Double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, v) -> Some (roundByte v)
        | _ -> None

/// Parse alpha component (0-1 float or percentage)
let private parseAlphaComponent (s: string) : byte option =
    let s = s.Trim()
    if s = "none" then Some 0uy
    elif s.EndsWith("%") then
        match System.Double.TryParse(s.Substring(0, s.Length - 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, pct) -> Some (roundByte (pct / 100.0 * 255.0))
        | _ -> None
    else
        match System.Double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, v) -> Some (roundByte (v * 255.0))
        | _ -> None

/// Convert HSL to RGB
let private hslToRgb (h: float) (s: float) (l: float) : byte * byte * byte =
    // h is 0-360, s and l are 0-100 (percentages)
    let h = h / 360.0
    let s = s / 100.0
    let l = l / 100.0

    if s = 0.0 then
        let v = roundByte (l * 255.0)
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

        (roundByte (r * 255.0), roundByte (g * 255.0), roundByte (b * 255.0))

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

    // Parse hue: <number> | <angle> (deg/grad/rad/turn), normalized to degrees.
    let parseHue (s: string) : float option = parseAngleDegrees s

    // Parse saturation/lightness (always percentage)
    let parsePercent (s: string) : float option =
        let s = s.Trim()
        let s = if s.EndsWith("%") then s.Substring(0, s.Length - 1) else s
        match System.Double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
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

/// Convert HWB (hue 0-360, whiteness/blackness 0-100) to RGB (CSS Color 4 §6.3).
let private hwbToRgb (h: float) (w: float) (b: float) : byte * byte * byte =
    let w = w / 100.0
    let b = b / 100.0
    if w + b >= 1.0 then
        let gray = w / (w + b)
        let v = roundByte (gray * 255.0)
        (v, v, v)
    else
        let h = ((h % 360.0) + 360.0) % 360.0
        let (br, bg, bb) = hslToRgb h 100.0 50.0  // pure hue at full saturation
        let f c = roundByte (((float c / 255.0) * (1.0 - w - b) + w) * 255.0)
        (f br, f bg, f bb)

/// Parse hwb() color: hwb(H W B) or hwb(H W B / A), space- or comma-separated.
let private parseHwbFunction (inner: string) : (byte * byte * byte * byte) option =
    let inner = inner.Trim()
    let parsePct (s: string) =
        let s = s.Trim()
        let s = if s.EndsWith("%") then s.Substring(0, s.Length - 1) else s
        match System.Double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, v) -> Some v
        | _ -> None
    let (colorPart, alphaPart) =
        if inner.Contains("/") then
            let parts = inner.Split([|'/'|], 2)
            (parts.[0].Trim(), Some (parts.[1].Trim()))
        else (inner, None)
    let comps = colorPart.Split([|' '; ','|], System.StringSplitOptions.RemoveEmptyEntries)
    if comps.Length >= 3 then
        match parseAngleDegrees comps.[0], parsePct comps.[1], parsePct comps.[2] with
        | Some h, Some w, Some b ->
            let (r, g, bl) = hwbToRgb h w b
            let a = match alphaPart with Some ap -> parseAlphaComponent ap |> Option.defaultValue 255uy | None -> 255uy
            Some (r, g, bl, a)
        | _ -> None
    else None

/// Linear-light sRGB channel (0-1) to gamma-encoded sRGB (0-1).
let private linearToSrgb (c: float) : float =
    let c = max 0.0 (min 1.0 (if c < 0.0 then 0.0 else c))
    if c <= 0.0031308 then 12.92 * c
    else 1.055 * (c ** (1.0 / 2.4)) - 0.055

/// OKLab (L 0-1, a, b) to sRGB bytes (CSS Color 4 §10).
let private oklabToRgb (l: float) (a: float) (b: float) : byte * byte * byte =
    let l_ = l + 0.3963377774 * a + 0.2158037573 * b
    let m_ = l - 0.1055613458 * a - 0.0638541728 * b
    let s_ = l - 0.0894841775 * a - 1.2914855480 * b
    let l3 = l_ * l_ * l_
    let m3 = m_ * m_ * m_
    let s3 = s_ * s_ * s_
    let rl =  4.0767416621 * l3 - 3.3077115913 * m3 + 0.2309699292 * s3
    let gl = -1.2684380046 * l3 + 2.6097574011 * m3 - 0.3413193965 * s3
    let bl = -0.0041960863 * l3 - 0.7034186147 * m3 + 1.7076147010 * s3
    (roundByte (linearToSrgb rl * 255.0), roundByte (linearToSrgb gl * 255.0), roundByte (linearToSrgb bl * 255.0))

/// Parse one Lab/LCH/OKLab/OKLCH component: <number> | <percentage>*pctScale | none(=0).
let private parseLabComp (s: string) (pctScale: float) : float option =
    let s = s.Trim()
    if s = "none" then Some 0.0
    elif s.EndsWith("%") then
        match System.Double.TryParse(s.Substring(0, s.Length - 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, v) -> Some (v / 100.0 * pctScale)
        | _ -> None
    else
        match System.Double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, v) -> Some v
        | _ -> None

/// Split "c1 c2 c3" or "c1 c2 c3 / a" (space- or comma-separated) into the 3 comps + optional alpha string.
let private splitColorComps (inner: string) : (string * string * string * string option) option =
    let inner = inner.Trim()
    let (colorPart, alphaPart) =
        if inner.Contains("/") then
            let parts = inner.Split([|'/'|], 2)
            (parts.[0].Trim(), Some (parts.[1].Trim()))
        else (inner, None)
    let comps = colorPart.Split([|' '; ','|], System.StringSplitOptions.RemoveEmptyEntries)
    if comps.Length >= 3 then Some (comps.[0], comps.[1], comps.[2], alphaPart) else None

let private alphaByte (alphaPart: string option) : byte =
    match alphaPart with Some ap -> parseAlphaComponent ap |> Option.defaultValue 255uy | None -> 255uy

/// oklab(L a b [/ A]) — L is 0-1 (or %), a/b ±0.4 at 100%.
let private parseOklabFunction (inner: string) : (byte * byte * byte * byte) option =
    match splitColorComps inner with
    | Some (ls, as_, bs, alphaPart) ->
        match parseLabComp ls 1.0, parseLabComp as_ 0.4, parseLabComp bs 0.4 with
        | Some l, Some a, Some b ->
            let (r, g, bl) = oklabToRgb l a b
            Some (r, g, bl, alphaByte alphaPart)
        | _ -> None
    | None -> None

/// oklch(L C H [/ A]) — polar form of oklab; C is 0-0.4 (100%=0.4), H is an angle.
let private parseOklchFunction (inner: string) : (byte * byte * byte * byte) option =
    match splitColorComps inner with
    | Some (ls, cs, hs, alphaPart) ->
        match parseLabComp ls 1.0, parseLabComp cs 0.4, parseAngleDegrees hs with
        | Some l, Some c, Some h ->
            let hr = h * System.Math.PI / 180.0
            let (r, g, bl) = oklabToRgb l (c * cos hr) (c * sin hr)
            Some (r, g, bl, alphaByte alphaPart)
        | _ -> None
    | None -> None

/// CIE Lab (D50; L 0-100, a/b) to sRGB bytes (CSS Color 4 §9).
let private labToRgb (l: float) (aa: float) (bb: float) : byte * byte * byte =
    let kappa = 24389.0 / 27.0
    let eps = 216.0 / 24389.0
    let fy = (l + 16.0) / 116.0
    let fx = aa / 500.0 + fy
    let fz = fy - bb / 200.0
    let fx3 = fx * fx * fx
    let fz3 = fz * fz * fz
    let xr = if fx3 > eps then fx3 else (116.0 * fx - 16.0) / kappa
    let yr = if l > kappa * eps then fy * fy * fy else l / kappa
    let zr = if fz3 > eps then fz3 else (116.0 * fz - 16.0) / kappa
    // Scale by the D50 white point.
    let x = xr * 0.96422
    let y = yr
    let z = zr * 0.82521
    // Bradford chromatic adaptation D50 -> D65.
    let xd =  0.9554734527042182 * x   - 0.023098536874261423 * y + 0.0632593086610217 * z
    let yd = -0.028369706963208136 * x + 1.0099954580058226 * y   + 0.021041398966943008 * z
    let zd =  0.012314001688319899 * x - 0.020507696433477912 * y + 1.3303659366080753 * z
    // XYZ (D65) -> linear sRGB.
    let rl =  3.2409699419045226 * xd - 1.537383177570094 * yd  - 0.4986107602930034 * zd
    let gl = -0.9692436362808796 * xd + 1.8759675015077202 * yd + 0.04155505740717559 * zd
    let bl =  0.05563007969699366 * xd - 0.20397695888897652 * yd + 1.0569715142428786 * zd
    (roundByte (linearToSrgb rl * 255.0), roundByte (linearToSrgb gl * 255.0), roundByte (linearToSrgb bl * 255.0))

/// lab(L a b [/ A]) — L 0-100 (100%), a/b ±125 (100%).
let private parseLabFunction (inner: string) : (byte * byte * byte * byte) option =
    match splitColorComps inner with
    | Some (ls, as_, bs, alphaPart) ->
        match parseLabComp ls 100.0, parseLabComp as_ 125.0, parseLabComp bs 125.0 with
        | Some l, Some a, Some b -> let (r, g, bl) = labToRgb l a b in Some (r, g, bl, alphaByte alphaPart)
        | _ -> None
    | None -> None

/// lch(L C H [/ A]) — polar form of lab; C is 0-150 (100%), H is an angle.
let private parseLchFunction (inner: string) : (byte * byte * byte * byte) option =
    match splitColorComps inner with
    | Some (ls, cs, hs, alphaPart) ->
        match parseLabComp ls 100.0, parseLabComp cs 150.0, parseAngleDegrees hs with
        | Some l, Some c, Some h ->
            let hr = h * System.Math.PI / 180.0
            let (r, g, bl) = labToRgb l (c * cos hr) (c * sin hr)
            Some (r, g, bl, alphaByte alphaPart)
        | _ -> None
    | None -> None

/// Gamma-encoded sRGB channel (0-1) to linear-light (inverse of linearToSrgb).
let private srgbToLinear (c: float) : float =
    if c <= 0.04045 then c / 12.92 else ((c + 0.055) / 1.055) ** 2.4

/// XYZ (D65) to sRGB bytes.
let private xyzToRgb (x: float) (y: float) (z: float) : byte * byte * byte =
    let rl =  3.2409699419045226 * x - 1.537383177570094 * y  - 0.4986107602930034 * z
    let gl = -0.9692436362808796 * x + 1.8759675015077202 * y + 0.04155505740717559 * z
    let bl =  0.05563007969699366 * x - 0.20397695888897652 * y + 1.0569715142428786 * z
    (roundByte (linearToSrgb rl * 255.0), roundByte (linearToSrgb gl * 255.0), roundByte (linearToSrgb bl * 255.0))

/// color(<space> c1 c2 c3 [/ A]) for the common predefined spaces (CSS Color 4 §12).
let private parseColorFunction (inner: string) : (byte * byte * byte * byte) option =
    let inner = inner.Trim()
    let (colorPart, alphaPart) =
        if inner.Contains("/") then
            let parts = inner.Split([|'/'|], 2)
            (parts.[0].Trim(), Some (parts.[1].Trim()))
        else (inner, None)
    let toks = colorPart.Split([|' '; ','|], System.StringSplitOptions.RemoveEmptyEntries)
    if toks.Length >= 4 then
        match parseLabComp toks.[1] 1.0, parseLabComp toks.[2] 1.0, parseLabComp toks.[3] 1.0 with
        | Some c1, Some c2, Some c3 ->
            let rgb =
                match toks.[0] with
                | "srgb" -> Some (roundByte (c1 * 255.0), roundByte (c2 * 255.0), roundByte (c3 * 255.0))
                | "srgb-linear" -> Some (roundByte (linearToSrgb c1 * 255.0), roundByte (linearToSrgb c2 * 255.0), roundByte (linearToSrgb c3 * 255.0))
                | "xyz" | "xyz-d65" -> Some (xyzToRgb c1 c2 c3)
                | "display-p3" ->
                    // P3 uses the sRGB transfer function; decode then P3->XYZ(D65)->sRGB.
                    let r = srgbToLinear c1
                    let g = srgbToLinear c2
                    let b = srgbToLinear c3
                    let x = 0.4865709486482162 * r + 0.26566769316909306 * g + 0.19821728523436247 * b
                    let y = 0.2289745640697488 * r + 0.6917385218365064 * g + 0.079286914093745 * b
                    let z = 0.04511338185890264 * g + 1.043944368900976 * b
                    Some (xyzToRgb x y z)
                | _ -> None
            match rgb with
            | Some (r, g, b) -> Some (r, g, b, alphaByte alphaPart)
            | None -> None
        | _ -> None
    else None

/// Split a string on commas at paren depth 0.
let private splitColorMixCommas (s: string) : string list =
    let parts = ResizeArray<string>()
    let sb = System.Text.StringBuilder()
    let mutable depth = 0
    for ch in s do
        match ch with
        | '(' -> depth <- depth + 1; sb.Append(ch) |> ignore
        | ')' -> depth <- depth - 1; sb.Append(ch) |> ignore
        | ',' when depth = 0 -> parts.Add(sb.ToString().Trim()); sb.Clear() |> ignore
        | _ -> sb.Append(ch) |> ignore
    if sb.Length > 0 then parts.Add(sb.ToString().Trim())
    List.ofSeq parts

/// Split "<color> [<percentage>]" into the color string and an optional 0-1 weight.
let private splitColorWeight (part: string) : string * float option =
    let part = part.Trim()
    let mutable depth = 0
    let mutable splitAt = -1
    for i in 0 .. part.Length - 1 do
        match part.[i] with
        | '(' -> depth <- depth + 1
        | ')' -> depth <- depth - 1
        | ' ' when depth = 0 -> splitAt <- i
        | _ -> ()
    if splitAt > 0 && part.EndsWith("%") then
        let pctStr = part.Substring(splitAt + 1).Trim().TrimEnd('%')
        match System.Double.TryParse(pctStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, v) -> (part.Substring(0, splitAt).Trim(), Some (v / 100.0))
        | _ -> (part, None)
    else (part, None)

/// color-mix(in <space>, color1 [p1%], color2 [p2%]). NOTE: mixing is done in sRGB with
/// premultiplied alpha regardless of the requested interpolation space (an approximation;
/// exact for `in srgb`). `parseColor` is passed in to avoid a definition-order cycle.
let private parseColorMixWith (parseColor: string -> (byte * byte * byte * byte) option) (inner: string) : (byte * byte * byte * byte) option =
    let parts = splitColorMixCommas inner
    // parts.[0] is the "in <space>" method (ignored beyond requiring it); then two colors.
    if parts.Length >= 3 then
        let (c1s, p1) = splitColorWeight parts.[1]
        let (c2s, p2) = splitColorWeight parts.[2]
        match parseColor c1s, parseColor c2s with
        | Some (r1, g1, b1, a1), Some (r2, g2, b2, a2) ->
            let (w1, w2) =
                match p1, p2 with
                | Some x, Some y -> if x + y = 0.0 then (0.5, 0.5) else (x / (x + y), y / (x + y))
                | Some x, None -> (x, 1.0 - x)
                | None, Some y -> (1.0 - y, y)
                | None, None -> (0.5, 0.5)
            let af1 = float a1 / 255.0 * w1
            let af2 = float a2 / 255.0 * w2
            let ao = af1 + af2
            let mix c1 c2 = if ao > 0.0 then roundByte ((float c1 * af1 + float c2 * af2) / ao) else 0uy
            Some (mix r1 r2, mix g1 g2, mix b1 b2, roundByte (ao * 255.0))
        | _ -> None
    else None

/// Parse a color from string (hex, named, rgb/rgba, hsl/hsla, hwb, oklab/oklch, lab/lch, color(), color-mix())
let rec parseColorValue (s: string) : (byte * byte * byte * byte) option =
    let s = s.Trim().ToLowerInvariant()
    // A '#' that is not all hex digits is an invalid color, not an exception (svelte.dev's gradient
    // stops reached Convert.ToByte with one and the whole page failed to render).
    if s.StartsWith("#") && not (s.Substring(1) |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) then None
    elif s.StartsWith("#") then
        let hex = s.Substring(1)
        match hex.Length with
        | 3 ->
            Some (System.Convert.ToByte(string hex.[0] + string hex.[0], 16),
                  System.Convert.ToByte(string hex.[1] + string hex.[1], 16),
                  System.Convert.ToByte(string hex.[2] + string hex.[2], 16),
                  255uy)
        | 4 ->
            // #RGBA shorthand: each nibble doubled, including alpha (e.g. #0000 = transparent).
            Some (System.Convert.ToByte(string hex.[0] + string hex.[0], 16),
                  System.Convert.ToByte(string hex.[1] + string hex.[1], 16),
                  System.Convert.ToByte(string hex.[2] + string hex.[2], 16),
                  System.Convert.ToByte(string hex.[3] + string hex.[3], 16))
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
    elif s.StartsWith("hwb(") && s.EndsWith(")") then
        parseHwbFunction (s.Substring(4, s.Length - 5))
    elif s.StartsWith("oklab(") && s.EndsWith(")") then
        parseOklabFunction (s.Substring(6, s.Length - 7))
    elif s.StartsWith("oklch(") && s.EndsWith(")") then
        parseOklchFunction (s.Substring(6, s.Length - 7))
    elif s.StartsWith("lab(") && s.EndsWith(")") then
        parseLabFunction (s.Substring(4, s.Length - 5))
    elif s.StartsWith("lch(") && s.EndsWith(")") then
        parseLchFunction (s.Substring(4, s.Length - 5))
    elif s.StartsWith("color(") && s.EndsWith(")") then
        parseColorFunction (s.Substring(6, s.Length - 7))
    elif s.StartsWith("color-mix(") && s.EndsWith(")") then
        parseColorMixWith parseColorValue (s.Substring(10, s.Length - 11))
    else
        Map.tryFind s namedColors

/// Parse linear-gradient direction, stripping CSS Images 4 `in <colorspace> [<hue> hue]` interpolation method.
let private stripColorInterpolation (s: string) : string * bool =
    let lower = s.Trim().ToLowerInvariant()
    if lower.StartsWith("in ") then
        let words = lower.Split([| ' '; '\t' |], System.StringSplitOptions.RemoveEmptyEntries) |> Array.toList
        let rem =
            match words with
            | "in" :: _ :: hDir :: "hue" :: tail
                when hDir = "shorter" || hDir = "longer" || hDir = "increasing" || hDir = "decreasing" -> tail
            | "in" :: _ :: tail -> tail
            | _ -> []
        (String.concat " " rem, true)
    else
        let sp = lower.IndexOf(" in ")
        let tab = lower.IndexOf("\tin ")
        let idx =
            match sp >= 0, tab >= 0 with
            | true, true -> min sp tab
            | true, false -> sp
            | false, true -> tab
            | false, false -> -1
        if idx >= 0 then (lower.Substring(0, idx).Trim(), true)
        else (lower, false)

let rec private evalLinearCalcStop (expr: CalcExpr) : (float * float) option =
    let pxPerUnit (unit: string) =
        match unit.ToLowerInvariant() with
        | "px" -> Some 1.0
        | "rem" | "em" -> Some 16.0
        | _ -> None
    match expr with
    | CalcLength (v, "%") -> Some (v / 100.0, 0.0)
    | CalcLength (v, unit) -> pxPerUnit unit |> Option.map (fun k -> (0.0, v * k))
    | CalcNum 0.0 -> Some (0.0, 0.0)
    | CalcAdd (a, b) ->
        match evalLinearCalcStop a, evalLinearCalcStop b with
        | Some (pa, lena), Some (pb, lenb) -> Some (pa + pb, lena + lenb)
        | _ -> None
    | CalcSub (a, b) ->
        match evalLinearCalcStop a, evalLinearCalcStop b with
        | Some (pa, lena), Some (pb, lenb) -> Some (pa - pb, lena - lenb)
        | _ -> None
    | CalcMul (a, CalcNum s) | CalcMul (CalcNum s, a) ->
        evalLinearCalcStop a |> Option.map (fun (p, l) -> (p * s, l * s))
    | CalcDiv (a, CalcNum s) when s <> 0.0 ->
        evalLinearCalcStop a |> Option.map (fun (p, l) -> (p / s, l / s))
    | _ -> None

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
            let digitStart = pos
            // Parse digits and decimal
            while pos < len && (System.Char.IsDigit(inner.[pos]) || inner.[pos] = '.') do
                pos <- pos + 1
            if pos = digitStart then
                pos <- start
                None
            else
                let numStr = inner.Substring(start, pos - start)
                // Parse unit
                let unitStart = pos
                while pos < len && System.Char.IsLetter(inner.[pos]) || (pos < len && inner.[pos] = '%') do
                    pos <- pos + 1
                let unit = if pos > unitStart then inner.Substring(unitStart, pos - unitStart) else ""
                match System.Double.TryParse(numStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
                | (true, num) -> Some (num, unit)
                | _ -> None

    let tryParseIdent () : string option =
        skipWhitespace ()
        if pos >= len || not (System.Char.IsLetter(inner.[pos])) then None
        else
            let start = pos
            while pos < len && (System.Char.IsLetterOrDigit(inner.[pos]) || inner.[pos] = '-') do
                pos <- pos + 1
            Some (inner.Substring(start, pos - start).ToLowerInvariant())

    let numericConstant = function
        | "pi" -> Some System.Math.PI
        | "e" -> Some System.Math.E
        | "infinity" -> Some System.Double.PositiveInfinity
        | "nan" -> Some System.Double.NaN
        | _ -> None

    let parseSignedNumericConstant () =
        let savedPos = pos
        if pos < len && (inner.[pos] = '-' || inner.[pos] = '+') then
            let sign = if inner.[pos] = '-' then -1.0 else 1.0
            pos <- pos + 1
            match tryParseIdent () with
            | Some name ->
                match numericConstant name with
                | Some value -> Some (CalcNum (sign * value))
                | None -> pos <- savedPos; None
            | None ->
                pos <- savedPos
                None
        else
            None

    let tryParseRoundStrategy () =
        let savedPos = pos
        match tryParseIdent () with
        | Some "nearest" ->
            skipWhitespace ()
            if pos < len && inner.[pos] = ',' then
                pos <- pos + 1
                Some RoundNearest
            else
                pos <- savedPos
                None
        | Some "up" ->
            skipWhitespace ()
            if pos < len && inner.[pos] = ',' then
                pos <- pos + 1
                Some RoundUp
            else
                pos <- savedPos
                None
        | Some "down" ->
            skipWhitespace ()
            if pos < len && inner.[pos] = ',' then
                pos <- pos + 1
                Some RoundDown
            else
                pos <- savedPos
                None
        | Some "to-zero" ->
            skipWhitespace ()
            if pos < len && inner.[pos] = ',' then
                pos <- pos + 1
                Some RoundToZero
            else
                pos <- savedPos
                None
        | _ ->
            pos <- savedPos
            None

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

    and parseRoundFunction closeParen =
        let strategy = tryParseRoundStrategy () |> Option.defaultValue RoundNearest
        match parseExpr () with
        | None -> None
        | Some value ->
            skipWhitespace ()
            let step =
                if pos < len && inner.[pos] = ',' then
                    pos <- pos + 1
                    parseExpr ()
                else
                    None
            if closeParen () then Some (CalcRound (strategy, value, step)) else None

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
                    let closeParen () =
                        skipWhitespace ()
                        if pos < len && inner.[pos] = ')' then
                            pos <- pos + 1
                            true
                        else
                            false
                    match funcName with
                    | "min" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length >= 1 then Some (CalcMin args) else None
                    | "max" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length >= 1 then Some (CalcMax args) else None
                    | "clamp" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 3 then Some (CalcClamp (args.[0], args.[1], args.[2])) else None
                    | "calc" ->
                        let result = parseExpr ()
                        if closeParen () then result else None
                    | "abs" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 1 then Some (CalcUnary (CalcAbs, args.[0])) else None
                    | "sign" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 1 then Some (CalcUnary (CalcSign, args.[0])) else None
                    | "sin" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 1 then Some (CalcUnary (CalcSin, args.[0])) else None
                    | "cos" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 1 then Some (CalcUnary (CalcCos, args.[0])) else None
                    | "tan" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 1 then Some (CalcUnary (CalcTan, args.[0])) else None
                    | "asin" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 1 then Some (CalcUnary (CalcAsin, args.[0])) else None
                    | "acos" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 1 then Some (CalcUnary (CalcAcos, args.[0])) else None
                    | "atan" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 1 then Some (CalcUnary (CalcAtan, args.[0])) else None
                    | "atan2" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 2 then Some (CalcBinary (CalcAtan2, args.[0], args.[1])) else None
                    | "sqrt" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 1 then Some (CalcUnary (CalcSqrt, args.[0])) else None
                    | "exp" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 1 then Some (CalcUnary (CalcExp, args.[0])) else None
                    | "log" ->
                        let args = parseArgList ()
                        if closeParen () then
                            match args with
                            | [arg] -> Some (CalcUnary (CalcLog, arg))
                            | [value; base'] -> Some (CalcBinary (CalcLogBase, value, base'))
                            | _ -> None
                        else None
                    | "pow" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 2 then Some (CalcBinary (CalcPow, args.[0], args.[1])) else None
                    | "mod" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 2 then Some (CalcBinary (CalcMod, args.[0], args.[1])) else None
                    | "rem" ->
                        let args = parseArgList ()
                        if closeParen () && args.Length = 2 then Some (CalcBinary (CalcRem, args.[0], args.[1])) else None
                    | "hypot" ->
                        let args = parseArgList ()
                        if closeParen () && not args.IsEmpty then Some (CalcVariadic (CalcHypot, args)) else None
                    | "round" ->
                        parseRoundFunction closeParen
                    | _ ->
                        // Unknown function, rollback
                        pos <- savedPos
                        None
                else
                    // Not a function call — maybe a numeric constant (CSS Values 4 §10.4).
                    match numericConstant funcName with
                    | Some value -> Some (CalcNum value)
                    | None -> pos <- savedPos; None
            | None ->
                pos <- savedPos
                None
        else
            match parseSignedNumericConstant () with
            | Some expr -> Some expr
            | None ->
                match parseNumber () with
                | Some (num, "") -> Some (CalcNum num)
                | Some (num, unit) -> Some (CalcLength (num, unit))
                | None -> None

    match parseExpr () with
    | Some expr ->
        skipWhitespace ()
        if pos = len then Some expr else None
    | None -> None

let parseGradientDirection (s: string) : float =
    match fst (stripColorInterpolation s) with
    | "to top" -> 0.0
    | "to right" -> 90.0
    | "to bottom" -> 180.0
    | "to left" -> 270.0
    | "to top right" | "to right top" -> 45.0
    | "to bottom right" | "to right bottom" -> 135.0
    | "to bottom left" | "to left bottom" -> 225.0
    | "to top left" | "to left top" -> 315.0
    | angle ->
        // <angle> in any unit (deg/grad/rad/turn); default to bottom (180deg) if not an angle.
        match parseAngleDegrees angle with
        | Some v -> v
        | None -> 180.0

/// Split a string on commas at paren depth 0 (so commas inside rgb() etc. are preserved)
let private splitTopLevelCommas (s: string) =
    let parts = ResizeArray<string>()
    let mutable depth = 0
    let mutable start = 0
    let mutable i = 0
    while i < s.Length do
        match s.[i] with
        | '(' -> depth <- depth + 1
        | ')' -> depth <- max 0 (depth - 1)
        | ',' when depth = 0 ->
            parts.Add(s.Substring(start, i - start).Trim())
            start <- i + 1
        | _ -> ()
        i <- i + 1
    parts.Add(s.Substring(start).Trim())
    parts |> Seq.toArray

/// Split a string on whitespace at paren depth 0 (preserving spaces inside calc(...) etc.)
let private splitTopLevelWhitespace (s: string) =
    let parts = ResizeArray<string>()
    let mutable depth = 0
    let mutable start = -1
    for i = 0 to s.Length - 1 do
        let c = s.[i]
        if c = '(' then
            if start < 0 then start <- i
            depth <- depth + 1
        elif c = ')' then
            if start < 0 then start <- i
            depth <- max 0 (depth - 1)
        elif depth = 0 && (c = ' ' || c = '\t') then
            if start >= 0 then
                parts.Add(s.Substring(start, i - start))
                start <- -1
        else
            if start < 0 then start <- i
    if start >= 0 then
        parts.Add(s.Substring(start))
    parts |> Seq.toArray

/// Split a single gradient color-stop into (colorString, positionString).
/// Handles functional colors like "rgb(17, 16, 11)" and functional positions like "red calc(100% - 20px)"
/// by splitting at the first top-level whitespace (paren depth 0).
let private splitStopColorPos (part: string) : string * string =
    let part = part.Trim()
    if part.Length = 0 then ("", "")
    else
        let mutable depth = 0
        let mutable i = 0
        let mutable splitAt = -1
        while i < part.Length && splitAt < 0 do
            let c = part.[i]
            if c = '(' then depth <- depth + 1
            elif c = ')' then depth <- max 0 (depth - 1)
            elif depth = 0 && (c = ' ' || c = '\t') then splitAt <- i
            i <- i + 1
        if splitAt < 0 then (part, "")
        else (part.Substring(0, splitAt).Trim(), part.Substring(splitAt + 1).Trim())

/// Parse gradient color stops from content string
let private lengthTokenToPx (tok: string) : float option =
    let t = tok.Trim().ToLowerInvariant()
    let tryNum (unit: string) (perUnit: float) =
        match System.Double.TryParse(t.Substring(0, t.Length - unit.Length), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, v) -> Some (v * perUnit)
        | _ -> None
    if t.EndsWith("rem") then tryNum "rem" 16.0
    elif t.EndsWith("em") then tryNum "em" 16.0
    elif t.EndsWith("px") then tryNum "px" 1.0
    else None

let private percentTokenToFraction (tok: string) : float option =
    let t = tok.Trim()
    if t.EndsWith("%") then
        match System.Double.TryParse(t.TrimEnd('%').Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, v) -> Some (v / 100.0)
        | _ -> None
    else None

let parseGradientStops (content: string) : GradientStop list =
    let parts = splitTopLevelCommas content
    let stops = ResizeArray<GradientStop>()
    for part in parts do
        let trimmed = part.Trim()
        let (colorStr, posStr) = splitStopColorPos part
        if colorStr.Length > 0 then
            match parseColorValue colorStr with
            | Some (r, g, b, a) ->
                let color = (r, g, b, a)
                // posStr may carry one or two position tokens. Two is the
                // double-position shorthand ("red 10% 30%" ≡ "red 10%, red 30%").
                // A token is a percentage (→ Position fraction), a length
                // (px/em/rem → PositionPx, resolved at paint), or a linear calc(a% ± b px/rem/em).
                let posTokens = splitTopLevelWhitespace posStr
                if posTokens.Length = 0 then
                    stops.Add({ Color = color; Position = None; PositionPx = None; InterpolationHint = None })
                else
                    for tok in posTokens do
                        let t = tok.Trim()
                        let tl = t.ToLowerInvariant()
                        let isAngle = tl.EndsWith("deg") || tl.EndsWith("grad") || tl.EndsWith("rad") || tl.EndsWith("turn")
                        let stop =
                            match percentTokenToFraction t with
                            | Some f -> { Color = color; Position = Some f; PositionPx = None; InterpolationHint = None }
                            | None ->
                                if isAngle then
                                    // Conic-gradient angular stop: a fraction of a full 360° turn.
                                    match parseAngleDegrees t with
                                    | Some d -> { Color = color; Position = Some (d / 360.0); PositionPx = None; InterpolationHint = None }
                                    | None -> { Color = color; Position = None; PositionPx = None; InterpolationHint = None }
                                elif tl.StartsWith("calc(") && tl.EndsWith(")") then
                                    match parseMathExpr (t.Substring(5, t.Length - 6)) |> Option.bind evalLinearCalcStop with
                                    | Some (pctFrac, pxOffset) ->
                                        let posPx = if pxOffset = 0.0 then None else Some pxOffset
                                        { Color = color; Position = Some pctFrac; PositionPx = posPx; InterpolationHint = None }
                                    | None -> { Color = color; Position = None; PositionPx = None; InterpolationHint = None }
                                else
                                    match lengthTokenToPx t with
                                    | Some px -> { Color = color; Position = None; PositionPx = Some px; InterpolationHint = None }
                                    | None -> { Color = color; Position = None; PositionPx = None; InterpolationHint = None }
                        stops.Add(stop)
            | None ->
                match percentTokenToFraction trimmed with
                | Some hint when stops.Count > 0 ->
                    let prev = stops.[stops.Count - 1]
                    stops.[stops.Count - 1] <- { prev with InterpolationHint = Some hint }
                | _ -> ()
    stops |> Seq.toList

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
        // Check if first part is a direction (and/or color interpolation method) or a color
        let (dirStr, hasInterp) = stripColorInterpolation first
        let looksLikeAngle =
            dirStr.EndsWith("deg") || dirStr.EndsWith("grad")
            || dirStr.EndsWith("rad") || dirStr.EndsWith("turn")
        let (angle, colorParts) =
            if dirStr.StartsWith("to ") || looksLikeAngle || (hasInterp && (dirStr = "" || parseAngleDegrees dirStr |> Option.isSome)) then
                (parseGradientDirection first, rest)
            else
                (180.0, parts)  // default direction is "to bottom" = 180deg
        let stops = parseGradientStops (String.concat ", " colorParts)
        if stops.Length >= 2 then
            Some (LinearGradientValue (angle, stops, repeating))
        else None

/// Convert a CSS length token (px/rem/em) to px. rem/em use a 16px base.
/// Map a single position keyword to a percentage (x: left/center/right, y: top/center/bottom).
let private positionKeywordPct (kw: string) : float option =
    match kw.Trim().ToLowerInvariant() with
    | "left" | "top" -> Some 0.0
    | "center" -> Some 50.0
    | "right" | "bottom" -> Some 100.0
    | s when s.EndsWith("%") ->
        match System.Double.TryParse(s.Substring(0, s.Length - 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
        | (true, v) -> Some v
        | _ -> None
    | _ -> None

/// Parse a radial-gradient() or repeating-radial-gradient() value.
/// Format: radial-gradient([<shape>|<size>|at <position>]?, color-stop1, color-stop2, ...)
let parseRadialGradient (s: string) (repeating: bool) : GradientValue option =
    let prefix = if repeating then "repeating-radial-gradient(" else "radial-gradient("
    let inner = s.Substring(prefix.Length, s.Length - prefix.Length - 1).Trim()
    let parts = splitTopLevelCommas inner |> Array.toList
    // The first part is the config (shape/size/position) only if it has no parseable color.
    let (configPart, stopParts) =
        match parts with
        | first :: rest ->
            let firstWord = (first.Split(' ') |> Array.filter (fun w -> w.Length > 0) |> Array.tryHead) |> Option.defaultValue ""
            match parseColorValue firstWord with
            | Some _ -> ("", parts)        // first part is a color stop, no config
            | None -> (first, rest)
        | [] -> ("", parts)

    // Defaults
    let mutable isCircle = false
    let mutable atX = 50.0
    let mutable atY = 50.0
    let mutable sizeKeyword = "farthest-corner"
    let mutable explicitRadiusPx : float option = None

    if configPart.Length > 0 then
        let cfg = configPart.Trim()
        // Split off the "at <position>" clause if present.
        let (shapeSize, posStr) =
            let idx = cfg.ToLowerInvariant().IndexOf(" at ")
            if cfg.ToLowerInvariant().StartsWith("at ") then ("", cfg.Substring(3))
            elif idx >= 0 then (cfg.Substring(0, idx), cfg.Substring(idx + 4))
            else (cfg, "")
        // Shape / size keywords / explicit length radius
        for tok in shapeSize.Split(' ') |> Array.filter (fun w -> w.Length > 0) do
            match tok.ToLowerInvariant() with
            | "circle" -> isCircle <- true
            | "ellipse" -> ()
            | "closest-side" | "closest-corner" | "farthest-side" | "farthest-corner" ->
                sizeKeyword <- tok.ToLowerInvariant()
            | _ ->
                match lengthTokenToPx tok with
                | Some px -> explicitRadiusPx <- Some px
                | None -> ()
        // Position
        if posStr.Length > 0 then
            let posTokens = posStr.Split(' ') |> Array.filter (fun w -> w.Length > 0)
            let mutable hasX = false
            let mutable hasY = false
            let mutable firstOther : float option = None
            let mutable secondOther : float option = None
            for tok in posTokens do
                let tl = tok.ToLowerInvariant()
                if tl = "left" then atX <- 0.0; hasX <- true
                elif tl = "right" then atX <- 100.0; hasX <- true
                elif tl = "top" then atY <- 0.0; hasY <- true
                elif tl = "bottom" then atY <- 100.0; hasY <- true
                else
                    match positionKeywordPct tok with
                    | Some v ->
                        if firstOther.IsNone then firstOther <- Some v
                        elif secondOther.IsNone then secondOther <- Some v
                    | None -> ()
            let assignAxis v =
                if not hasX then atX <- v; hasX <- true
                elif not hasY then atY <- v; hasY <- true
            firstOther |> Option.iter assignAxis
            secondOther |> Option.iter assignAxis

    // Parse color stops. A stop may carry a length position (e.g. "transparent 34rem")
    // which percentage-based parseGradientStops drops; recover it as an explicit radius.
    let stops = parseGradientStops (String.concat ", " stopParts)
    let stopLengthPx (part: string) = lengthTokenToPx (snd (splitStopColorPos part))
    let lengthStopPxs = stopParts |> List.choose stopLengthPx
    let radiusPx =
        match explicitRadiusPx with
        | Some _ -> explicitRadiusPx
        | None -> match lengthStopPxs with [] -> None | xs -> Some (List.max xs)

    // When a length stop defines the extent, re-map stops with length positions to
    // fractions of that radius so the gradient renders over [0, radiusPx].
    let stops =
        match radiusPx, explicitRadiusPx with
        | Some r, None when r > 0.0 ->
            let stopArr = List.toArray stops
            stopParts
            |> List.mapi (fun i part ->
                let basePos = if i < stopArr.Length then stopArr.[i].Position else None
                let pos =
                    match stopLengthPx part with
                    | Some px -> Some (px / r)
                    | None -> basePos
                let color = if i < stopArr.Length then stopArr.[i].Color else (0uy,0uy,0uy,0uy)
                let hint = if i < stopArr.Length then stopArr.[i].InterpolationHint else None
                { Color = color; Position = pos; PositionPx = None; InterpolationHint = hint })
        | _ -> stops

    if stops.Length >= 2 then
        Some (RadialGradientValue (isCircle, atX, atY, sizeKeyword, radiusPx, stops, repeating))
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
            let firstPart = parts.[0].Trim().ToLowerInvariant()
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
            match parseAngleDegrees angleStr with
            | Some v -> fromAngle <- v
            | None -> ()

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
                    match System.Double.TryParse(xStr.Replace("%", ""), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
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
                    match System.Double.TryParse(yStr.Replace("%", ""), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture) with
                    | (true, v) -> atY <- v
                    | _ -> ()
                | _ -> ()

    let stops = parseGradientStops stopsPart
    if stops.Length >= 2 then
        Some (ConicGradientValue (fromAngle, atX, atY, stops, repeating))
    else None

/// Parse a calc() expression
/// Supports: calc(100% - 20px), calc(50% + 10px), calc(2 * 10px), etc.
let parseCalc (s: string) : CalcExpr option =
    // Remove "calc(" prefix and ")" suffix
    let inner = s.Substring(5, s.Length - 6).Trim()
    parseMathExpr inner

/// Parse a min() expression
/// Supports: min(10px, 50%, 100vw)
let parseMin (s: string) : CalcExpr option =
    parseMathExpr (s.Trim())

/// Parse a max() expression
/// Supports: max(10px, 50%, 100vw)
let parseMax (s: string) : CalcExpr option =
    parseMathExpr (s.Trim())

/// Parse a clamp() expression
/// Supports: clamp(10px, 50%, 100px)
let parseClamp (s: string) : CalcExpr option =
    parseMathExpr (s.Trim())

let private isMathFunctionValue (sLower: string) =
    sLower.StartsWith("calc(")
    || sLower.StartsWith("min(")
    || sLower.StartsWith("max(")
    || sLower.StartsWith("clamp(")
    || sLower.StartsWith("abs(")
    || sLower.StartsWith("sign(")
    || sLower.StartsWith("sin(")
    || sLower.StartsWith("cos(")
    || sLower.StartsWith("tan(")
    || sLower.StartsWith("asin(")
    || sLower.StartsWith("acos(")
    || sLower.StartsWith("atan(")
    || sLower.StartsWith("atan2(")
    || sLower.StartsWith("sqrt(")
    || sLower.StartsWith("exp(")
    || sLower.StartsWith("log(")
    || sLower.StartsWith("pow(")
    || sLower.StartsWith("mod(")
    || sLower.StartsWith("rem(")
    || sLower.StartsWith("hypot(")
    || sLower.StartsWith("round(")

let private simpleCalcOperandFromComponent value =
    match value with
    | CvNumber (n, _) -> Some (CalcNum n)
    | CvDimension (n, _, unit) -> Some (CalcLength (n, unit))
    | CvPercentage (n, _) -> Some (CalcLength (n, "%"))
    | CvIdent name ->
        match name.ToLowerInvariant() with
        | "pi" -> Some (CalcNum System.Math.PI)
        | "e" -> Some (CalcNum System.Math.E)
        | "infinity" -> Some (CalcNum System.Double.PositiveInfinity)
        | "nan" -> Some (CalcNum System.Double.NaN)
        | _ -> None
    | _ -> None

let private tryParseSimpleCalcComponents (name: string) (args: ComponentValue list) =
    if name.ToLowerInvariant() <> "calc" then
        None
    else
        let mutable first = CvWhitespace
        let mutable second = CvWhitespace
        let mutable third = CvWhitespace
        let mutable count = 0
        let mutable rest = args
        let mutable scanning = true
        while scanning do
            match rest with
            | [] ->
                scanning <- false
            | value :: tail ->
                rest <- tail
                match value with
                | CvWhitespace -> ()
                | _ ->
                    count <- count + 1
                    if count = 1 then first <- value
                    elif count = 2 then second <- value
                    elif count = 3 then third <- value
        if count = 1 then
            simpleCalcOperandFromComponent first
        elif count = 2 then
            match first with
            | CvDelim "-" ->
                match simpleCalcOperandFromComponent second with
                | Some (CalcNum n) -> Some (CalcNum (-n))
                | Some (CalcLength (n, unit)) -> Some (CalcLength (-n, unit))
                | Some expr -> Some (CalcMul (CalcNum -1.0, expr))
                | None -> None
            | _ ->
                None
        elif count = 3 then
            match simpleCalcOperandFromComponent first, simpleCalcOperandFromComponent third with
            | Some left, Some right ->
                match second with
                | CvDelim "+" -> Some (CalcAdd (left, right))
                | CvDelim "-" -> Some (CalcSub (left, right))
                | CvDelim "*" -> Some (CalcMul (left, right))
                | CvDelim "/" -> Some (CalcDiv (left, right))
                | _ -> None
            | _ ->
                None
        else
            None

let rec private parseMathFunctionComponents (name: string) (args: ComponentValue list) : CalcExpr option =
    let normalizedName = name.ToLowerInvariant()
    let isMathName name =
        name = "calc" || name = "min" || name = "max" || name = "clamp"
        || name = "abs" || name = "sign" || name = "sin" || name = "cos"
        || name = "tan" || name = "asin" || name = "acos" || name = "atan"
        || name = "atan2" || name = "sqrt" || name = "exp" || name = "log"
        || name = "pow" || name = "mod" || name = "rem" || name = "hypot"
        || name = "round"
    match tryParseSimpleCalcComponents name args with
    | Some expr -> Some expr
    | None ->
      if not (isMathName normalizedName) then
        None
      else
        let tokens =
            args
            |> List.filter (function CvWhitespace -> false | _ -> true)
            |> List.toArray
        let mutable pos = 0
        let len = tokens.Length
        let peekComponent () =
            if pos < len then Some tokens.[pos] else None
        let consumeComponent () =
            let value = tokens.[pos]
            pos <- pos + 1
            value
        let numericConstant = function
            | "pi" -> Some System.Math.PI
            | "e" -> Some System.Math.E
            | "infinity" -> Some System.Double.PositiveInfinity
            | "nan" -> Some System.Double.NaN
            | _ -> None
        let negateCalc expr =
            match expr with
            | CalcNum n -> CalcNum (-n)
            | CalcLength (n, unit) -> CalcLength (-n, unit)
            | other -> CalcMul (CalcNum -1.0, other)
        let rec parseExpr () : CalcExpr option =
            match parseTerm () with
            | None -> None
            | Some left ->
                let rec loop acc =
                    match peekComponent () with
                    | Some (CvDelim "+") ->
                        consumeComponent () |> ignore
                        match parseTerm () with
                        | Some right -> loop (CalcAdd (acc, right))
                        | None -> Some acc
                    | Some (CvDelim "-") ->
                        consumeComponent () |> ignore
                        match parseTerm () with
                        | Some right -> loop (CalcSub (acc, right))
                        | None -> Some acc
                    | _ -> Some acc
                loop left
        and parseTerm () : CalcExpr option =
            match parseFactor () with
            | None -> None
            | Some left ->
                let rec loop acc =
                    match peekComponent () with
                    | Some (CvDelim "*") ->
                        consumeComponent () |> ignore
                        match parseFactor () with
                        | Some right -> loop (CalcMul (acc, right))
                        | None -> Some acc
                    | Some (CvDelim "/") ->
                        consumeComponent () |> ignore
                        match parseFactor () with
                        | Some right -> loop (CalcDiv (acc, right))
                        | None -> Some acc
                    | _ -> Some acc
                loop left
        and parseArgList () : CalcExpr list option =
            let values = ResizeArray<CalcExpr>()
            let mutable cont = true
            let mutable ok = true
            while cont && ok && pos < len do
                match parseExpr () with
                | Some expr ->
                    values.Add expr
                    match peekComponent () with
                    | Some CvComma ->
                        consumeComponent () |> ignore
                    | _ ->
                        cont <- false
                | None ->
                    ok <- false
            if ok then Some (List.ofSeq values) else None
        and parseRoundStrategy () =
            match peekComponent () with
            | Some (CvIdent strategy) ->
                let savedPos = pos
                match strategy.ToLowerInvariant() with
                | "nearest" ->
                    consumeComponent () |> ignore
                    match peekComponent () with
                    | Some CvComma -> consumeComponent () |> ignore; Some RoundNearest
                    | _ -> pos <- savedPos; None
                | "up" ->
                    consumeComponent () |> ignore
                    match peekComponent () with
                    | Some CvComma -> consumeComponent () |> ignore; Some RoundUp
                    | _ -> pos <- savedPos; None
                | "down" ->
                    consumeComponent () |> ignore
                    match peekComponent () with
                    | Some CvComma -> consumeComponent () |> ignore; Some RoundDown
                    | _ -> pos <- savedPos; None
                | "to-zero" ->
                    consumeComponent () |> ignore
                    match peekComponent () with
                    | Some CvComma -> consumeComponent () |> ignore; Some RoundToZero
                    | _ -> pos <- savedPos; None
                | _ -> None
            | _ -> None
        and parseRoundFunction () =
            let strategy = parseRoundStrategy () |> Option.defaultValue RoundNearest
            match parseExpr () with
            | None -> None
            | Some value ->
                let step =
                    match peekComponent () with
                    | Some CvComma ->
                        consumeComponent () |> ignore
                        parseExpr ()
                    | _ -> None
                if pos = len then Some (CalcRound (strategy, value, step)) else None
        and parseFactor () : CalcExpr option =
            match peekComponent () with
            | None -> None
            | Some (CvDelim "+") ->
                consumeComponent () |> ignore
                parseFactor ()
            | Some (CvDelim "-") ->
                consumeComponent () |> ignore
                parseFactor () |> Option.map negateCalc
            | Some (CvNumber (n, _)) ->
                consumeComponent () |> ignore
                Some (CalcNum n)
            | Some (CvDimension (n, _, unit)) ->
                consumeComponent () |> ignore
                Some (CalcLength (n, unit))
            | Some (CvPercentage (n, _)) ->
                consumeComponent () |> ignore
                Some (CalcLength (n, "%"))
            | Some (CvIdent ident) ->
                let lower = ident.ToLowerInvariant()
                match numericConstant lower with
                | Some value ->
                    consumeComponent () |> ignore
                    Some (CalcNum value)
                | None -> None
            | Some (CvBlock ("(", inner)) ->
                consumeComponent () |> ignore
                parseMathFunctionComponents "calc" inner
            | Some (CvFunction (funcName, inner)) ->
                consumeComponent () |> ignore
                parseMathFunctionComponents funcName inner
            | _ ->
                None
        let buildFunction funcName =
            match funcName with
            | "calc" ->
                match parseExpr () with
                | Some expr when pos = len -> Some expr
                | _ -> None
            | "min" ->
                parseArgList ()
                |> Option.bind (fun values -> if pos = len && not values.IsEmpty then Some (CalcMin values) else None)
            | "max" ->
                parseArgList ()
                |> Option.bind (fun values -> if pos = len && not values.IsEmpty then Some (CalcMax values) else None)
            | "clamp" ->
                parseArgList ()
                |> Option.bind (function
                    | [minValue; value; maxValue] when pos = len -> Some (CalcClamp (minValue, value, maxValue))
                    | _ -> None)
            | "abs" ->
                parseArgList ()
                |> Option.bind (function [arg] when pos = len -> Some (CalcUnary (CalcAbs, arg)) | _ -> None)
            | "sign" ->
                parseArgList ()
                |> Option.bind (function [arg] when pos = len -> Some (CalcUnary (CalcSign, arg)) | _ -> None)
            | "sin" ->
                parseArgList ()
                |> Option.bind (function [arg] when pos = len -> Some (CalcUnary (CalcSin, arg)) | _ -> None)
            | "cos" ->
                parseArgList ()
                |> Option.bind (function [arg] when pos = len -> Some (CalcUnary (CalcCos, arg)) | _ -> None)
            | "tan" ->
                parseArgList ()
                |> Option.bind (function [arg] when pos = len -> Some (CalcUnary (CalcTan, arg)) | _ -> None)
            | "asin" ->
                parseArgList ()
                |> Option.bind (function [arg] when pos = len -> Some (CalcUnary (CalcAsin, arg)) | _ -> None)
            | "acos" ->
                parseArgList ()
                |> Option.bind (function [arg] when pos = len -> Some (CalcUnary (CalcAcos, arg)) | _ -> None)
            | "atan" ->
                parseArgList ()
                |> Option.bind (function [arg] when pos = len -> Some (CalcUnary (CalcAtan, arg)) | _ -> None)
            | "atan2" ->
                parseArgList ()
                |> Option.bind (function [left; right] when pos = len -> Some (CalcBinary (CalcAtan2, left, right)) | _ -> None)
            | "sqrt" ->
                parseArgList ()
                |> Option.bind (function [arg] when pos = len -> Some (CalcUnary (CalcSqrt, arg)) | _ -> None)
            | "exp" ->
                parseArgList ()
                |> Option.bind (function [arg] when pos = len -> Some (CalcUnary (CalcExp, arg)) | _ -> None)
            | "log" ->
                parseArgList ()
                |> Option.bind (function
                    | [arg] when pos = len -> Some (CalcUnary (CalcLog, arg))
                    | [value; base'] when pos = len -> Some (CalcBinary (CalcLogBase, value, base'))
                    | _ -> None)
            | "pow" ->
                parseArgList ()
                |> Option.bind (function [left; right] when pos = len -> Some (CalcBinary (CalcPow, left, right)) | _ -> None)
            | "mod" ->
                parseArgList ()
                |> Option.bind (function [left; right] when pos = len -> Some (CalcBinary (CalcMod, left, right)) | _ -> None)
            | "rem" ->
                parseArgList ()
                |> Option.bind (function [left; right] when pos = len -> Some (CalcBinary (CalcRem, left, right)) | _ -> None)
            | "hypot" ->
                parseArgList ()
                |> Option.bind (fun values -> if pos = len && not values.IsEmpty then Some (CalcVariadic (CalcHypot, values)) else None)
            | "round" ->
                parseRoundFunction ()
            | _ ->
                None
        buildFunction normalizedName

/// Hand-written scanners that pick pieces out of a CSS value kept as text. These read substrings,
/// not tokens ("30fill" holds the number 30), so they are not part of the tokenizer above.
module CssScan =
    let private startsAt (s: string) (i: int) (prefix: string) =
        let mutable j = 0
        while j < prefix.Length && i + j < s.Length && s.[i + j] = prefix.[j] do
            j <- j + 1
        j = prefix.Length

    let private indexOfChar (s: string) (c: char) (start: int) =
        let mutable i = start
        while i < s.Length && s.[i] <> c do
            i <- i + 1
        if i < s.Length then i else -1

    let private skipWhitespace (s: string) (start: int) =
        let mutable i = start
        while i < s.Length && System.Char.IsWhiteSpace s.[i] do
            i <- i + 1
        i

    let private skipDigits (s: string) (start: int) =
        let mutable i = start
        while i < s.Length && System.Char.IsDigit s.[i] do
            i <- i + 1
        i

    /// End of the number at `start` (a digit): digits, then optionally "." and more digits.
    let private numberEnd (s: string) (start: int) =
        let i = skipDigits s start
        if i < s.Length && s.[i] = '.' then skipDigits s (i + 1) else i

    /// Every number in `s`, with its "%" if it has one, unsigned: "30.5%fill 2" gives "30.5%", "2".
    let numberTokens (s: string) : string list =
        let found = ResizeArray<string>()
        let mutable i = 0
        while i < s.Length do
            if System.Char.IsDigit s.[i] then
                let numberStop = numberEnd s i
                let stop = if numberStop < s.Length && s.[numberStop] = '%' then numberStop + 1 else numberStop
                found.Add(s.Substring(i, stop - i))
                i <- stop
            else
                i <- i + 1
        List.ofSeq found

    /// Replace each `url(...)` (up to its first ")") by one space.
    let stripUrlFunctions (s: string) : string =
        let sb = System.Text.StringBuilder(s.Length)
        let mutable i = 0
        while i < s.Length do
            if startsAt s i "url(" then
                let close = indexOfChar s ')' (i + 4)
                if close < 0 then
                    sb.Append(s.Substring(i)) |> ignore
                    i <- s.Length
                else
                    sb.Append(' ') |> ignore
                    i <- close + 1
            else
                sb.Append(s.[i]) |> ignore
                i <- i + 1
        sb.ToString()

    /// Decoded URL arguments, in source order. CSS strings containing `url(...)` are not URLs.
    let urlArguments (s: string) : string list =
        if s.IndexOf("url(", System.StringComparison.OrdinalIgnoreCase) < 0 && s.IndexOf('\\') < 0 then []
        else
            let state = { Input = s; Pos = 0 }
            let urls = ResizeArray<string>()
            while state.Pos < s.Length do
                match nextToken state with
                | TUrl (_, Some address) when address <> "" -> urls.Add address
                | _ -> ()
            List.ofSeq urls

    let firstUrlArgument s = urlArguments s |> List.tryHead

    /// Remove the space between a number and its unit: "500 px" gives "500px", the CSS parser's
    /// rendering of a tokenized query value. Units: px em rem % vw vh.
    let collapseUnitSpacing (s: string) : string =
        let units = [| "px"; "em"; "rem"; "%"; "vw"; "vh" |]
        let sb = System.Text.StringBuilder(s.Length)
        let mutable i = 0
        while i < s.Length do
            if System.Char.IsDigit s.[i] then
                let stop = numberEnd s i
                let afterSpace = skipWhitespace s stop
                if afterSpace > stop && Array.exists (startsAt s afterSpace) units then
                    sb.Append(s.Substring(i, stop - i)) |> ignore
                    i <- afterSpace
                else
                    // Not this number, but one starting later in it can be: "2.5. px" holds "5. px".
                    sb.Append(s.[i]) |> ignore
                    i <- i + 1
            else
                sb.Append(s.[i]) |> ignore
                i <- i + 1
        sb.ToString()

    /// Each `name(args)` in `s`, whole, where name is a run of `isNameChar` and args is non-empty.
    /// A call ends at its FIRST ")": a nested call is cut there.
    let functionCalls (isNameChar: char -> bool) (s: string) : string list =
        let found = ResizeArray<string>()
        let mutable i = 0
        while i < s.Length do
            if isNameChar s.[i] then
                let mutable nameEnd = i
                while nameEnd < s.Length && isNameChar s.[nameEnd] do
                    nameEnd <- nameEnd + 1
                let close =
                    if nameEnd < s.Length && s.[nameEnd] = '(' then indexOfChar s ')' (nameEnd + 1) else -1
                if close > nameEnd + 1 then
                    found.Add(s.Substring(i, close + 1 - i))
                    i <- close + 1
                else
                    i <- nameEnd
            else
                i <- i + 1
        List.ofSeq found

    /// Resolve CSS URL tokens without interpreting URL-like characters in strings or comments.
    let rewriteUrls (rewrite: string -> string) (css: string) : string =
        if css.IndexOf('(') < 0 then css
        else
            let state = { Input = css; Pos = 0 }
            let mutable sb = None
            let mutable copied = 0
            while state.Pos < css.Length do
                match nextToken state with
                // Fragment-only CSS URLs reference the document tree; data URLs are already absolute.
                | TUrl (source, Some address) when address <> "" && not (address.StartsWith("#")) && not (address.StartsWith("data:", System.StringComparison.OrdinalIgnoreCase)) ->
                    let resolved = rewrite address
                    if resolved <> address then
                        let buffer =
                            match sb with
                            | Some existing -> existing
                            | None ->
                                let created = System.Text.StringBuilder(css.Length)
                                sb <- Some created
                                created
                        let start = state.Pos - source.Length
                        buffer.Append(css.Substring(copied, start - copied)).Append("url(\"") |> ignore
                        for c in resolved do
                            if c = '\\' || c = '"' then buffer.Append('\\') |> ignore
                            buffer.Append(c) |> ignore
                        buffer.Append("\")") |> ignore
                        copied <- state.Pos
                | _ -> ()
            match sb with
            | Some buffer -> buffer.Append(css.Substring(copied)).ToString()
            | None -> css

    /// True when every "(" has its ")". The component-value parser closes open functions at end
    /// of input, so a value whose last ")" belongs to an inner function reads as closed.
    let parensBalanced (s: string) : bool =
        let mutable depth = 0
        let mutable i = 0
        while depth >= 0 && i < s.Length do
            if s.[i] = '(' then depth <- depth + 1
            elif s.[i] = ')' then depth <- depth - 1
            i <- i + 1
        depth = 0

    /// RFC 4647 extended filtering, for a range with a "*" subtag. `rangeParts` are the range's
    /// subtags, lower case, and must all be found in order from the start of `language`: a literal
    /// equals one subtag, "*" takes one or more [a-z0-9]+ subtags; any subtags may follow the last
    /// part. "de-*-ch" matches "de-latn-ch" and "de-ch-1996", not "de-ch" or "fr-ch".
    let matchesExtendedLanguageRange (rangeParts: string[]) (language: string) : bool =
        let tags = language.Split('-')
        let isAlnumTag (tag: string) =
            let mutable ok = tag.Length > 0
            for c in tag do
                if not ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) then ok <- false
            ok
        // reachable.[t]: the parts so far can end just before subtag t.
        let mutable reachable = Array.create (tags.Length + 1) false
        reachable.[0] <- true
        for part in rangeParts do
            let next = Array.create (tags.Length + 1) false
            for start in 0 .. tags.Length - 1 do
                if reachable.[start] then
                    if part = "*" then
                        let mutable tag = start
                        while tag < tags.Length && isAlnumTag tags.[tag] do
                            next.[tag + 1] <- true
                            tag <- tag + 1
                    elif tags.[start] = part then
                        next.[start + 1] <- true
            reachable <- next
        Array.exists id reachable

let private parseMathFunctionValue (s: string) (sLower: string) =
    if s.EndsWith(")") && isMathFunctionValue sLower && CssScan.parensBalanced s then
        match parseComponentValues (tokenize s) with
        | [CvFunction (name, args)] ->
            match parseMathFunctionComponents name args with
            | Some expr -> Some expr
            | None ->
                if sLower.StartsWith("calc(") then parseCalc s
                else parseMathExpr (s.Trim())
        | _ ->
            if sLower.StartsWith("calc(") then parseCalc s
            else parseMathExpr (s.Trim())
    else
        None

/// True if a value token is one of the CSS gradient functions.
let isGradientFn (p: string) : bool =
    let trimmed = p.Trim()
    let pl = trimmed.ToLowerInvariant()
    let hasPrefix =
        pl.StartsWith("linear-gradient(") || pl.StartsWith("repeating-linear-gradient(") ||
        pl.StartsWith("radial-gradient(") || pl.StartsWith("repeating-radial-gradient(") ||
        pl.StartsWith("conic-gradient(") || pl.StartsWith("repeating-conic-gradient(")
    if not hasPrefix || not (trimmed.EndsWith(")")) then false
    else
        let openIdx = trimmed.IndexOf('(')
        let mutable depth = 0
        let mutable singleCall = openIdx >= 0
        for i in max 0 openIdx .. trimmed.Length - 1 do
            let ch = trimmed.[i]
            if ch = '(' then depth <- depth + 1
            elif ch = ')' then
                depth <- depth - 1
                if depth = 0 && i < trimmed.Length - 1 then singleCall <- false
        singleCall && depth = 0

/// Parse a single gradient-function layer into a GradientValue.
let parseGradientLayer (p: string) : GradientValue option =
    let pl = p.Trim().ToLowerInvariant()
    if pl.StartsWith("repeating-linear-gradient(") then parseLinearGradient p true
    elif pl.StartsWith("linear-gradient(") then parseLinearGradient p false
    elif pl.StartsWith("repeating-radial-gradient(") then parseRadialGradient p true
    elif pl.StartsWith("radial-gradient(") then parseRadialGradient p false
    elif pl.StartsWith("repeating-conic-gradient(") then parseConicGradient p true
    elif pl.StartsWith("conic-gradient(") then parseConicGradient p false
    else None

let trimComponentWhitespace (values: ComponentValue list) =
    let mutable resultRev = []
    let mutable pendingWhitespace = 0
    let mutable seenValue = false
    let mutable rest = values
    let mutable scanning = true
    while scanning do
        match rest with
        | [] ->
            scanning <- false
        | value :: tail ->
            rest <- tail
            match value with
            | CvWhitespace ->
                if seenValue then
                    pendingWhitespace <- pendingWhitespace + 1
            | _ ->
                if seenValue then
                    let mutable i = 0
                    while i < pendingWhitespace do
                        resultRev <- CvWhitespace :: resultRev
                        i <- i + 1
                pendingWhitespace <- 0
                seenValue <- true
                resultRev <- value :: resultRev
    let mutable trimmed = []
    let mutable reverseRest = resultRev
    let mutable reversing = true
    while reversing do
        match reverseRest with
        | [] ->
            reversing <- false
        | value :: tail ->
            reverseRest <- tail
            trimmed <- value :: trimmed
    trimmed


let rec parseValue (s: string) : Value =
    let s = s.Trim()
    let sLower = s.ToLowerInvariant()
    // A value with var() / light-dark() is held as its tokens (Unresolved) until substitution;
    // the branches below never see one.
    let substitution =
        if s.IndexOf('(') < 0 then None
        else
            let tokens = tokenize s |> parseComponentValues
            if hasSubstitution tokens then Some (Unresolved (trimComponentWhitespace tokens)) else None
    if s.Length = 0 then Keyword ""
    elif substitution.IsSome then substitution.Value
    elif isMathFunctionValue sLower && s.EndsWith(")") then
        match parseMathFunctionValue s sLower with
        | Some expr -> Calc expr
        | None -> Keyword s
    elif isGradientFn s then
        match parseGradientLayer s with
        | Some gradient -> Gradient gradient
        | None -> Keyword s
    elif isGradientFn (splitTopLevelCommas s |> Array.tryHead |> Option.defaultValue "") then
        // One or more comma-separated gradient layers (e.g. a layered background).
        let parts = splitTopLevelCommas s
        let layers = parts |> Array.choose parseGradientLayer |> Array.toList
        if layers.Length <> parts.Length then Keyword s
        else
            match layers with
            | [] -> Keyword s
            | [single] -> Gradient single
            | many -> Gradients many
    elif sLower.StartsWith("rgb(") || sLower.StartsWith("rgba(") ||
         sLower.StartsWith("hsl(") || sLower.StartsWith("hsla(") ||
         sLower.StartsWith("hwb(") || sLower.StartsWith("oklab(") ||
         sLower.StartsWith("oklch(") || sLower.StartsWith("lab(") ||
         sLower.StartsWith("lch(") || sLower.StartsWith("color(") ||
         sLower.StartsWith("color-mix(") then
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
    elif startsNumber s 0 then
        // Presentation attributes and inline styles come here as text. Consume the
        // same number token as a stylesheet, including signed fractions and exponents.
        let state = { Input = s; Pos = 0 }
        let n, _ = readNumber state
        if state.Pos = s.Length then Length (n, "")
        else
            match nextToken state with
            | TPercent when state.Pos = s.Length -> Length (n, "%")
            | TIdent unit when state.Pos = s.Length -> Length (n, unit)
            | _ -> Keyword s  // compound value: leave intact for property-specific parsing
    else
        // Check for currentColor keyword
        if sLower = "currentcolor" then
            CurrentColor
        else
            // Check named colors
            match Map.tryFind sLower namedColors with
            | Some (r, g, b, a) -> Color (r, g, b, a)
            | None -> Keyword s

let private splitComponentValuesOnCommas (values: ComponentValue list) =
    let parts = ResizeArray<ComponentValue list>()
    let mutable currentRev = []
    for value in values do
        match value with
        | CvComma ->
            parts.Add(List.rev currentRev)
            currentRev <- []
        | _ ->
            currentRev <- value :: currentRev
    parts.Add(List.rev currentRev)
    parts |> Seq.toList

let private nonWhitespaceComponents values =
    values |> List.filter (function CvWhitespace -> false | _ -> true)

let private splitComponentValuesOnDelim delim (values: ComponentValue list) =
    let parts = ResizeArray<ComponentValue list>()
    let mutable currentRev = []
    for value in values do
        match value with
        | CvDelim d when d = delim ->
            parts.Add(List.rev currentRev)
            currentRev <- []
        | _ ->
            currentRev <- value :: currentRev
    parts.Add(List.rev currentRev)
    parts |> Seq.toList

let private colorComponentByteFromComponent maxVal value =
    match value with
    | CvIdent name when name.ToLowerInvariant() = "none" ->
        Some 0uy
    | CvNumber (n, _) ->
        Some (roundByte n)
    | CvPercentage (pct, _) ->
        Some (roundByte (pct / 100.0 * maxVal))
    | _ ->
        None

let private alphaByteFromComponent value =
    match value with
    | CvIdent name when name.ToLowerInvariant() = "none" ->
        Some 0uy
    | CvNumber (n, _) ->
        Some (roundByte (n * 255.0))
    | CvPercentage (pct, _) ->
        Some (roundByte (pct / 100.0 * 255.0))
    | _ ->
        None

let private percentFromComponent value =
    match value with
    | CvIdent name when name.ToLowerInvariant() = "none" ->
        Some 0.0
    | CvNumber (n, _) ->
        Some n
    | CvPercentage (pct, _) ->
        Some pct
    | _ ->
        None

let private angleDegreesFromComponent value =
    match value with
    | CvIdent name when name.ToLowerInvariant() = "none" ->
        Some 0.0
    | CvNumber (n, _) ->
        Some n
    | CvDimension (n, _, unit) ->
        match unit.ToLowerInvariant() with
        | "deg" -> Some n
        | "grad" -> Some (n * 0.9)
        | "turn" -> Some (n * 360.0)
        | "rad" -> Some (n * 180.0 / System.Math.PI)
        | _ -> None
    | _ ->
        None

let private functionColorArgs args =
    let commaParts =
        splitComponentValuesOnCommas args
        |> List.map nonWhitespaceComponents
    if commaParts.Length > 1 then
        match commaParts with
        | [r; g; b] -> Some(r, g, b, None)
        | [r; g; b; a] -> Some(r, g, b, Some a)
        | _ -> None
    else
        match splitComponentValuesOnDelim "/" args |> List.map nonWhitespaceComponents with
        | [colorParts] ->
            match colorParts with
            | [r; g; b] -> Some([r], [g], [b], None)
            | [r; g; b; a] -> Some([r], [g], [b], Some [a])
            | _ -> None
        | [colorParts; alphaParts] ->
            match colorParts, alphaParts with
            | [r; g; b], [a] -> Some([r], [g], [b], Some [a])
            | _ -> None
        | _ ->
            None

let private singletonComponent values =
    match values with
    | [value] -> Some value
    | _ -> None

let private tryRgbColorFromComponents args =
    match functionColorArgs args with
    | Some(rPart, gPart, bPart, alphaPart) ->
        match singletonComponent rPart, singletonComponent gPart, singletonComponent bPart with
        | Some rValue, Some gValue, Some bValue ->
            match colorComponentByteFromComponent 255.0 rValue,
                  colorComponentByteFromComponent 255.0 gValue,
                  colorComponentByteFromComponent 255.0 bValue with
            | Some r, Some g, Some b ->
                let a =
                    match alphaPart |> Option.bind singletonComponent |> Option.bind alphaByteFromComponent with
                    | Some alpha -> alpha
                    | None -> 255uy
                Some(r, g, b, a)
            | _ -> None
        | _ -> None
    | None ->
        None

let private tryHslColorFromComponents args =
    match functionColorArgs args with
    | Some(hPart, sPart, lPart, alphaPart) ->
        match singletonComponent hPart, singletonComponent sPart, singletonComponent lPart with
        | Some hValue, Some sValue, Some lValue ->
            match angleDegreesFromComponent hValue, percentFromComponent sValue, percentFromComponent lValue with
            | Some h, Some s, Some l ->
                let r, g, b = hslToRgb h s l
                let a =
                    match alphaPart |> Option.bind singletonComponent |> Option.bind alphaByteFromComponent with
                    | Some alpha -> alpha
                    | None -> 255uy
                Some(r, g, b, a)
            | _ -> None
        | _ -> None
    | None ->
        None

let rec private tryColorFromComponentValues values =
    match nonWhitespaceComponents values with
    | [CvIdent name] ->
        parseColorValue name
    | [CvHash hex] ->
        parseColorValue ("#" + hex)
    | [CvFunction (name, args)] ->
        match name.ToLowerInvariant() with
        | "rgb" | "rgba" -> tryRgbColorFromComponents args
        | "hsl" | "hsla" -> tryHslColorFromComponents args
        | _ -> None
    | _ ->
        None

let private tryAngleFromComponentValues values =
    match nonWhitespaceComponents values with
    | [CvNumber (value, _)] ->
        Some value
    | [CvDimension (value, _, unit)] ->
        match unit.ToLowerInvariant() with
        | "deg" -> Some value
        | "grad" -> Some (value * 0.9)
        | "turn" -> Some (value * 360.0)
        | "rad" -> Some (value * 180.0 / System.Math.PI)
        | _ -> None
    | _ ->
        None

let private stripColorInterpolationComponents (cvs: ComponentValue list) : ComponentValue list * bool =
    let isInIdent = function CvIdent w when w.ToLowerInvariant() = "in" -> true | _ -> false
    let skipInterpClause (rest: ComponentValue list) =
        match rest with
        | CvIdent _ :: CvIdent hDir :: CvIdent hue :: tail
            when (let hd = hDir.ToLowerInvariant() in hd = "shorter" || hd = "longer" || hd = "increasing" || hd = "decreasing")
                 && hue.ToLowerInvariant() = "hue" -> tail
        | CvIdent _ :: tail -> tail
        | _ -> rest
    match cvs with
    | first :: rest when isInIdent first ->
        skipInterpClause rest, true
    | _ ->
        match List.tryFindIndex isInIdent cvs with
        | Some idx -> List.take idx cvs, true
        | None -> cvs, false

let private tryLinearDirectionFromComponents values =
    let stripped, hasInterp = stripColorInterpolationComponents (nonWhitespaceComponents values)
    match tryAngleFromComponentValues stripped with
    | Some angle ->
        Some angle
    | None ->
        let words =
            stripped
            |> List.choose (function CvIdent word -> Some (word.ToLowerInvariant()) | _ -> None)
        if List.length words <> stripped.Length then None
        else
            match words with
            | [] when hasInterp -> Some 180.0
            | ["to"; "top"] -> Some 0.0
            | ["to"; "right"] -> Some 90.0
            | ["to"; "bottom"] -> Some 180.0
            | ["to"; "left"] -> Some 270.0
            | ["to"; "top"; "right"] | ["to"; "right"; "top"] -> Some 45.0
            | ["to"; "bottom"; "right"] | ["to"; "right"; "bottom"] -> Some 135.0
            | ["to"; "bottom"; "left"] | ["to"; "left"; "bottom"] -> Some 225.0
            | ["to"; "top"; "left"] | ["to"; "left"; "top"] -> Some 315.0
            | _ -> None

let private lengthPxFromComponent value =
    match value with
    | CvNumber (0.0, _) -> Some 0.0
    | CvDimension (n, _, unit) ->
        match unit.ToLowerInvariant() with
        | "px" -> Some n
        | "em" | "rem" -> Some (n * 16.0)
        | _ -> None
    | _ ->
        None

let private tryGradientStopPositionFromComponent allowAngle value =
    match value with
    | CvPercentage (pct, _) ->
        Some (Some (pct / 100.0), None)
    | CvFunction (fnName, args) ->
        match parseMathFunctionComponents fnName args |> Option.bind evalLinearCalcStop with
        | Some (pctFrac, pxOffset) ->
            let posPx = if pxOffset = 0.0 then None else Some pxOffset
            Some (Some pctFrac, posPx)
        | None -> None
    | _ ->
        match lengthPxFromComponent value with
        | Some px ->
            Some (None, Some px)
        | None when allowAngle ->
            tryAngleFromComponentValues [value]
            |> Option.map (fun angle -> (Some (angle / 360.0), None))
        | None ->
            None

let private tryGradientStopsFromComponents allowAngle (parts: ComponentValue list list) =
    let stops = ResizeArray<GradientStop>()
    let mutable ok = true
    let addColorStop color position =
        match position with
        | Some (position, positionPx) ->
            stops.Add({ Color = color; Position = position; PositionPx = positionPx; InterpolationHint = None })
        | None ->
            stops.Add({ Color = color; Position = None; PositionPx = None; InterpolationHint = None })
    for part in parts do
        if ok then
            let values = nonWhitespaceComponents part
            match values with
            | [] ->
                ok <- false
            | [hintValue] when stops.Count > 0 ->
                match tryGradientStopPositionFromComponent allowAngle hintValue with
                | Some (Some hint, None) ->
                    let prev = stops.[stops.Count - 1]
                    stops.[stops.Count - 1] <- { prev with InterpolationHint = Some hint }
                | _ ->
                    ok <- false
            | colorValue :: positionValues ->
                match tryColorFromComponentValues [colorValue] with
                | Some color ->
                    if List.isEmpty positionValues then
                        addColorStop color None
                    else
                        for positionValue in positionValues do
                            match tryGradientStopPositionFromComponent allowAngle positionValue with
                            | Some position -> addColorStop color (Some position)
                            | None -> ok <- false
                | None ->
                    ok <- false
    if ok && stops.Count >= 2 then Some (stops |> Seq.toList) else None

let private tryLinearGradientStopsFromComponents parts =
    tryGradientStopsFromComponents false parts

let private tryLinearGradientFromComponents (name: string) (args: ComponentValue list) =
    let lowerName = name.ToLowerInvariant()
    let repeating =
        lowerName = "repeating-linear-gradient"
    if lowerName <> "linear-gradient" && not repeating then
        None
    else
        let parts =
            splitComponentValuesOnCommas args
            |> List.map trimComponentWhitespace
        match parts with
        | [] ->
            None
        | first :: rest ->
            let angle, stopParts =
                match tryLinearDirectionFromComponents first with
                | Some direction -> direction, rest
                | None -> 180.0, parts
            match tryLinearGradientStopsFromComponents stopParts with
            | Some stops -> Some (LinearGradientValue(angle, stops, repeating))
            | None -> None

let private componentPartStartsWithColor part =
    match nonWhitespaceComponents part with
    | colorValue :: _ ->
        tryColorFromComponentValues [colorValue] |> Option.isSome
    | [] ->
        false

let private positionPctFromComponent value =
    match value with
    | CvIdent name ->
        match name.ToLowerInvariant() with
        | "left" | "top" -> Some 0.0
        | "center" -> Some 50.0
        | "right" | "bottom" -> Some 100.0
        | _ -> None
    | CvPercentage (pct, _) ->
        Some pct
    | _ ->
        None

let private splitComponentsAtIdent (ident: string) (values: ComponentValue list) =
    let target = ident.ToLowerInvariant()
    let rec loop revBefore rest =
        match rest with
        | [] -> List.rev revBefore, []
        | CvIdent name :: tail when name.ToLowerInvariant() = target ->
            List.rev revBefore, tail
        | value :: tail ->
            loop (value :: revBefore) tail
    loop [] values

let private tryRadialGradientFromComponents (name: string) (args: ComponentValue list) =
    let lowerName = name.ToLowerInvariant()
    let repeating =
        lowerName = "repeating-radial-gradient"
    if lowerName <> "radial-gradient" && not repeating then
        None
    else
        let parts =
            splitComponentValuesOnCommas args
            |> List.map trimComponentWhitespace
        match parts with
        | [] ->
            None
        | first :: rest ->
            let configPart, stopParts =
                if componentPartStartsWithColor first then
                    None, parts
                else
                    Some first, rest

            let mutable isCircle = false
            let mutable atX = 50.0
            let mutable atY = 50.0
            let mutable sizeKeyword = "farthest-corner"
            let mutable explicitRadiusPx = None
            let mutable ok = true

            match configPart with
            | None ->
                ()
            | Some config ->
                let beforeAt, afterAt =
                    splitComponentsAtIdent "at" (nonWhitespaceComponents config)
                for value in beforeAt do
                    match value with
                    | CvIdent word ->
                        match word.ToLowerInvariant() with
                        | "circle" -> isCircle <- true
                        | "ellipse" -> ()
                        | "closest-side" | "closest-corner" | "farthest-side" | "farthest-corner" as size ->
                            sizeKeyword <- size
                        | _ ->
                            ok <- false
                    | _ ->
                        match lengthPxFromComponent value with
                        | Some px -> explicitRadiusPx <- Some px
                        | None -> ok <- false
                match afterAt with
                | [] ->
                    ()
                | xValue :: tail ->
                    match positionPctFromComponent xValue with
                    | Some x -> atX <- x
                    | None -> ok <- false
                    match tail with
                    | yValue :: _ ->
                        match positionPctFromComponent yValue with
                        | Some y -> atY <- y
                        | None -> ok <- false
                    | [] ->
                        ()

            if not ok then
                None
            else
                match tryGradientStopsFromComponents false stopParts with
                | None ->
                    None
                | Some stops ->
                    let radiusPx =
                        match explicitRadiusPx with
                        | Some _ -> explicitRadiusPx
                        | None ->
                            stops
                            |> List.choose (fun stop -> stop.PositionPx)
                            |> function
                               | [] -> None
                               | values -> Some (List.max values)
                    let stops =
                        match radiusPx, explicitRadiusPx with
                        | Some radius, None when radius > 0.0 ->
                            stops
                            |> List.map (fun stop ->
                                match stop.PositionPx with
                                | Some px -> { stop with Position = Some (px / radius); PositionPx = None }
                                | None -> stop)
                        | _ ->
                            stops
                    Some (RadialGradientValue(isCircle, atX, atY, sizeKeyword, radiusPx, stops, repeating))

let private tryConicGradientFromComponents (name: string) (args: ComponentValue list) =
    let lowerName = name.ToLowerInvariant()
    let repeating =
        lowerName = "repeating-conic-gradient"
    if lowerName <> "conic-gradient" && not repeating then
        None
    else
        let parts =
            splitComponentValuesOnCommas args
            |> List.map trimComponentWhitespace
        match parts with
        | [] ->
            None
        | first :: rest ->
            let firstTokens = nonWhitespaceComponents first
            let firstHasConfig =
                firstTokens
                |> List.exists (function
                    | CvIdent word ->
                        let lower = word.ToLowerInvariant()
                        lower = "from" || lower = "at"
                    | _ -> false)
            let configPart, stopParts =
                if firstHasConfig && not (componentPartStartsWithColor first) then
                    Some first, rest
                else
                    None, parts

            let mutable fromAngle = 0.0
            let mutable atX = 50.0
            let mutable atY = 50.0
            let mutable ok = true

            match configPart with
            | None ->
                ()
            | Some config ->
                let tokens = nonWhitespaceComponents config |> List.toArray
                let mutable i = 0
                while ok && i < tokens.Length do
                    match tokens.[i] with
                    | CvIdent word when word.ToLowerInvariant() = "from" && i + 1 < tokens.Length ->
                        match tryAngleFromComponentValues [tokens.[i + 1]] with
                        | Some angle ->
                            fromAngle <- angle
                            i <- i + 2
                        | None ->
                            ok <- false
                    | CvIdent word when word.ToLowerInvariant() = "at" ->
                        if i + 1 < tokens.Length then
                            match positionPctFromComponent tokens.[i + 1] with
                            | Some x -> atX <- x
                            | None -> ok <- false
                        if ok && i + 2 < tokens.Length then
                            match positionPctFromComponent tokens.[i + 2] with
                            | Some y -> atY <- y
                            | None -> ok <- false
                        i <- tokens.Length
                    | _ ->
                        ok <- false

            if not ok then
                None
            else
                match tryGradientStopsFromComponents true stopParts with
                | Some stops -> Some (ConicGradientValue(fromAngle, atX, atY, stops, repeating))
                | None -> None

let private tryGradientValueComponents (values: ComponentValue list) =
    let parseLayer part =
        match trimComponentWhitespace part with
        | [CvFunction (name, args)] ->
            match tryLinearGradientFromComponents name args with
            | Some gradient -> Some gradient
            | None ->
                match tryRadialGradientFromComponents name args with
                | Some gradient -> Some gradient
                | None -> tryConicGradientFromComponents name args
        | _ ->
            None
    let parts = splitComponentValuesOnCommas values
    let layers = parts |> List.choose parseLayer
    if layers.Length = parts.Length then
        match layers with
        | [] -> None
        | [single] -> Some (Gradient single)
        | many -> Some (Gradients many)
    else
        None

let private tryParseValueComponents (values: ComponentValue list) : Value option =
    let values = trimComponentWhitespace values
    match tryGradientValueComponents values with
    | Some value ->
        Some value
    | None ->
        match values with
        | [CvFunction (name, args)] ->
            match tryColorFromComponentValues values with
            | Some (r, g, b, a) ->
                Some (Color (r, g, b, a))
            | None ->
                parseMathFunctionComponents name args
                |> Option.map Calc
        | [CvDimension (num, _, unit)] ->
            Some (Length (num, unit))
        | [CvNumber (num, _)] ->
            Some (Length (num, ""))
        | [CvPercentage (num, _)] ->
            Some (Length (num, "%"))
        | [CvDelim "-"; CvDimension (num, _, unit)] ->
            Some (Length (-num, unit))
        | [CvDelim "-"; CvNumber (num, _)] ->
            Some (Length (-num, ""))
        | [CvDelim "-"; CvPercentage (num, _)] ->
            Some (Length (-num, "%"))
        | [CvHash hex] ->
            parseColorValue ("#" + hex)
            |> Option.map (fun (r, g, b, a) -> Color (r, g, b, a))
        | [CvIdent name] ->
            let lower = name.ToLowerInvariant()
            if lower = "currentcolor" then
                Some CurrentColor
            else
                match Map.tryFind lower namedColors with
                | Some (r, g, b, a) -> Some (Color (r, g, b, a))
                | None -> Some (Keyword name)
        | _ ->
            None

let parseValueFromComponents (values: ComponentValue list) : Value =
    if hasSubstitution values then Unresolved (trimComponentWhitespace values)
    else
    match tryParseValueComponents values with
    | Some value -> value
    | None -> parseValue ((serializeComponentValues values).Trim())

/// A property's value from its text (a presentation attribute, a CSSOM string): tokenized,
/// its keywords normalized for the property, then parsed as a stylesheet's would be.
let parseDeclarationValue (property: string) (text: string) : Value =
    tokenize text |> parseComponentValues |> normalizeComponents property |> parseValueFromComponents

/// The component values of a value's text.
let componentsOfText (text: string) : ComponentValue list =
    tokenize text |> parseComponentValues

/// A function's arguments: its component values split at top-level commas, each trimmed of
/// whitespace. No arguments (`f()`, `f( )`) is the empty list.
let functionArguments (args: ComponentValue list) : ComponentValue list list =
    if trimComponentWhitespace args |> List.isEmpty then []
    else
        let groups = ResizeArray<ComponentValue list>()
        let current = ResizeArray<ComponentValue>()
        for cv in args do
            match cv with
            | CvComma ->
                groups.Add(trimComponentWhitespace (List.ofSeq current))
                current.Clear()
            | _ -> current.Add cv
        groups.Add(trimComponentWhitespace (List.ofSeq current))
        List.ofSeq groups

/// An <angle> in degrees; a unitless zero is one (CSS Values 4 §7.1).
let componentAngleDegrees (cv: ComponentValue) : float option =
    match cv with
    | CvDimension (v, _, "deg") -> Some v
    | CvDimension (v, _, "grad") -> Some (v * 0.9)
    | CvDimension (v, _, "rad") -> Some (v * 180.0 / System.Math.PI)
    | CvDimension (v, _, "turn") -> Some (v * 360.0)
    | CvNumber (v, _) when v = 0.0 -> Some 0.0
    | _ -> None

/// A <number>.
let componentNumber (cv: ComponentValue) : float option =
    match cv with
    | CvNumber (v, _) -> Some v
    | _ -> None

/// A <number> or a <percentage> as its fraction (scale(), filter amounts).
let componentNumberOrFraction (cv: ComponentValue) : float option =
    match cv with
    | CvNumber (v, _) -> Some v
    | CvPercentage (v, _) -> Some (v / 100.0)
    | _ -> None

/// A <length-percentage>: Length (v, unit), a percentage Length (v, "%"), a unitless zero
/// 0px, a math function its parsed value.
let componentLength (cv: ComponentValue) : Value option =
    match cv with
    | CvDimension (v, _, unit) -> Some (Length (v, unit))
    | CvPercentage (v, _) -> Some (Length (v, "%"))
    | CvNumber (v, _) when v = 0.0 -> Some (Length (0.0, "px"))
    | CvFunction _ ->
        match parseValueFromComponents [ cv ] with
        | (Calc _ | Length _) as value -> Some value
        | _ -> None
    | _ -> None

/// Parse an attribute selector: [attr], [attr=value], [attr^=value], etc.
let rec private parseAttributeSelector state : (string * AttributeOp * (string * bool) option) =
    // Parse the value, then an optional case-sensitivity flag (`i` = case-insensitive,
    // `s` = case-sensitive, the default), then the closing bracket. Returns Some (value,
    // caseInsensitive).
    let parseValueWithFlag () =
        let value = parseAttributeValue state
        skipWS state
        let ci =
            match cssPeekToken state with
            | TIdent f when f = "i" || f = "I" -> cssAdvanceToken state |> ignore; true
            | TIdent f when f = "s" || f = "S" -> cssAdvanceToken state |> ignore; false
            | _ -> false
        cssMatchRBracket state |> ignore
        Some (value, ci)
    // Expect attribute name first
    skipWS state
    match cssPeekToken state with
    | TIdent attrName ->
        cssAdvanceToken state |> ignore
        skipWS state
        // Check for operator
        match cssPeekToken state with
        | TRBracket ->
            // Just [attr] - exists check
            cssAdvanceToken state |> ignore
            (attrName, AttrExists, None)
        | TEquals ->
            cssAdvanceToken state |> ignore
            (attrName, AttrEquals, parseValueWithFlag ())
        | TCaretEquals ->
            cssAdvanceToken state |> ignore
            (attrName, AttrStartsWith, parseValueWithFlag ())
        | TDollarEquals ->
            cssAdvanceToken state |> ignore
            (attrName, AttrEndsWith, parseValueWithFlag ())
        | TStarEquals ->
            cssAdvanceToken state |> ignore
            (attrName, AttrContains, parseValueWithFlag ())
        | TPipeEquals ->
            cssAdvanceToken state |> ignore
            (attrName, AttrDashMatch, parseValueWithFlag ())
        | TTildeEquals ->
            cssAdvanceToken state |> ignore
            (attrName, AttrIncludes, parseValueWithFlag ())
        | _ ->
            // Skip to closing bracket
            while not (cssAtRBracket state) && not (cssAtEof state) do
                cssAdvanceToken state |> ignore
            cssMatchRBracket state |> ignore
            (attrName, AttrExists, None)
    | _ ->
        // Skip to closing bracket
        while not (cssAtRBracket state) && not (cssAtEof state) do
            cssAdvanceToken state |> ignore
        cssMatchRBracket state |> ignore
        ("", AttrExists, None)

and private parseAttributeValue state : string =
    skipWS state
    match cssPeekToken state with
    | TString s ->
        cssAdvanceToken state |> ignore
        s
    | TIdent s ->
        cssAdvanceToken state |> ignore
        s
    | _ -> ""

let rec private parseBaseSelector state =
    match cssPeekToken state with
    | TStar ->
        cssAdvanceToken state |> ignore
        Universal
    | TIdent name ->
        cssAdvanceToken state |> ignore
        Element name
    | TDot ->
        cssAdvanceToken state |> ignore
        match cssPeekToken state with
        | TIdent name ->
            cssAdvanceToken state |> ignore
            Class name
        | _ -> failwith "Expected class name after '.'"
    | THash (id, true) ->
        cssAdvanceToken state |> ignore
        Id id
    | THash _ ->
        failwith "Hash token is not a valid ID selector"
    | TLBracket ->
        // Standalone attribute selector: [attr=value]
        cssAdvanceToken state |> ignore
        let (attrName, op, value) = parseAttributeSelector state
        Attribute (attrName, op, value)
    | TColon | TDoubleColon ->
        // Standalone pseudo-class or pseudo-element: the subject is the universal selector.
        Universal
    | _ -> failwith "Expected selector"

and private parsePseudoClass (name: string) =
    match name.ToLowerInvariant() with  // pseudo-class names are ASCII case-insensitive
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
    | "modal" -> Modal
    | "popover-open" -> PopoverOpen
    | "defined" -> Defined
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
    | other -> UnknownPseudo other  // tolerate unknown pseudo-classes (don't drop the rule)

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
            let attrName = inner.Substring(0, idx).TrimEnd([|'^'; '$'; '*'; '|'; '~'|])
            let op =
                if inner.[idx - 1] = '^' then AttrStartsWith
                elif inner.[idx - 1] = '$' then AttrEndsWith
                elif inner.[idx - 1] = '*' then AttrContains
                elif inner.[idx - 1] = '|' then AttrDashMatch
                elif inner.[idx - 1] = '~' then AttrIncludes
                else AttrEquals
            let value = inner.Substring(idx + 1).Trim([|'"'; '\''|])
            SAttribute (attrName, op, Some (value, false))
        else
            SAttribute (inner, AttrExists, None)
    elif arg.StartsWith(":") then
        // Pseudo-class inside :not()
        let pseudoName = arg.Substring(1)
        SPseudoClass (parsePseudoClass pseudoName)
    else
        SElement arg

and private parseNthPattern (arg: string) : NthPattern =
    let arg = arg.Trim().ToLowerInvariant()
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

and private parsePseudoElement (name: string) =
    match name.ToLowerInvariant() with  // pseudo-element names are ASCII case-insensitive
    | "before" -> Before
    | "after" -> After
    | "backdrop" -> Backdrop
    | "-webkit-scrollbar" -> WebKitScrollbar
    | "placeholder" | "-webkit-input-placeholder" -> Placeholder
    | other -> UnknownPseudoElement other  // tolerate ::first-line/::marker/etc. (don't drop the rule)

and private parseNthPseudoClass state name =
    match cssPeekToken state with
    | TLParen ->
        cssAdvanceToken state |> ignore
        // Collect tokens until closing paren
        let mutable argTokens = []
        while not (cssAtRParen state) && not (cssAtEof state) do
            argTokens <- cssAdvanceToken state :: argTokens
        cssMatchRParen state |> ignore
        // Convert tokens to string for parsing
        let argStr =
            argTokens
            |> List.rev
            |> List.choose (function
                | TIdent s -> Some s
                | TNumber (n, _) -> Some (string (int n))
                | TPlus -> Some "+"   // keep An+B signs (e.g. 2n + 1, -n+3)
                | TMinus -> Some "-"
                | _ -> None)
            |> String.concat ""
        let pattern = parseNthPattern argStr
        match name with
        | "nth-child" -> NthChild pattern
        | "nth-last-child" -> NthLastChild pattern
        | "nth-of-type" -> NthOfType pattern
        | "nth-last-of-type" -> NthLastOfType pattern
        | _ -> NthChild pattern
    | _ -> failwith (sprintf "Expected '(' after :%s" name)

and private escapeCssIdent (s: string) =
    let sb = System.Text.StringBuilder(s.Length)
    for i in 0 .. s.Length - 1 do
        let c = s.[i]
        let code = int c
        let isAlpha = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
        let isDigit = c >= '0' && c <= '9'
        let needsEscape =
            if code >= 0x80 || isAlpha || c = '-' || c = '_' then false
            elif isDigit then i = 0 || (i = 1 && s.[0] = '-')
            else true
        if not needsEscape then
            sb.Append(c) |> ignore
        elif isDigit then
            sb.Append('\\').Append('3').Append(c).Append(' ') |> ignore
        else
            sb.Append('\\').Append(c) |> ignore
    sb.ToString()

and private selectorTokenText = function
    | TIdent s -> escapeCssIdent s
    | TUrl (source, _) -> source
    | THash (s, _) -> "#" + escapeCssIdent s
    | TNumber (_, raw) -> raw
    | TDot -> "."
    | TStar -> "*"
    | TComma -> ","
    | TLParen -> "("
    | TRParen -> ")"
    | TLBrace -> "{"
    | TRBrace -> "}"
    | TLBracket -> "["
    | TRBracket -> "]"
    | TEquals -> "="
    | TCaretEquals -> "^="
    | TDollarEquals -> "$="
    | TStarEquals -> "*="
    | TPipeEquals -> "|="
    | TTildeEquals -> "~="
    | TColon -> ":"
    | TDoubleColon -> "::"
    | TString s -> "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
    | TGt -> ">"
    | TPlus -> "+"
    | TTilde -> "~"
    | TMinus -> "-"
    | TSlash -> "/"
    | TPercent -> "%"
    | TWhitespace -> " "
    | TExclamation -> "!"
    | TCDO -> "<!--"
    | TCDC -> "-->"
    | TDelim s -> s
    | TAtKeyword s -> "@" + s
    | TSemi -> ";"
    | TEof -> ""

and private collectSelectorArgumentTokens state =
    let mutable selectorArgs = []
    let mutable currentArg = []
    let mutable parenDepth = 1
    while parenDepth > 0 && not (cssAtEof state) do
        match cssAdvanceToken state with
        | TLParen ->
            parenDepth <- parenDepth + 1
            currentArg <- TLParen :: currentArg
        | TRParen ->
            parenDepth <- parenDepth - 1
            if parenDepth > 0 then
                currentArg <- TRParen :: currentArg
        | TComma when parenDepth = 1 ->
            if not currentArg.IsEmpty then
                selectorArgs <- (List.rev currentArg) :: selectorArgs
                currentArg <- []
        | tok ->
            currentArg <- tok :: currentArg
    if not currentArg.IsEmpty then
        selectorArgs <- (List.rev currentArg) :: selectorArgs
    selectorArgs |> List.rev

and private parseSelectorTokens tokens =
    let text = tokens |> List.map selectorTokenText |> String.concat "" |> fun s -> s.Trim()
    if text = "" then None
    else
        try
            let st = createTokenState text
            skipWS st
            let selectors = parseSelectorList st
            skipWS st
            match selectors with
            | [selector] when cssParserAtEnd st || cssAtEof st -> Some selector
            | _ -> None
        with
        | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
        | _ ->
            None

and private parseSelectorArgumentList state =
    collectSelectorArgumentTokens state
    |> List.choose parseSelectorTokens

and private parseNotPseudoClass state =
    match cssPeekToken state with
    | TLParen ->
        cssAdvanceToken state |> ignore
        Not (parseSelectorArgumentList state)
    | _ -> failwith "Expected '(' after :not"

and private parseSelectorListPseudoClass state name =
    match cssPeekToken state with
    | TLParen ->
        cssAdvanceToken state |> ignore
        let selectorArgs = collectSelectorArgumentTokens state
        let selectors = selectorArgs |> List.choose parseSelectorTokens
        let parseHasArg tokens =
            let tokens = tokens |> List.skipWhile (function TWhitespace -> true | _ -> false)
            match tokens with
            | TGt :: rest -> Some (Some Child, rest)
            | TPlus :: rest -> Some (Some AdjacentSibling, rest)
            | TTilde :: rest -> Some (Some GeneralSibling, rest)
            | _ -> Some (None, tokens)
            |> Option.bind (fun (comb, selectorTokens) ->
                parseSelectorTokens selectorTokens |> Option.map (fun selector -> comb, selector))
        match name with
        | "is" -> Is selectors
        | "has" -> Has (selectorArgs |> List.choose parseHasArg)
        | _ -> Where selectors
    | _ -> failwith (sprintf "Expected '(' after :%s" name)

and private parseLangPseudoClass state =
    match cssPeekToken state with
    | TLParen ->
        cssAdvanceToken state |> ignore
        // Collect comma-separated language ranges. Selectors 4 allows wildcard
        // language ranges (for example :lang(*-Latn)).
        let mutable ranges = []
        let mutable current = []
        let flush () =
            let range =
                current
                |> List.rev
                |> List.choose (function
                    | TIdent s -> Some s
                    | TString s -> Some s
                    | TMinus -> Some "-"
                    | TStar -> Some "*"
                    | _ -> None)
                |> String.concat ""
                |> fun s -> s.Trim()
            if range <> "" then
                ranges <- range :: ranges
            current <- []
        while not (cssAtRParen state) && not (cssAtEof state) do
            match cssAdvanceToken state with
            | TComma -> flush ()
            | tok -> current <- tok :: current
        cssMatchRParen state |> ignore
        flush ()
        Lang (ranges |> List.rev)
    | _ -> failwith "Expected '(' after :lang"

and private parseSimpleSelector state =
    let mutable selector = parseBaseSelector state

    // Parse any following compound parts (.class, #id), attribute selectors, pseudo-classes, or pseudo-elements
    let mutable cont = true
    while cont do
        match cssPeekToken state with
        | TDot ->
            // Additional class in compound selector (e.g., .btn.primary)
            cssAdvanceToken state |> ignore
            match cssPeekToken state with
            | TIdent name ->
                cssAdvanceToken state |> ignore
                selector <- Compound (selector, Class name)
            | _ -> failwith "Expected class name after '.'"
        | THash (id, true) ->
            // Additional ID in compound selector (e.g., .btn#main) - rare but valid
            cssAdvanceToken state |> ignore
            selector <- Compound (selector, Id id)
        | THash _ ->
            failwith "Hash token is not a valid ID selector"
        | TLBracket ->
            // Attribute selector following element/class/id
            cssAdvanceToken state |> ignore
            let (attrName, op, value) = parseAttributeSelector state
            selector <- WithAttribute (selector, attrName, op, value)
        | TDoubleColon ->
            cssAdvanceToken state |> ignore
            match cssPeekToken state with
            | TIdent name ->
                cssAdvanceToken state |> ignore
                if lowerAscii name = "slotted" && (match cssPeekToken state with TLParen -> true | _ -> false) then
                    cssAdvanceToken state |> ignore
                    match parseSelectorArgumentList state with
                    | [ argument ] -> selector <- WithPseudoElement (selector, Slotted argument)
                    | _ -> selector <- WithPseudoElement (selector, UnknownPseudoElement "slotted")
                else
                    selector <- WithPseudoElement (selector, parsePseudoElement name)
            | _ -> failwith "Expected pseudo-element name after '::'"
        | TColon ->
            cssAdvanceToken state |> ignore
            match cssPeekToken state with
            | TIdent name ->
                cssAdvanceToken state |> ignore
                // Check for functional pseudo-class like nth-child(...), not(...)
                if name = "nth-child" || name = "nth-last-child" || name = "nth-of-type" || name = "nth-last-of-type" then
                    selector <- WithPseudoClass (selector, parseNthPseudoClass state name)
                elif name = "not" then
                    selector <- WithPseudoClass (selector, parseNotPseudoClass state)
                elif name = "is" || name = "where" || name = "has" then
                    selector <- WithPseudoClass (selector, parseSelectorListPseudoClass state name)
                elif name = "lang" then
                    selector <- WithPseudoClass (selector, parseLangPseudoClass state)
                elif (name = "host" || name = "host-context") && (match cssPeekToken state with TLParen -> true | _ -> false) then
                    cssAdvanceToken state |> ignore
                    match parseSelectorArgumentList state with
                    | arg :: _ -> selector <- WithPseudoClass (selector, (if name = "host" then HostFn arg else HostContext arg))
                    | [] -> selector <- WithPseudoClass (selector, UnknownPseudo name)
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
    | TIdent _ | THash (_, true) | TDot | TStar | TLBracket | TColon | TDoubleColon -> true
    | _ -> false

and private parseCompoundSelector state =
    // Parse a simple selector, then check for combinators.
    // TWhitespace tokens distinguish descendant combinators (li .link)
    // from compound selectors (li.link) which are handled by parseSimpleSelector.
    let rec loop left =
        // Consume any whitespace, tracking whether we saw it
        let hadWhitespace =
            if cssAtWhitespace state then
                while cssAtWhitespace state do
                    cssAdvanceToken state |> ignore
                true
            else
                false
        match cssPeekToken state with
        | TGt ->
            cssAdvanceToken state |> ignore
            skipWS state
            let right = parseSimpleSelector state
            loop (Combined (left, Child, right))
        | TPlus ->
            cssAdvanceToken state |> ignore
            skipWS state
            let right = parseSimpleSelector state
            loop (Combined (left, AdjacentSibling, right))
        | TTilde ->
            cssAdvanceToken state |> ignore
            skipWS state
            let right = parseSimpleSelector state
            loop (Combined (left, GeneralSibling, right))
        | tok when isSelectorStart tok && hadWhitespace ->
            // Whitespace before a selector-start token = descendant combinator
            let right = parseSimpleSelector state
            loop (Combined (left, Descendant, right))
        | _ -> left

    skipWS state
    let first = parseSimpleSelector state
    loop first

and private parseSelectorList state =
    let selectors = ResizeArray<Selector>()
    skipWS state
    let mutable cont = true
    while cont && not (cssAtLBrace state) && not (cssAtEof state) && not (cssParserAtEnd state) do
        selectors.Add(parseCompoundSelector state)
        skipWS state
        if cssAtComma state then
            cssAdvanceToken state |> ignore
            skipWS state
        else
            cont <- false
    List.ofSeq selectors

and private parseDeclaration state =
    skipWS state
    match cssPeekToken state with
    | TIdent prop ->
        cssAdvanceToken state |> ignore
        skipWS state
        cssExpectColon state
        let valueTokens = ResizeArray<Token>()
        let mutable tokenCount = 0
        while not (cssAtSemi state) && not (cssAtRBrace state) && not (cssAtEof state) do
            valueTokens.Add(cssAdvanceToken state)
            tokenCount <- tokenCount + 1
        let isImportant = function
            | TIdent text -> text.Equals("important", System.StringComparison.OrdinalIgnoreCase)
            | _ -> false
        // Detect !important: last two tokens would be TExclamation, TIdent "important"
        let mutable last = tokenCount - 1
        while last >= 0 && valueTokens.[last] = TWhitespace do
            last <- last - 1
        let mutable important = false
        let mutable cleanEnd = last
        if last >= 1 && isImportant valueTokens.[last] && valueTokens.[last - 1] = TExclamation then
            important <- true
            cleanEnd <- last - 2
        elif last >= 2 && isImportant valueTokens.[last] && valueTokens.[last - 1] = TWhitespace && valueTokens.[last - 2] = TExclamation then
            important <- true
            cleanEnd <- last - 3
        let isCustom = prop.StartsWith("--")
        let cleanTokens = ResizeArray<Token>()
        for idx in 0 .. cleanEnd do
            let token = valueTokens.[idx]
            match token with
            | TUrl (source, address) when not isCustom && not (source.StartsWith("url(")) ->
                cleanTokens.Add(TUrl ("url" + source.Substring(source.IndexOf('(')), address))
            | _ -> cleanTokens.Add token
        // Build the CSS Syntax-3 component-value tree and serialize it faithfully — this
        // preserves the author's whitespace and signed dimensions instead of the old
        // heuristic restringify (which produced `translate(-5px,  -5px)` and broke `14px/1.5`).
        let componentValues = parseComponentValues (List.ofSeq cleanTokens)
        let valueStr = (serializeComponentValues componentValues).Trim()
        cssMatchSemi state |> ignore
        // Custom properties (CSS Variables): names are case-SENSITIVE (--Foo ≠ --foo) and the
        // value is an arbitrary token stream preserved verbatim (not parsed/typed/lowercased) —
        // it is parsed only at var() substitution time. Regular properties are ASCII-lowercased
        // and typed as before.
        if isCustom then
            if cleanTokens |> Seq.exists (function TUrl (_, None) -> true | _ -> false) then
                { Property = ""; Value = Keyword ""; Important = false }
            else { Property = prop; Value = Keyword valueStr; Important = important }
        else
            let property = prop.ToLowerInvariant()
            let componentValues = normalizeComponents property componentValues
            let value =
                if property = "grid-template-areas" then
                    let mutable first = 0
                    let mutable finish = cleanTokens.Count - 1
                    while first <= finish && cleanTokens.[first] = TWhitespace do first <- first + 1
                    while finish > first && cleanTokens.[finish] = TWhitespace do finish <- finish - 1
                    match if first = finish then cleanTokens.[first] else TEof with
                    | TIdent name -> Keyword (name.ToLowerInvariant())
                    | _ ->
                        // Preserve row boundaries and escapes for the grid-area grammar.
                        let text = cleanTokens |> Seq.map selectorTokenText |> String.concat ""
                        parseValue text
                else parseValueFromComponents componentValues
            if property = "scrollbar-width" then
                match value with
                | Keyword ("auto" | "thin" | "none" | "inherit" | "initial" | "unset" | "revert" | "revert-layer") ->
                    { Property = property; Value = value; Important = important }
                | Unresolved _ -> { Property = property; Value = value; Important = important }
                | _ -> { Property = ""; Value = value; Important = false }
            else { Property = property; Value = value; Important = important }
    | _ ->
        // Skip unknown token in declaration block (error recovery)
        while not (cssAtSemi state) && not (cssAtRBrace state) && not (cssAtEof state) do
            cssAdvanceToken state |> ignore
        cssMatchSemi state |> ignore
        { Property = ""; Value = Keyword ""; Important = false }

and private parseDeclarations state =
    let declarations = ResizeArray()
    skipWS state
    while not (cssAtRBrace state) && not (cssAtEof state) && not (cssParserAtEnd state) do
        let posBefore = state.Pos
        let declaration = parseDeclaration state
        if declaration.Property <> "" then
            declarations.Add(declaration)
        if state.Pos = posBefore then
            cssAdvanceToken state |> ignore
        skipWS state
    List.ofSeq declarations

and private parseRule state : Rule =
    let selectors = parseSelectorList state
    skipWS state
    cssExpectLBrace state
    let declarations = parseDeclarations state
    skipWS state
    cssExpectRBrace state
    { Rule.Selectors = selectors; Rule.Declarations = declarations }

/// Parse a style rule's body, returning (declarations, nested at-rules).
/// Supports CSS Nesting Module Level 1 for the common Tailwind v4 pattern:
///   .foo { @media (...) { decls } }
/// becomes equivalent to:
///   @media (...) { .foo { decls } }
/// More complex nesting (& selectors, selector-only nesting) is not yet
/// covered — those declarations are silently lost as today.
and private parseRuleBodyWithNesting state : Declaration list * StyleSheetItem list =
    let decls = ResizeArray<Declaration>()
    let nested = ResizeArray<StyleSheetItem>()
    let mutable cont = true
    while cont do
        skipWS state
        match ParserCombinators.peek state with
        | Some TRBrace -> cont <- false
        | Some TEof -> cont <- false
        | Some (TAtKeyword "media") ->
            // Nested @media inside a style rule contains bare declarations
            // (Tailwind v4 pattern). Parse the query, then declarations, and
            // synthesize a MediaRule whose single inner rule has empty
            // selectors — parseRuleAllowNesting fills them in with the
            // outer rule's selectors.
            ParserCombinators.advance state |> ignore
            skipWS state
            let mutable qTokens = []
            while not (check state TLBrace) && not (check state TEof) do
                match ParserCombinators.advance state with
                | Some tok -> qTokens <- tok :: qTokens
                | None -> ()
            let query = mediaQueryText (List.rev qTokens)
            expect state TLBrace
            // Recursively allow nesting inside the @media body so patterns
            // like `.foo { @media (...) { :where(& > X) { decls } } }` work.
            let (innerDecls, innerNested) = parseRuleBodyWithNesting state
            skipWS state
            expect state TRBrace
            let items = ResizeArray<StyleSheetItem>()
            if not (List.isEmpty innerDecls) then
                items.Add(NormalRule { Selectors = []; Declarations = innerDecls })
            for n in innerNested do items.Add(n)
            nested.Add(MediaRule { Query = query.Trim(); Items = List.ofSeq items })
        | Some (TAtKeyword _) ->
            match parseStyleSheetItem state with
            | Some item -> nested.Add(item)
            | None -> ()
        | Some t when looksLikeNestedSelector state t ->
            // Nested style rule (CSS Nesting Module Level 1). Capture the
            // selector tokens to a string, substitute `&` with `OUTER`
            // placeholder (parseRuleAllowNesting fills it in), then parse
            // declarations. We synthesize a NormalRule with the substituted
            // selector parsed back as a Selector.
            let selStr = readSelectorTokens state
            expect state TLBrace
            let innerDecls = parseDeclarations state
            skipWS state
            expect state TRBrace
            nested.Add(NestedSelectorRule (selStr, innerDecls))
        | _ ->
            let d = parseDeclaration state
            if d.Property <> "" then decls.Add(d)
    (List.ofSeq decls, List.ofSeq nested)

and private hasOpenBraceBeforeDeclEnd (state: ParserState<Token>) : bool =
    let savedPos = state.Pos
    let mutable parenDepth = 0
    let mutable bracketDepth = 0
    let mutable found = false
    let mutable doneScan = false
    while not doneScan && not (cssParserAtEnd state) do
        match cssAdvanceToken state with
        | TEof -> doneScan <- true
        | TLParen -> parenDepth <- parenDepth + 1
        | TRParen when parenDepth > 0 -> parenDepth <- parenDepth - 1
        | TLBracket -> bracketDepth <- bracketDepth + 1
        | TRBracket when bracketDepth > 0 -> bracketDepth <- bracketDepth - 1
        | TLBrace when parenDepth = 0 && bracketDepth = 0 ->
            found <- true
            doneScan <- true
        | (TSemi | TRBrace) when parenDepth = 0 && bracketDepth = 0 ->
            doneScan <- true
        | _ -> ()
    state.Pos <- savedPos
    found

/// Decide if the current token starts a nested selector rather than a
/// declaration. Declarations begin with an ident followed by `:` (the
/// property/value colon). Nested selectors begin with `:`, `.`, `#`,
/// `[`, `&`, `*`, or an ident followed by something other than `:`.
and private looksLikeNestedSelector state tok =
    match tok with
    | TColon -> hasOpenBraceBeforeDeclEnd state     // :where(...), :is(...), :hover, etc.
    | TDot -> hasOpenBraceBeforeDeclEnd state       // .child
    | THash (_, true) -> hasOpenBraceBeforeDeclEnd state    // #id
    | TStar -> hasOpenBraceBeforeDeclEnd state      // * (must not swallow IE7 *prop: val;)
    | TIdent "&" -> hasOpenBraceBeforeDeclEnd state // & nesting marker
    | TIdent _ ->
        // Look ahead one (skipping whitespace) to see if it's a `:` (decl)
        // or `{` / space-before-token (selector). For now, treat plain
        // identifiers as declarations; nested type selectors are rare in
        // Tailwind output.
        false
    | _ -> false

/// Capture raw selector text from the current position up to (but not
/// consuming) the opening `{`. Reconstructs a CSS string from token form.
and private readSelectorTokens state : string =
    let sb = System.Text.StringBuilder()
    let mutable depth = 0
    let mutable cont = true
    while cont do
        match ParserCombinators.peek state with
        | None | Some TEof -> cont <- false
        | Some TLBrace when depth = 0 -> cont <- false
        | Some tok ->
            ParserCombinators.advance state |> ignore
            match tok with
            | TIdent s -> sb.Append(s) |> ignore
            | THash (h, _) -> sb.Append('#').Append(h) |> ignore
            | TDot -> sb.Append('.') |> ignore
            | TStar -> sb.Append('*') |> ignore
            | TColon -> sb.Append(':') |> ignore
            | TDoubleColon -> sb.Append("::") |> ignore
            | TComma -> sb.Append(',') |> ignore
            | TGt -> sb.Append('>') |> ignore
            | TPlus -> sb.Append('+') |> ignore
            | TTilde -> sb.Append('~') |> ignore
            | TLParen ->
                sb.Append('(') |> ignore
                depth <- depth + 1
            | TRParen ->
                sb.Append(')') |> ignore
                if depth > 0 then depth <- depth - 1
            | TLBracket -> sb.Append('[') |> ignore
            | TRBracket -> sb.Append(']') |> ignore
            | TWhitespace -> sb.Append(' ') |> ignore
            | TString s -> sb.Append('"').Append(s).Append('"') |> ignore
            | _ -> ()
    sb.ToString().Trim()

/// Parse a rule potentially containing nested at-rules. Returns the outer
/// rule (with non-nested decls) plus any nested at-rules with the outer
/// selector applied to their inner items.
and private parseRuleAllowNesting state : Rule * StyleSheetItem list =
    let selectors = parseSelectorList state
    skipWS state
    expect state TLBrace
    let (decls, nested) = parseRuleBodyWithNesting state
    skipWS state
    expect state TRBrace
    let outer = { Rule.Selectors = selectors; Rule.Declarations = decls }
    if List.isEmpty nested then
        (outer, [])
    else
        // Serialize the outer selectors to a string for `&` substitution.
        let outerSelectorString =
            lazy (
                selectors
                |> List.map serializeSelector
                |> String.concat ", ")
        let substituteAmp (s: string) =
            // Replace standalone `&` with the outer selector. We don't handle the
            // edge case of `&-suffix` (would need word-boundary parsing).
            s.Replace("&", outerSelectorString.Value)
        let parseSubstituted (s: string) =
            try
                let tokens = tokenize s
                let st = create tokens
                let sels = parseSelectorList st
                sels
            with
            | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
            | _ -> []
        // Lift nested at-rules and nested selector rules to top-level items.
        let liftedItems =
            nested |> List.collect (fun item ->
                match item with
                | MediaRule mr ->
                    let wrapped =
                        mr.Items |> List.map (fun inner ->
                            match inner with
                            | NormalRule r -> NormalRule { r with Selectors = selectors }
                            | NestedSelectorRule (selStr, innerDecls) ->
                                let subst = substituteAmp selStr
                                NormalRule { Selectors = parseSubstituted subst; Declarations = innerDecls }
                            | other -> other)
                    [MediaRule { mr with Items = wrapped }]
                | SupportsRule sr ->
                    let wrapped =
                        sr.Items |> List.map (fun inner ->
                            match inner with
                            | NormalRule r -> NormalRule { r with Selectors = selectors }
                            | NestedSelectorRule (selStr, innerDecls) ->
                                let subst = substituteAmp selStr
                                NormalRule { Selectors = parseSubstituted subst; Declarations = innerDecls }
                            | other -> other)
                    [SupportsRule { sr with Items = wrapped }]
                | NestedSelectorRule (selStr, innerDecls) ->
                    let subst = substituteAmp selStr
                    [NormalRule { Selectors = parseSubstituted subst; Declarations = innerDecls }]
                | other -> [other])
        (outer, liftedItems)

/// Serialize a Selector back to a CSS string (round-tripping for `&` substitution).
and private serializeSelector (sel: Selector) : string =
    let rec go s =
        match s with
        | Universal -> "*"
        | Element name -> name
        | Class name -> "." + name
        | Id id -> "#" + id
        | WithPseudoClass (inner, pc) ->
            go inner + ":" + serializePseudoClass pc
        | Compound (a, b) -> go a + go b
        | Combined (a, c, b) ->
            let combStr =
                match c with
                | Descendant -> " "
                | Child -> " > "
                | AdjacentSibling -> " + "
                | GeneralSibling -> " ~ "
            go a + combStr + go b
        | Attribute (name, _, _) -> "[" + name + "]"  // simplified
        | WithAttribute (inner, name, _, _) -> go inner + "[" + name + "]"
        | WithPseudoElement (inner, _) -> go inner  // skip pseudo-element for & substitution
    go sel

and private serializePseudoClass pc =
    match pc with
    | Hover -> "hover"
    | Focus -> "focus"
    | Active -> "active"
    | _ -> ""

and private skipUntil state endTok =
    // Track nesting of {}, (), and [] so the terminator (`;`/`}`) is only honored at
    // the top level — a `;` inside `(…)`/`[…]`/`{…}` does not end the at-rule.
    let rec loop depth =
        match cssPeekToken state with
        | TEof -> ()
        | (TLBrace | TLParen | TLBracket) ->
            cssAdvanceToken state |> ignore
            loop (depth + 1)
        | tok when cssTokenEquals tok endTok && depth = 0 ->
            cssAdvanceToken state |> ignore
        | ((TRBrace | TRParen | TRBracket)) when depth > 0 ->
            cssAdvanceToken state |> ignore
            loop (depth - 1)
        | _ ->
            cssAdvanceToken state |> ignore
            loop depth
    loop 0

and private skipUnknownAtRule state =
    let rec loop depth =
        match cssPeekToken state with
        | TEof -> ()
        | TSemi when depth = 0 ->
            cssAdvanceToken state |> ignore
        | TLBrace when depth = 0 ->
            cssAdvanceToken state |> ignore
            skipUntil state TRBrace
        | (TLBrace | TLParen | TLBracket) ->
            cssAdvanceToken state |> ignore
            loop (depth + 1)
        | (TRBrace | TRParen | TRBracket) when depth > 0 ->
            cssAdvanceToken state |> ignore
            loop (depth - 1)
        | _ ->
            cssAdvanceToken state |> ignore
            loop depth
    loop 0

and private parseMediaRule state =
    // Read query until {
    let queryTokens = ResizeArray<Token>()
    while not (cssAtLBrace state) && not (cssAtEof state) do
        queryTokens.Add(cssAdvanceToken state)
    let query = mediaQueryText (List.ofSeq queryTokens)

    cssExpectLBrace state
    // Parse items inside @media block using the same top-level parser,
    // so nested @media and other @-rules are handled recursively.
    let items = ResizeArray<StyleSheetItem>()
    skipWS state
    while not (cssAtRBrace state) && not (cssAtEof state) && not (cssParserAtEnd state) do
        let posBefore = state.Pos
        try
            match parseStyleSheetItem state with
            | Some item -> items.Add(item)
            | None -> ()
        with
        | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
        | _ ->
            // Error recovery: skip one rule
            cssRecoverRule state false
        // Ensure progress
        if state.Pos = posBefore then
            cssAdvanceToken state |> ignore
        skipWS state
    cssExpectRBrace state

    MediaRule { MediaRule.Query = query.Trim(); Items = List.ofSeq items }

and private parseBlockItems state =
    let items = ResizeArray<StyleSheetItem>()
    skipWS state
    while not (cssAtRBrace state) && not (cssAtEof state) && not (cssParserAtEnd state) do
        let posBefore = state.Pos
        try
            match parseStyleSheetItem state with
            | Some item -> items.Add(item)
            | None -> ()
            // Drain nested rules surfaced from inside a style rule.
            if pendingNestedItems.Count > 0 then
                for n in pendingNestedItems do items.Add(n)
                pendingNestedItems.Clear()
        with
        | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
        | _ ->
            cssRecoverRule state false
        if state.Pos = posBefore then
            cssAdvanceToken state |> ignore
        skipWS state
    cssExpectRBrace state
    List.ofSeq items

and private parseSupportsRule state =
    skipWS state
    // Read condition tokens until '{'
    let tokenText = function
        | TIdent s -> s
        | TUrl (source, _) -> source
        | THash (h, _) -> "#" + h
        | TNumber (_, raw) -> raw
        | TDot -> "."
        | TStar -> "*"
        | TComma -> ","
        | TLParen -> "("
        | TRParen -> ")"
        | TLBracket -> "["
        | TRBracket -> "]"
        | TEquals -> "="
        | TCaretEquals -> "^="
        | TDollarEquals -> "$="
        | TStarEquals -> "*="
        | TPipeEquals -> "|="
        | TTildeEquals -> "~="
        | TDelim d -> d
        | TColon -> ":"
        | TDoubleColon -> "::"
        | TSemi -> ";"
        | TString s -> "\"" + s + "\""
        | TGt -> ">"
        | TPlus -> "+"
        | TTilde -> "~"
        | TMinus -> "-"
        | TSlash -> "/"
        | TPercent -> "%"
        | TWhitespace -> " "
        | TExclamation -> "!"
        | TAtKeyword s -> "@" + s
        | _ -> ""
    let sb = System.Text.StringBuilder()
    while not (cssAtLBrace state) && not (cssAtEof state) do
        sb.Append(tokenText (cssAdvanceToken state)) |> ignore
    cssExpectLBrace state
    let items = parseBlockItems state
    SupportsRule { Condition = sb.ToString().Trim(); Items = items }

and private parseFontFaceRule state =
    skipWS state
    cssExpectLBrace state
    let decls = parseDeclarations state
    skipWS state
    cssExpectRBrace state
    FontFaceRule { Declarations = decls }

and private parsePropertyRule state =
    skipWS state
    match cssPeekToken state with
    | TIdent name when name.StartsWith("--") ->
        cssAdvanceToken state |> ignore
        skipWS state
        cssExpectLBrace state
        let decls = parseDeclarations state
        skipWS state
        cssExpectRBrace state
        let rule: PropertyRule = { Name = name; Declarations = decls }
        rule
    | _ ->
        cssRecoverRule state true
        let rule: PropertyRule = { Name = ""; Declarations = [] }
        rule

and private importPreludeTokenText = function
    | TIdent s -> s
    | TUrl (source, _) -> source
    | THash (h, _) -> "#" + h
    | TNumber (_, raw) -> raw
    | TDot -> "."
    | TStar -> "*"
    | TComma -> ","
    | TLParen -> "("
    | TRParen -> ")"
    | TLBracket -> "["
    | TRBracket -> "]"
    | TEquals -> "="
    | TCaretEquals -> "^="
    | TDollarEquals -> "$="
    | TStarEquals -> "*="
    | TPipeEquals -> "|="
    | TTildeEquals -> "~="
    | TColon -> ":"
    | TDoubleColon -> "::"
    | TString s -> "\"" + s + "\""
    | TGt -> ">"
    | TPlus -> "+"
    | TTilde -> "~"
    | TMinus -> "-"
    | TSlash -> "/"
    | TPercent -> "%"
    | TWhitespace -> " "
    | TExclamation -> "!"
    | TDelim d -> d
    | _ -> ""

and private parseImportLayerClause state =
    skipWS state
    match cssPeekToken state with
    | TIdent ident when ident = "layer" ->
        cssAdvanceToken state |> ignore
        skipWS state
        match cssPeekToken state with
        | TLParen ->
            cssAdvanceToken state |> ignore
            let sb = System.Text.StringBuilder()
            while not (cssAtRParen state) && not (cssAtSemi state) && not (cssAtEof state) do
                sb.Append(importPreludeTokenText (cssAdvanceToken state)) |> ignore
            if cssAtRParen state then cssAdvanceToken state |> ignore
            let name = sb.ToString().Trim()
            if name = "" then Some AnonymousImportLayer else Some (NamedImportLayer name)
        | _ ->
            Some AnonymousImportLayer
    | _ -> None

and private parseImportMediaQuery state =
    skipWS state
    let sb = System.Text.StringBuilder()
    while not (cssAtSemi state) && not (cssAtEof state) do
        sb.Append(importPreludeTokenText (cssAdvanceToken state)) |> ignore
    let media = sb.ToString().Trim()
    if media = "" then None else Some media

and private parseLayerRule state =
    skipWS state
    // Parse the (possibly comma-separated) layer name list. A block form
    // (@layer name { ... }) has at most one name; statement form
    // (@layer a, b, c;) declares an ordering across several names.
    let names = ResizeArray<string>()
    let parseLayerName () =
        skipWS state
        match cssPeekToken state with
        | TIdent first ->
            cssAdvanceToken state |> ignore
            let parts = ResizeArray<string>()
            parts.Add first
            let mutable valid = true
            let mutable parsingParts = true
            while valid && parsingParts do
                match cssPeekToken state with
                | TDot ->
                    cssAdvanceToken state |> ignore
                    match cssPeekToken state with
                    | TIdent part ->
                        cssAdvanceToken state |> ignore
                        parts.Add part
                    | _ ->
                        valid <- false
                | _ ->
                    parsingParts <- false
            if valid then Some (String.concat "." (Seq.toList parts)), false else None, true
        | _ -> None, false
    let mutable invalidName = false
    let mutable parsing = true
    while parsing do
        match parseLayerName () with
        | Some n, false ->
            names.Add n
            skipWS state
            match cssPeekToken state with
            | TComma -> cssAdvanceToken state |> ignore
            | _ -> parsing <- false
        | None, true ->
            invalidName <- true
            parsing <- false
        | None, false ->
            parsing <- false
        | Some _, true ->
            invalidName <- true
            parsing <- false
    skipWS state
    if invalidName then
        skipUntil state TSemi
        None
    else
        match cssPeekToken state with
        | TLBrace ->
            cssExpectLBrace state
            let items = parseBlockItems state
            let name = if names.Count > 0 then Some names.[0] else None
            Some (LayerRule { Name = name; Items = items })
        | TSemi ->
            cssAdvanceToken state |> ignore
            // Statement form: an ordering declaration. Retain the names so the
            // cascade can pre-register layer precedence (CSS Cascade §6.4.1).
            if names.Count > 0 then Some (LayerStatement (List.ofSeq names)) else None
        | _ ->
            // Skip to next semicolon or brace block
            skipUntil state TSemi
            None

and private parseContainerRule state =
    skipWS state
    let mutable query = ""
    let mutable queryFirst = true
    while not (cssAtLBrace state) && not (cssAtEof state) do
        let part =
            match cssAdvanceToken state with
            | TIdent s -> s
            | TNumber (_, raw) -> raw
            | TColon -> ":"
            | TGt -> ">"  // bare `>` in a container range, e.g. (width > 400px)
            | TLParen -> "("
            | TRParen -> ")"
            | TString s -> s
            | _ -> ""
        if part <> "" then
            if queryFirst then
                query <- part
                queryFirst <- false
            else
                query <- query + " " + part
    cssExpectLBrace state
    let items = parseBlockItems state
    ContainerRule { ContainerRule.Query = query.Trim(); Items = items }

and private parseKeyframesRule state =
    skipWS state
    let name =
        match cssAdvanceToken state with
        | TIdent s -> s
        | TString s -> s
        | _ -> ""
    skipWS state
    cssExpectLBrace state
    let keyframes = ResizeArray()
    while not (cssAtRBrace state) && not (cssAtEof state) && not (cssParserAtEnd state) do
        let posBefore = state.Pos
        skipWS state
        let mutable selectors = []
        while not (cssAtLBrace state) && not (cssAtEof state) && not (cssAtRBrace state) do
            match cssPeekToken state with
            | TIdent "from" ->
                cssAdvanceToken state |> ignore
                selectors <- From :: selectors
            | TIdent "to" ->
                cssAdvanceToken state |> ignore
                selectors <- To :: selectors
            | TNumber (n, _) ->
                cssAdvanceToken state |> ignore
                cssMatchTok state TPercent |> ignore
                selectors <- Percentage n :: selectors
            | TComma ->
                cssAdvanceToken state |> ignore
            | _ ->
                cssAdvanceToken state |> ignore
        if cssAtLBrace state then
            cssExpectLBrace state
            let decls = parseDeclarations state
            skipWS state
            cssExpectRBrace state
            let keyframe = { Selectors = List.rev selectors; Declarations = decls }
            if not keyframe.Selectors.IsEmpty then
                keyframes.Add(keyframe)
        if state.Pos = posBefore then
            cssAdvanceToken state |> ignore
        skipWS state
    skipWS state
    cssExpectRBrace state
    KeyframesRule { Name = name; Keyframes = List.ofSeq keyframes }

and private parseStyleSheetItem state =
    skipWS state
    match cssPeekToken state with
    | TCDO | TCDC ->
        // CSS Syntax: top-level legacy HTML comment guards are ignored so
        // <style><!-- ... --></style> preserves the rules inside.
        cssAdvanceToken state |> ignore
        None
    | TAtKeyword "media" ->
        cssAdvanceToken state |> ignore
        Some (parseMediaRule state)
    | TAtKeyword "keyframes" | TAtKeyword "-webkit-keyframes" ->
        cssAdvanceToken state |> ignore
        Some (parseKeyframesRule state)
    | TAtKeyword "supports" ->
        cssAdvanceToken state |> ignore
        Some (parseSupportsRule state)
    | TAtKeyword "font-face" ->
        cssAdvanceToken state |> ignore
        Some (parseFontFaceRule state)
    | TAtKeyword "property" ->
        cssAdvanceToken state |> ignore
        let rule: PropertyRule = parsePropertyRule state
        if rule.Name = "" then None else Some (PropertyRule rule)
    | TAtKeyword "layer" ->
        cssAdvanceToken state |> ignore
        parseLayerRule state
    | TAtKeyword "container" ->
        cssAdvanceToken state |> ignore
        Some (parseContainerRule state)
    | TAtKeyword "import" ->
        cssAdvanceToken state |> ignore
        skipWS state
        // Extract a decoded address from @import url("...") or @import "...".
        let mutable url = ""
        match cssPeekToken state with
        | TString s ->
            url <- s
            cssAdvanceToken state |> ignore
        | TUrl (_, Some address) ->
            url <- address
            cssAdvanceToken state |> ignore
        | _ -> ()
        let importLayer = parseImportLayerClause state
        let mediaQuery = parseImportMediaQuery state
        if cssAtSemi state then cssAdvanceToken state |> ignore
        if url <> "" then
            Some (ImportRule { Url = url; Layer = importLayer; MediaQuery = mediaQuery })
        else
            None
    | TAtKeyword name ->
        // Skip other @-rules
        cssAdvanceToken state |> ignore
        // @charset, @namespace are semicolon-terminated (no block)
        // Other at-rules are brace-terminated
        match name with
        | "charset" | "namespace" ->
            skipUntil state TSemi
        | _ ->
            skipUnknownAtRule state
        None
    | TRBrace ->
        // Stray closing brace at top level — consume it to avoid infinite loop
        cssAdvanceToken state |> ignore
        None
    | TEof ->
        None
    | _ ->
        let (outer, nested) = parseRuleAllowNesting state
        for n in nested do pendingNestedItems.Add(n)
        Some (NormalRule outer)

/// Side-channel for nested rules surfaced by parseRuleAllowNesting.
/// parseStyleSheetItem appends; callers (parseStyleSheet, parseBlockItems,
/// parseMediaRule body, etc.) drain after each item.
and private pendingNestedItems : ResizeArray<StyleSheetItem> = ResizeArray()

/// Compact diagnostic label, not CSS for reparsing. The rule order and arm
/// ordinal distinguish labels that omit an attribute value or pseudo argument.
let rec selectorProfileLabel sel =
    let group inner name args =
        selectorProfileLabel inner + ":" + name + "(" + (args |> List.map selectorProfileLabel |> String.concat ",") + ")"
    match sel with
    | WithPseudoClass (inner, Where args) -> group inner "where" args
    | WithPseudoClass (inner, Is args) -> group inner "is" args
    | WithPseudoClass (inner, Not args) -> group inner "not" args
    | WithPseudoClass (inner, Root) -> selectorProfileLabel inner + ":root"
    | WithPseudoElement (inner, Before) -> selectorProfileLabel inner + "::before"
    | WithPseudoElement (inner, After) -> selectorProfileLabel inner + "::after"
    | WithPseudoElement (inner, Backdrop) -> selectorProfileLabel inner + "::backdrop"
    | WithPseudoElement (inner, WebKitScrollbar) -> selectorProfileLabel inner + "::-webkit-scrollbar"
    | WithPseudoElement (inner, Placeholder) -> selectorProfileLabel inner + "::placeholder"
    | WithPseudoElement (inner, Slotted argument) -> selectorProfileLabel inner + "::slotted(" + selectorProfileLabel argument + ")"
    | WithPseudoElement (inner, UnknownPseudoElement s) -> selectorProfileLabel inner + "::" + s
    | _ -> serializeSelector sel

let tryParseSelectorList (selectorText: string) : Selector list option =
    try
        let state = createTokenState selectorText
        skipWS state
        let selectors = parseSelectorList state
        skipWS state
        if selectors.IsEmpty || not (cssParserAtEnd state || cssAtEof state) then None else Some selectors
    with
    | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
    | _ ->
        None

let isValidSelectorList (selectorText: string) : bool =
    tryParseSelectorList selectorText |> Option.isSome

let parseFirstItemBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    match parseStyleSheetItem state with
    | Some _ -> 1
    | None -> 0

let firstAtKeywordPayloadLengthBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    match ParserCombinators.peek state with
    | Some (TAtKeyword name) -> name.Length
    | Some _ -> -1
    | None -> -2

let firstAtKeywordEqualsMediaBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    match ParserCombinators.peek state with
    | Some (TAtKeyword name) ->
        if name = "media" then 1 else 0
    | Some _ -> -1
    | None -> -2

let firstAtKeywordMediaPatternBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    match ParserCombinators.peek state with
    | Some (TAtKeyword "media") -> 1
    | Some (TAtKeyword _) -> 2
    | Some _ -> 3
    | None -> 4

let peekFirstTokenBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    match ParserCombinators.peek state with
    | Some (TIdent _) -> 11
    | Some (TAtKeyword _) -> 12
    | Some _ -> 13
    | None -> 14

let parseSimpleSelectorBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSimpleSelector state |> ignore
    state.Pos

let parseSelectorListBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    let selectors = parseSelectorList state
    selectors.Length

let parseSelectorListPosBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    state.Pos

let parseSelectorListNextTokenBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    tokenKindBenchmarkCode (cssPeekToken state)

let parseSelectorListAtLBraceBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    if cssAtLBrace state then 1 else 0

let parseAttributeStringSelectorPosBenchmarkShape (_css: string) =
    let state = createTokenState "[data-kind=\"3\"]"
    expect state TLBracket
    parseAttributeSelector state |> ignore
    state.Pos

let parseRuleHeaderBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    state.Pos

let parseDeclarationsBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    let declarations = parseDeclarations state
    declarations.Length

let parseFirstDeclarationPosBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    parseDeclaration state |> ignore
    state.Pos

let parseFirstDeclarationPropertyBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    let declaration = parseDeclaration state
    declaration.Property.Length

let parseManyDeclarationsBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    let declarations = manyUntil state TRBrace parseDeclaration
    declarations.Length

let parseManualDeclarationsBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    let mutable count = 0
    while not (cssAtRBrace state) && not (cssAtEof state) && not (cssParserAtEnd state) do
        let posBefore = state.Pos
        parseDeclaration state |> ignore
        count <- count + 1
        if state.Pos = posBefore then
            cssAdvanceToken state |> ignore
    count

let scanDeclarationTokensBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    let mutable count = 0
    while not (cssAtRBrace state) && not (cssAtEof state) && not (cssParserAtEnd state) do
        cssAdvanceToken state |> ignore
        count <- count + 1
    count

let parseSecondDeclarationPropertyBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    parseDeclaration state |> ignore
    let declaration = parseDeclaration state
    declaration.Property.Length

let parseSecondDeclarationPosBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    parseDeclaration state |> ignore
    parseDeclaration state |> ignore
    state.Pos

let parseThirdDeclarationPropertyBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    parseDeclaration state |> ignore
    parseDeclaration state |> ignore
    let declaration = parseDeclaration state
    declaration.Property.Length

let parseFourthDeclarationPropertyBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    parseDeclaration state |> ignore
    parseDeclaration state |> ignore
    parseDeclaration state |> ignore
    let declaration = parseDeclaration state
    declaration.Property.Length

let parseFourDeclarationsPropertySumBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseSelectorList state |> ignore
    skipWS state
    cssExpectLBrace state
    let d1 = parseDeclaration state
    let d2 = parseDeclaration state
    let d3 = parseDeclaration state
    let d4 = parseDeclaration state
    d1.Property.Length + d2.Property.Length + d3.Property.Length + d4.Property.Length

let splitGradientPartsBenchmarkShape (_css: string) =
    let parts = splitTopLevelCommas "to right, red 0%, blue 100%"
    parts.Length

let parseGradientStopsBenchmarkShape (_css: string) =
    let stops = parseGradientStops "red 0%, blue 100%"
    stops.Length

let parseColorValueBenchmarkShape (_css: string) =
    match parseColorValue "red" with
    | Some _ -> 1
    | None -> 0

let addGradientStopRecordBenchmarkShape (_css: string) =
    let stops = ResizeArray()
    stops.Add({ Color = (255uy, 0uy, 0uy, 255uy); Position = None; PositionPx = None; InterpolationHint = None })
    stops.Count

let parseGradientStopColorCountBenchmarkShape (_css: string) =
    let parts = splitTopLevelCommas "red 0%, blue 100%"
    let mutable count = 0
    let mutable idx = 0
    while idx < parts.Length do
        let part = parts.[idx]
        let rawWords = part.Split(' ')
        let mutable firstWord = ""
        let mutable wordIdx = 0
        let mutable found = false
        while wordIdx < rawWords.Length && not found do
            let word = rawWords.[wordIdx]
            if word.Length > 0 then
                firstWord <- word
                found <- true
            wordIdx <- wordIdx + 1
        if found then
            match parseColorValue firstWord with
            | Some _ -> count <- count + 1
            | None -> ()
        idx <- idx + 1
    count

let parseLinearGradientBenchmarkShape (_css: string) =
    match parseLinearGradient "linear-gradient(to right, red 0%, blue 100%)" false with
    | Some _ -> 1
    | None -> 0

let parseLinearGradientValueBenchmarkShape (_css: string) =
    match parseValue "linear-gradient(to right, red 0%, blue 100%)" with
    | Gradient _ -> 1
    | Keyword _ -> 2
    | _ -> 3

let splitRadialGradientPartsBenchmarkShape (_css: string) =
    let parts = splitTopLevelCommas "radial-gradient(circle at 25% 75%, red 0%, blue 100%)"
    parts.Length

let parseRadialGradientBenchmarkShape (_css: string) =
    match parseRadialGradient "radial-gradient(circle at 25% 75%, red 0%, blue 100%)" false with
    | Some _ -> 1
    | None -> 0

let parseRadialGradientStatusBenchmarkShape (_css: string) =
    let s = "radial-gradient(circle at 25% 75%, red 0%, blue 100%)"
    let prefix = "radial-gradient("
    let inner = s.Substring(prefix.Length, s.Length - prefix.Length - 1).Trim()
    let parts = splitTopLevelCommas inner |> Array.toList
    match parts with
    | [] ->
        1
    | first :: rest ->
        let firstWord =
            first.Split(' ')
            |> Array.filter (fun word -> word.Length > 0)
            |> Array.tryHead
            |> Option.defaultValue ""
        let firstIsColor = parseColorValue firstWord |> Option.isSome
        let stopParts =
            if firstIsColor then parts else rest
        let stops = parseGradientStops (String.concat ", " stopParts)
        stops.Length * 100 + stopParts.Length * 10 + (if firstIsColor then 1 else 0)

let parseRadialGradientValueBenchmarkShape (_css: string) =
    match parseValue "radial-gradient(circle at 25% 75%, red 0%, blue 100%)" with
    | Gradient _ -> 1
    | Keyword _ -> 2
    | _ -> 3

let parseRuleBenchmarkShape (css: string) =
    let state = createTokenState css
    skipWS state
    parseRule state |> ignore
    1

let parse (css: string) : StyleSheet =
    try
        let state = createTokenState css
        let items = ResizeArray<StyleSheetItem>()
        pendingNestedItems.Clear()
        while not (cssAtEof state) && not (cssParserAtEnd state) do
            let posBefore = state.Pos
            try
                match parseStyleSheetItem state with
                | Some item -> items.Add(item)
                | None -> ()
                if pendingNestedItems.Count > 0 then
                    for n in pendingNestedItems do items.Add(n)
                    pendingNestedItems.Clear()
            with
            | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
            | _ ->
                // Error recovery: skip the current rule.
                // If the error happened before '{' was consumed, we need to
                // skip the selector tokens, the '{', and the block body.
                // If the error happened after '{', we just need the closing '}'.
                // Track depth so nested {} inside the block are handled correctly.
                cssRecoverRule state true
            // Ensure progress to avoid infinite loops on unexpected tokens
            if state.Pos = posBefore then
                cssAdvanceToken state |> ignore
        items |> List.ofSeq
    with
    | :? System.OutOfMemoryException -> reraise ()  // a VM capacity limit is no recoverable error: fail loudly
    | ex ->
        eprintfn "CSS parse error: %s" ex.Message
        []

/// Parse the declarations of an element's style attribute with the stylesheet grammar.
let parseInlineDeclarations (css: string) =
    let state = createTokenState css
    let declarations = ResizeArray<Declaration>()
    skipWS state
    while not (cssAtEof state) do
        let posBefore = state.Pos
        let hasNameAndColon =
            match cssPeekToken state with
            | TIdent _ ->
                cssAdvanceToken state |> ignore
                skipWS state
                let hasColon = cssPeekToken state = TColon
                state.Pos <- posBefore
                hasColon
            | _ -> false
        if hasNameAndColon then
            let decl = parseDeclaration state
            if decl.Property <> "" then declarations.Add decl
        else
            while not (cssAtSemi state) && not (cssAtEof state) do cssAdvanceToken state |> ignore
            cssMatchSemi state |> ignore
        skipWS state
    List.ofSeq declarations

/// Bind ordinary URL values to the stylesheet that uses them, not to the
/// stylesheet that defines a custom property they might substitute.
let parseWithUrlBase (baseUrl: string) (css: string) =
    let bind (decl: Declaration) =
        let value =
            if decl.Property.StartsWith("--") then decl.Value
            else
                match decl.Value with
                // Its url()s resolve after substitution, against this sheet.
                | Unresolved _ -> WithUrlBase (baseUrl, decl.Value)
                | Keyword text when text.IndexOf('(') >= 0 ->
                    let resolved = CssScan.rewriteUrls (WhatwgUrl.resolveOrKeep baseUrl) text
                    if resolved = text then decl.Value else Keyword resolved
                | _ -> decl.Value
        if obj.ReferenceEquals(value, decl.Value) then decl else { decl with Value = value }
    let rec bindItem = function
        | NormalRule r -> NormalRule { r with Declarations = List.map bind r.Declarations }
        | MediaRule r -> MediaRule { r with Items = List.map bindItem r.Items }
        | SupportsRule r -> SupportsRule { r with Items = List.map bindItem r.Items }
        | LayerRule r -> LayerRule { r with Items = List.map bindItem r.Items }
        | ContainerRule r -> ContainerRule { r with Items = List.map bindItem r.Items }
        | ScopeRule r -> ScopeRule { r with Items = List.map bindItem r.Items }
        | FontFaceRule r -> FontFaceRule { Declarations = List.map bind r.Declarations }
        | PageRule r -> PageRule { r with Declarations = List.map bind r.Declarations }
        | PropertyRule r -> PropertyRule { r with Declarations = List.map bind r.Declarations }
        | KeyframesRule r ->
            KeyframesRule { r with Keyframes = r.Keyframes |> List.map (fun k -> { k with Declarations = List.map bind k.Declarations }) }
        | item -> item
    let sheet = parse css
    if baseUrl = "" then sheet else List.map bindItem sheet

let private cssomRuleType (item: StyleSheetItem) =
    match item with
    | NormalRule _ -> 1
    | ImportRule _ -> 3
    | MediaRule _ -> 4
    | FontFaceRule _ -> 5
    | PageRule _ -> 6
    | KeyframesRule _ -> 7
    | SupportsRule _ -> 12
    | LayerStatement _ -> -1 // An order declaration can precede @import, but its CSSRule.type is 0.
    | _ -> 0

/// The CSSOM parses one rule, not a stylesheet whose invalid rules can be silently skipped.
let tryCssomRule (css: string) =
    let state = createTokenState css
    pendingNestedItems.Clear()
    try
        try
            let item = parseStyleSheetItem state
            skipWS state
            if cssAtEof state then item |> Option.map cssomRuleType else None
        with
        | :? System.OutOfMemoryException -> reraise ()
        | _ -> None
    finally
        pendingNestedItems.Clear()

/// The authored text and type of each accepted top-level CSS rule. Keep the source
/// boundaries so a nested rule in the layout parser does not become another CSSOM rule.
let cssomRuleSources (css: string) =
    let lex = { Input = css; Pos = 0 }
    let offsets = ResizeArray<int>()
    let tokens = ResizeArray<Token>()
    let mutable ended = false
    while not ended do
        offsets.Add(lex.Pos)
        let token = nextToken lex
        tokens.Add(token)
        ended <- token = TEof
    let state = createArray (tokens.ToArray())
    let rules = ResizeArray<string * int>()
    pendingNestedItems.Clear()
    try
        skipWS state
        while not (cssAtEof state) do
            let start = state.Pos
            try
                match parseStyleSheetItem state with
                | Some item ->
                    let first = offsets.[start]
                    let last = if cssParserAtEnd state then css.Length else offsets.[state.Pos]
                    rules.Add(css.Substring(first, last - first).Trim(), cssomRuleType item)
                | None -> ()
            with
            | :? System.OutOfMemoryException -> reraise ()
            | _ -> cssRecoverRule state true
            pendingNestedItems.Clear()
            if state.Pos = start then cssAdvanceToken state |> ignore
            skipWS state
    finally
        pendingNestedItems.Clear()
    rules
