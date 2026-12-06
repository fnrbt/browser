/// Forms (HTML §4.10): form owners, the controls of a form, constructing the entry list
/// (§4.10.21.4) and its encodings (§4.10.21.6-8), a form's submission parameters (method,
/// action, enctype, from the submitter's overrides) and resetting a control. Firing the submit
/// and reset events, and navigating, are in Events.fs.
///
/// A control's value, checkedness and selectedness are its state (MutableDom.ControlState), not
/// its attributes, which are the defaults. Controls have no files: a file input submits an empty
/// selection.
module Browser.DomBindings.Forms

open Browser
open Browser.MutableDom
open Browser.DomBindings.Types

let private isElementNamed (node: DomNode) (name: string) = isHtmlElement node && localNameOf node = name

let private formAssociated =
    [ "button"; "fieldset"; "input"; "object"; "output"; "select"; "textarea"; "img" ]

/// The input element's type, lowercased ("text" when it has none).
let inputType (node: DomNode) = (defaultArg (getAttribute node "type") "text").ToLowerInvariant()

/// The element's text: its descendant text nodes' data, in tree order.
let rec textOf (node: DomNode) : string =
    match node.kind with
    | TextNode text -> text
    | _ -> node.children |> Seq.map textOf |> String.concat ""

let private rootOf (node: DomNode) =
    let mutable current = node
    while (treeParent current).IsSome do current <- (treeParent current).Value
    current

/// The descendants of a node in tree order (not into shadow trees).
let descendants (node: DomNode) : DomNode list =
    let found = ResizeArray<DomNode>()
    let rec walk (n: DomNode) =
        for child in n.children do
            found.Add child
            walk child
    walk node
    List.ofSeq found

/// The form owner of a form-associated element: the form its form attribute names (in its
/// tree), or its nearest form ancestor.
let formOwnerNode (element: DomNode) : DomNode option =
    if isHtmlElement element && List.contains (localNameOf element) formAssociated then
        match getAttribute element "form" with
        | Some id ->
            if id = "" then None
            else
                descendants (rootOf element)
                |> List.tryFind (fun n -> getAttribute n "id" = Some id)
                |> Option.filter (fun n -> isElementNamed n "form")
        | None ->
            let mutable current = element.parent
            let mutable form = None
            while form.IsNone && current.IsSome do
                let c = current.Value
                if isElementNamed c "form" then form <- Some c
                current <- c.parent
            form
    else None

/// A button (the concept: a button element, an input of type submit, image, reset or button).
let isButton (node: DomNode) =
    isElementNamed node "button"
    || (isElementNamed node "input" && List.contains (inputType node) [ "submit"; "image"; "reset"; "button" ])

/// A submit button: an input of type submit or image, a button of type submit (the missing and
/// invalid value default).
let isSubmitButton (node: DomNode) =
    if isElementNamed node "input" then
        let t = inputType node
        t = "submit" || t = "image"
    elif isElementNamed node "button" then
        let t = (defaultArg (getAttribute node "type") "submit").ToLowerInvariant()
        t <> "button" && t <> "reset"
    else false

/// A reset button: an input of type reset, a button of type reset.
let isResetButton (node: DomNode) =
    (isElementNamed node "input" && inputType node = "reset")
    || (isElementNamed node "button" && (defaultArg (getAttribute node "type") "").ToLowerInvariant() = "reset")

/// Disabled: the disabled attribute, or a disabled fieldset ancestor (outside its first legend).
let isDisabled (node: DomNode) =
    if (getAttribute node "disabled").IsSome then true
    else
        let mutable child = node
        let mutable current = node.parent
        let mutable disabled = false
        while not disabled && current.IsSome do
            let c = current.Value
            if isElementNamed c "fieldset" && (getAttribute c "disabled").IsSome then
                let firstLegend = c.children |> Seq.tryFind (fun n -> isElementNamed n "legend")
                match firstLegend with
                | Some legend when obj.ReferenceEquals(legend, child) -> ()
                | _ -> disabled <- true
            child <- c
            current <- c.parent
        disabled

/// The form's controls (listed form-associated elements whose form owner it is), in tree order.
let controlsOf (form: DomNode) : DomNode list =
    descendants (rootOf form)
    |> List.filter (fun n ->
        isHtmlElement n && List.contains (localNameOf n) [ "button"; "fieldset"; "input"; "object"; "output"; "select"; "textarea" ]
        && (match formOwnerNode n with Some f -> obj.ReferenceEquals(f, form) | None -> false))

let optionsOf (select: DomNode) = Selects.optionsOf select
let optionText (option: DomNode) = Selects.optionText option
let optionValue (option: DomNode) = Selects.optionValue option
let selectOf (option: DomNode) = Selects.selectOf option
let markNoneSelected (select: DomNode) = Selects.markNoneSelected select
let setOptionSelected (option: DomNode) (value: bool) = Selects.setOptionSelected option value
let displaySize (select: DomNode) = Selects.displaySize select
let selectedOptions (select: DomNode) = Selects.selectedOptions select

/// A textarea's value (its raw value): what was set or typed, or its child text content.
let textareaValue (textarea: DomNode) = controlValue textarea

/// An entry of the entry list: a name and a string value, or a name and a file.
type Entry = { Name: string; Value: string; File: Files.BlobState option }

/// The file an empty file input submits (HTML §4.10.21.4): a File with an empty name and body,
/// of type application/octet-stream.
let emptyFile () = Files.newFile (Array.zeroCreate 0) "" "application/octet-stream" (Files.now ())

/// A file input's selected files (none until a FileList is assigned to `files`).
let selectedFiles (node: DomNode) : Files.BlobState list =
    match tryNodeState node with
    | Some state ->
        match state.Files |> Option.bind Files.tryFileList with
        | Some list -> list.Items
        | None -> []
    | None -> []

/// Constructing the entry list (HTML §4.10.21.4) of a form submitted from `submitter` (a
/// submit button, or the form itself).
let entryList (form: DomNode) (submitter: DomNode) : Entry list =
    let entries = ResizeArray<Entry>()
    let add name value = entries.Add { Name = name; Value = value; File = None }
    for field in controlsOf form do
        let name = defaultArg (getAttribute field "name") ""
        let skipped =
            (let mutable a = field.parent
             let mutable inDatalist = false
             while not inDatalist && a.IsSome do
                 if isElementNamed a.Value "datalist" then inDatalist <- true
                 a <- a.Value.parent
             inDatalist)
            || isDisabled field
            || (isButton field && not (obj.ReferenceEquals(field, submitter)))
            || (isElementNamed field "input" && (inputType field = "checkbox" || inputType field = "radio")
                && not (isChecked field))
            || isElementNamed field "fieldset" || isElementNamed field "object" || isElementNamed field "output"
        if not skipped then
            if isElementNamed field "input" && inputType field = "image" then
                let prefix = if name = "" then "" else name + "."
                add (prefix + "x") "0"
                add (prefix + "y") "0"
            elif name <> "" then
                if isElementNamed field "select" then
                    for option in selectedOptions field do
                        if (getAttribute option "disabled").IsNone then add name (optionValue option)
                elif isElementNamed field "input" then
                    match inputType field with
                    | "checkbox" | "radio" -> add name (defaultArg (getAttribute field "value") "on")
                    | "file" ->
                        match selectedFiles field with
                        | [] -> entries.Add { Name = name; Value = ""; File = Some (emptyFile ()) }
                        | files -> for file in files do entries.Add { Name = name; Value = ""; File = Some file }
                    | "hidden" when name.ToLowerInvariant() = "_charset_" -> add name "UTF-8"
                    | _ -> add name (controlValue field)
                elif isElementNamed field "textarea" then add name (textareaValue field)
                else add name (defaultArg (getAttribute field "value") "")
    List.ofSeq entries

/// Line breaks normalized to CRLF (a CR or LF not part of a CRLF becomes one).
let private normalizeNewlines (text: string) =
    let sb = System.Text.StringBuilder()
    let mutable i = 0
    while i < text.Length do
        let c = text.[i]
        if c = '\r' then
            sb.Append("\r\n") |> ignore
            if i + 1 < text.Length && text.[i + 1] = '\n' then i <- i + 1
        elif c = '\n' then sb.Append("\r\n") |> ignore
        else sb.Append(c) |> ignore
        i <- i + 1
    sb.ToString()

/// The application/x-www-form-urlencoded byte serializer (URL §5.2) of a string: its UTF-8
/// bytes, space as `+`, `*-._` and ASCII alphanumerics as themselves, others percent-encoded.
let private utf8 (text: string) : int list =
    let bytes = ResizeArray<int>()
    let mutable i = 0
    while i < text.Length do
        let mutable cp = int text.[i]
        if cp >= 0xD800 && cp <= 0xDBFF && i + 1 < text.Length && int text.[i + 1] >= 0xDC00 && int text.[i + 1] <= 0xDFFF then
            cp <- 0x10000 + ((cp - 0xD800) <<< 10) + (int text.[i + 1] - 0xDC00)
            i <- i + 1
        elif cp >= 0xD800 && cp <= 0xDFFF then cp <- 0xFFFD
        if cp < 0x80 then bytes.Add cp
        elif cp < 0x800 then
            bytes.Add (0xC0 ||| (cp >>> 6)); bytes.Add (0x80 ||| (cp &&& 0x3F))
        elif cp < 0x10000 then
            bytes.Add (0xE0 ||| (cp >>> 12)); bytes.Add (0x80 ||| ((cp >>> 6) &&& 0x3F)); bytes.Add (0x80 ||| (cp &&& 0x3F))
        else
            bytes.Add (0xF0 ||| (cp >>> 18)); bytes.Add (0x80 ||| ((cp >>> 12) &&& 0x3F))
            bytes.Add (0x80 ||| ((cp >>> 6) &&& 0x3F)); bytes.Add (0x80 ||| (cp &&& 0x3F))
        i <- i + 1
    List.ofSeq bytes

let private urlencode (text: string) =
    let sb = System.Text.StringBuilder()
    for b in utf8 text do
        let c = char b
        if c = ' ' then sb.Append('+') |> ignore
        elif (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
             || c = '*' || c = '-' || c = '.' || c = '_' then sb.Append(c) |> ignore
        else
            let hex = "0123456789ABCDEF"
            sb.Append('%').Append(hex.[int b >>> 4]).Append(hex.[int b &&& 15]) |> ignore
    sb.ToString()

/// An entry's value as the urlencoded and text/plain encodings see it: a file's name.
let private textValue (e: Entry) =
    match e.File with
    | Some file -> file.Name
    | None -> e.Value

/// application/x-www-form-urlencoded (a file is its name).
let urlencoded (entries: Entry list) =
    entries
    |> List.map (fun e -> urlencode (normalizeNewlines e.Name) + "=" + urlencode (normalizeNewlines (textValue e)))
    |> String.concat "&"

/// text/plain: `name=value` lines, CRLF-terminated, as UTF-8 (a binary string: one character
/// per byte).
let textPlain (entries: Entry list) =
    entries |> List.map (fun e -> normalizeNewlines e.Name + "=" + normalizeNewlines (textValue e) + "\r\n") |> String.concat ""
    |> Files.utf8Encode |> Files.binaryString

/// The boundary of the multipart/form-data bodies this engine makes.
let multipartBoundary = "----BrowserFormBoundary7MA4YWxkTrZu0gW"

/// multipart/form-data (RFC 7578, HTML §4.10.21.8), a binary string (one character per byte):
/// the text as UTF-8, a file's bytes as they are; names and file names escape `"`, CR and LF.
let multipart (entries: Entry list) =
    let escape (s: string) = s.Replace("\"", "%22").Replace("\r", "%0D").Replace("\n", "%0A")
    let sb = System.Text.StringBuilder()
    let text (value: string) = sb.Append(Files.binaryString (Files.utf8Encode value)) |> ignore
    for e in entries do
        text ("--" + multipartBoundary + "\r\nContent-Disposition: form-data; name=\"" + escape (normalizeNewlines e.Name) + "\"")
        match e.File with
        | Some file ->
            let contentType = if file.Type = "" then "application/octet-stream" else file.Type
            text ("; filename=\"" + escape file.Name + "\"\r\nContent-Type: " + contentType + "\r\n\r\n")
            sb.Append(Files.binaryString file.Bytes) |> ignore
            text "\r\n"
        | None -> text ("\r\n\r\n" + normalizeNewlines e.Value + "\r\n")
    text ("--" + multipartBoundary + "--\r\n")
    sb.ToString()

/// A form submission's parameters: the submitter's formmethod / formaction / formenctype
/// override the form's method / action / enctype.
let private attributeOf (form: DomNode) (submitter: DomNode) (formName: string) (submitterName: string) =
    if not (obj.ReferenceEquals(form, submitter)) then
        match getAttribute submitter submitterName with
        | Some v -> Some v
        | None -> getAttribute form formName
    else getAttribute form formName

/// get, post or dialog (the invalid value default: get).
let methodOf (form: DomNode) (submitter: DomNode) =
    match (defaultArg (attributeOf form submitter "method" "formmethod") "get").ToLowerInvariant() with
    | "post" -> "post"
    | "dialog" -> "dialog"
    | _ -> "get"

/// The action (unresolved; empty means the document's URL).
let actionOf (form: DomNode) (submitter: DomNode) = defaultArg (attributeOf form submitter "action" "formaction") ""

/// The encoding type (the invalid value default: urlencoded).
let enctypeOf (form: DomNode) (submitter: DomNode) =
    match (defaultArg (attributeOf form submitter "enctype" "formenctype") "").ToLowerInvariant() with
    | "multipart/form-data" -> "multipart/form-data"
    | "text/plain" -> "text/plain"
    | _ -> "application/x-www-form-urlencoded"

// ---- reset -----------------------------------------------------------------------------------------

/// The reset algorithm of a control (HTML §4.10.21.9 "reset"): the dirty flags cleared, the
/// value, checkedness and selectedness back to the defaults the attributes give; a file input
/// selects no file.
let resetControl (control: DomNode) =
    if isElementNamed control "input" || isElementNamed control "textarea" then
        resetControlState control
        if isElementNamed control "input" && inputType control = "file" then
            match tryNodeState control with
            | Some state when state.Files.IsSome -> state.Files <- Some (Files.newFileList [])
            | _ -> ()
    elif isElementNamed control "select" then
        resetControlState control
        for option in optionsOf control do resetControlState option

// ---- constraint validation (HTML §4.10.20) ---------------------------------------------------------

/// The other radio buttons of a radio button's group: same name, same form owner, same tree.
let radioGroup (node: DomNode) : DomNode list =
    match getAttribute node "name" with
    | Some name when name <> "" ->
        let form = formOwnerNode node
        let sameForm (n: DomNode) =
            match formOwnerNode n, form with
            | Some a, Some b -> obj.ReferenceEquals(a, b)
            | None, None -> true
            | _ -> false
        descendants (rootOf node)
        |> List.filter (fun n ->
            not (obj.ReferenceEquals(n, node)) && isElementNamed n "input" && inputType n = "radio"
            && getAttribute n "name" = Some name && sameForm n)
    | _ -> []

let private inDatalist (node: DomNode) =
    let mutable a = node.parent
    let mutable found = false
    while not found && a.IsSome do
        if isElementNamed a.Value "datalist" then found <- true
        a <- a.Value.parent
    found

/// The input types the readonly attribute applies to.
let private readonlyApplies (t: string) =
    List.contains t [ "text"; "search"; "url"; "tel"; "email"; "password"; "date"; "month"; "week"; "time"
                      "datetime-local"; "number" ]

/// A candidate for constraint validation (willValidate): a submittable element (button, input,
/// select, textarea) that is not disabled, not a hidden / reset / button input or a reset /
/// button button, not read-only, not in a datalist.
let willValidate (node: DomNode) =
    if not (isHtmlElement node) then false
    else
        let name = localNameOf node
        let barred =
            match name with
            | "input" ->
                let t = inputType node
                t = "hidden" || t = "reset" || t = "button"
                || ((getAttribute node "readonly").IsSome && readonlyApplies t)
            | "button" ->
                let t = (defaultArg (getAttribute node "type") "submit").ToLowerInvariant()
                t = "reset" || t = "button"
            | "textarea" -> (getAttribute node "readonly").IsSome
            | "select" -> false
            | _ -> true
        not barred && not (isDisabled node) && not (inDatalist node)

/// The validity states of a control (HTML §4.10.20.1). tooLong and tooShort apply only to a
/// value the user edited last; badInput is a number, date, month, week, time or local date and
/// time input the user left with text that does not parse.
type Validity = {
    ValueMissing: bool
    TypeMismatch: bool
    PatternMismatch: bool
    TooLong: bool
    TooShort: bool
    BadInput: bool
    RangeUnderflow: bool
    RangeOverflow: bool
    StepMismatch: bool
    CustomError: bool
}

let private customMessage (node: DomNode) =
    match tryNodeState node with
    | Some state -> state.CustomValidity
    | None -> ""

/// Whether the whole of `value` matches the JavaScript pattern (a pattern that does not compile
/// matches everything).
let private matchesPattern (pattern: string) (value: string) =
    let w = world ()
    let args = JsInterop.newArray 2
    JsInterop.setIndex args 0 (JsInterop.ofString ("^(?:" + pattern + ")$"))
    JsInterop.setIndex args 1 (JsInterop.ofString "u")
    let regexp = JsInterop.invokeCatching (JsInterop.get w.Realm.Global "RegExp") (JsInterop.undefined ()) args w.Swallow
    if Binding.isUndefined regexp then true
    else JsInterop.toBoolean (Binding.callMethod regexp "test" [ JsInterop.ofString value ])

let private validEmail (value: string) =
    matchesPattern "[a-zA-Z0-9.!#$%&'*+\\/=?^_`{|}~\\-]+@[a-zA-Z0-9](?:[a-zA-Z0-9\\-]{0,61}[a-zA-Z0-9])?(?:\\.[a-zA-Z0-9](?:[a-zA-Z0-9\\-]{0,61}[a-zA-Z0-9])?)*" value

let private validUrl (value: string) = matchesPattern "[a-zA-Z][a-zA-Z0-9+.\\-]*:[^\\s]*" value

/// A valid floating-point number (HTML §2.3.4.3), as a number.
let private parseNumber (value: string) : float option =
    if matchesPattern "-?(?:[0-9]+|[0-9]*\\.[0-9]+)(?:[eE][+\\-]?[0-9]+)?" value then
        Some (JsInterop.toNumber (JsInterop.ofString value))
    else None

/// A non-negative integer attribute (HTML §2.3.4.2), if it parses.
let nonNegativeAttribute (node: DomNode) (name: string) : int option =
    match getAttribute node name with
    | Some v ->
        let t = v.Trim([| ' '; '\t'; '\n'; '\r'; '\012' |])
        let mutable i = if t.StartsWith "+" then 1 else 0
        let start = i
        let mutable n = 0L
        while i < t.Length && t.[i] >= '0' && t.[i] <= '9' && n < 2147483647L do
            n <- n * 10L + int64 (int t.[i] - int '0')
            i <- i + 1
        if i > start && n <= 2147483647L then Some (int n) else None
    | None -> None

/// A limited-to-only-non-negative-numbers reflection's setter (maxLength, minLength).
let setNonNegativeAttribute (ctx: VmDom.Context) (node: DomNode) (iface: string) (name: string) (value: int) =
    if value < 0 then
        Binding.throwDomException<unit> "IndexSizeError"
            ("Failed to set the '" + (if name = "maxlength" then "maxLength" else "minLength") + "' property on '" + iface
             + "': The value provided (" + string value + ") is negative.")
    Attributes.set ctx node name (string value) None

/// tooLong and tooShort (maxlength, minlength) of a value the user edited last.
let private lengthStates (node: DomNode) (value: string) : bool * bool =
    match userEditedText node with
    | Some _ when value <> "" ->
        let length = value.Length
        (match nonNegativeAttribute node "maxlength" with Some m -> length > m | None -> false),
        (match nonNegativeAttribute node "minlength" with Some m -> length < m | None -> false)
    | _ -> false, false

/// The validity states of an element (all false for one that is not a candidate).
let validity (node: DomNode) : Validity =
    let none =
        { ValueMissing = false; TypeMismatch = false; PatternMismatch = false; TooLong = false; TooShort = false
          BadInput = false; RangeUnderflow = false; RangeOverflow = false; StepMismatch = false; CustomError = false }
    if not (willValidate node) then none
    else
        let custom = customMessage node <> ""
        let required = (getAttribute node "required").IsSome
        match localNameOf node with
        | "input" ->
            let t = inputType node
            let value = controlValue node
            let missing =
                required
                && (match t with
                    | "checkbox" -> not (isChecked node)
                    | "radio" -> not (isChecked node) && not (radioGroup node |> List.exists isChecked)
                    | "file" -> List.isEmpty (selectedFiles node)
                    | "submit" | "image" | "range" | "color" -> false
                    | _ -> value = "")
            // A radio button in a group with a required member is missing a value too.
            let missing =
                missing
                || (t = "radio" && not (isChecked node)
                    && radioGroup node |> List.exists (fun n -> (getAttribute n "required").IsSome)
                    && not (radioGroup node |> List.exists isChecked))
            let multiple = (getAttribute node "multiple").IsSome
            let typeMismatch =
                value <> ""
                && (match t with
                    | "email" ->
                        if multiple then value.Split([| ',' |], System.StringSplitOptions.None) |> Array.exists (fun v -> not (validEmail (v.Trim())))
                        else not (validEmail value)
                    | "url" -> not (validUrl value)
                    | _ -> false)
            let patternMismatch =
                value <> ""
                && List.contains t [ "text"; "search"; "url"; "tel"; "email"; "password" ]
                && (match getAttribute node "pattern" with
                    | Some pattern ->
                        if t = "email" && multiple then value.Split([| ',' |], System.StringSplitOptions.None) |> Array.exists (fun v -> not (matchesPattern pattern (v.Trim())))
                        else not (matchesPattern pattern value)
                    | None -> false)
            let numeric = t = "number" || t = "range"
            let number = if numeric then parseNumber value else None
            let bound name =
                match getAttribute node name with
                | Some v -> parseNumber v
                | None -> None
            let underflow =
                match number, bound "min" with
                | Some n, Some m -> n < m
                | _ -> false
            let overflow =
                match number, bound "max" with
                | Some n, Some m -> n > m
                | _ -> false
            let stepMismatch =
                match number with
                | Some n ->
                    let stepAttr = defaultArg (getAttribute node "step") ""
                    if stepAttr.ToLowerInvariant() = "any" then false
                    else
                        let step =
                            match parseNumber stepAttr with
                            | Some s when s > 0.0 -> s
                            | _ -> 1.0
                        let basis = defaultArg (bound "min") (defaultArg (match getAttribute node "value" with Some v -> parseNumber v | None -> None) 0.0)
                        let q = (n - basis) / step
                        let r = q - System.Math.Floor(q + 0.5)
                        r > 1e-9 || r < -1e-9
                | None -> false
            let tooLong, tooShort =
                if List.contains t [ "text"; "search"; "url"; "tel"; "email"; "password" ] then lengthStates node value
                else false, false
            let badInput =
                MutableDom.parsesValue t
                && (match userEditedText node with Some entered -> entered <> "" && value = "" | None -> false)
            { none with
                ValueMissing = missing; TypeMismatch = typeMismatch; PatternMismatch = patternMismatch
                TooLong = tooLong; TooShort = tooShort; BadInput = badInput
                RangeUnderflow = underflow; RangeOverflow = overflow; StepMismatch = stepMismatch; CustomError = custom }
        | "textarea" ->
            let value = controlValue node
            let tooLong, tooShort = lengthStates node (value.Replace("\r\n", "\n").Replace("\r", "\n"))
            { none with ValueMissing = required && value = ""; TooLong = tooLong; TooShort = tooShort; CustomError = custom }
        | "select" ->
            // The placeholder label option (the first option, empty value, of a required
            // single-choice select of display size 1) does not count.
            let selected = selectedOptions node
            let placeholder =
                if (getAttribute node "multiple").IsNone && displaySize node = 1 then
                    match optionsOf node with
                    | first :: _ when optionValue first = "" && (match first.parent with Some p -> obj.ReferenceEquals(p, node) | None -> false) -> Some first
                    | _ -> None
                else None
            let counted =
                selected |> List.filter (fun o -> match placeholder with Some p -> not (obj.ReferenceEquals(p, o)) | None -> true)
            { none with ValueMissing = required && counted.IsEmpty; CustomError = custom }
        | _ -> { none with CustomError = custom }

let isValid (v: Validity) =
    not (v.ValueMissing || v.TypeMismatch || v.PatternMismatch || v.TooLong || v.TooShort || v.BadInput
         || v.RangeUnderflow || v.RangeOverflow || v.StepMismatch || v.CustomError)

/// Satisfies its constraints: not a candidate, or valid.
let satisfiesConstraints (node: DomNode) = isValid (validity node)

/// validationMessage: empty for a candidate that is valid (or not a candidate); the custom
/// message, or a message for the first failing state.
let validationMessage (node: DomNode) =
    let v = validity node
    if isValid v then ""
    elif v.CustomError then customMessage node
    elif v.ValueMissing then
        match localNameOf node with
        | "select" -> "Please select an item in the list."
        | "input" when inputType node = "checkbox" -> "Please check this box if you want to proceed."
        | "input" when inputType node = "radio" -> "Please select one of these options."
        | "input" when inputType node = "file" -> "Please select a file."
        | _ -> "Please fill out this field."
    elif v.TypeMismatch then
        if inputType node = "email" then "Please enter an email address." else "Please enter a URL."
    elif v.PatternMismatch then "Please match the requested format."
    elif v.TooLong || v.TooShort then
        let value = controlValue node
        let limit = if v.TooLong then "maxlength" else "minlength"
        let bound = defaultArg (nonNegativeAttribute node limit) 0
        (if v.TooLong then "Please shorten this text to " + string bound + " characters or less"
         else "Please lengthen this text to " + string bound + " characters or more")
        + " (you are currently using " + string value.Length + " characters)."
    elif v.BadInput then
        if inputType node = "number" then "Please enter a number."
        else "Please enter a valid value. The field is incomplete or has an invalid date."
    elif v.RangeUnderflow then "Value must be greater than or equal to " + defaultArg (getAttribute node "min") "" + "."
    elif v.RangeOverflow then "Value must be less than or equal to " + defaultArg (getAttribute node "max") "" + "."
    else "Please enter a valid value."

/// setCustomValidity(error).
let setCustomValidity (node: DomNode) (error: string) =
    (nodeState node).CustomValidity <- error
    node.hooks.selectorStateVersion <- node.hooks.selectorStateVersion + 1

/// A ValidityState: the element whose validity it reports.
[<SharedJsObject>]
type ValidityStateObject = { Element: DomNode }

/// The element's ValidityState ([SameObject]).
let validityObject (node: DomNode) : JsValue =
    let state = nodeState node
    match state.Validity with
    | Some v -> v
    | None ->
        let v = JsInterop.ofShared ({ Element = node } : ValidityStateObject)
        Binding.setPrototype (world ()).Realm v (prototypeNamed "ValidityState")
        state.Validity <- Some v
        v

// ---- FormData (XHR §5) --------------------------------------------------------------------------

/// An entry of a FormData: a name and a string, or a name and a File (`Item`).
type FormDataEntry = { Key: string; Item: JsValue; IsFileEntry: bool }

[<SharedJsObject>]
type FormDataState = { mutable Entries: FormDataEntry list }

/// A FormData of the entry list.
let newFormDataState (entries: Entry list) : FormDataState =
    let state =
        { Entries =
            entries |> List.map (fun e ->
                match e.File with
                | Some file -> { Key = e.Name; Item = JsInterop.ofShared file; IsFileEntry = true }
                | None -> { Key = e.Name; Item = JsInterop.ofString e.Value; IsFileEntry = false }) }
    Binding.setPrototype (world ()).Realm (JsInterop.ofShared state) (prototypeNamed "FormData")
    state

/// "Create an entry" (XHR §5): a string value, or a Blob as a File (named "blob" when it is
/// not a File, or the filename when one is given).
let createEntry (name: string) (value: JsValue) (filename: string option) : FormDataEntry =
    match Files.tryBlob value with
    | Some blob ->
        let file =
            if blob.IsFile && filename.IsNone then blob
            else
                let lastModified = if blob.IsFile then blob.LastModified else Files.now ()
                Files.newFile blob.Bytes (defaultArg filename (if blob.IsFile then blob.Name else "blob")) blob.Type lastModified
        { Key = name; Item = JsInterop.ofShared file; IsFileEntry = true }
    | None -> { Key = name; Item = JsInterop.ofString (JsInterop.toString value); IsFileEntry = false }

/// The entry list a FormData holds.
let entriesOf (state: FormDataState) : Entry list =
    state.Entries |> List.map (fun e ->
        match (if e.IsFileEntry then Files.tryBlob e.Item else None) with
        | Some file -> { Name = e.Key; Value = file.Name; File = Some file }
        | None -> { Name = e.Key; Value = JsInterop.toString e.Item; File = None })
