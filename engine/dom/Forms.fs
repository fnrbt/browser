/// Forms (HTML §4.10): form owners, the controls of a form, constructing the entry list
/// (§4.10.21.4) and its encodings (§4.10.21.6-8), a form's submission parameters (method,
/// action, enctype, from the submitter's overrides) and the defaults a form reset restores.
/// Firing the submit and reset events, and navigating, are in Events.fs.
///
/// The engine keeps a control's value and checkedness in its `value` and `checked` attributes
/// (the host edits them), so the defaults a reset restores are the attributes the element had
/// when it was made (`recordDefaults`). Controls have no files: a file input submits no file.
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

/// The options of a select, in tree order (children and optgroup children).
let optionsOf (select: DomNode) : DomNode list =
    [ for child in select.children do
        if isElementNamed child "option" then yield child
        elif isElementNamed child "optgroup" then
            for grandchild in child.children do
                if isElementNamed grandchild "option" then yield grandchild ]

/// An option's value: its value attribute, or its text with white space stripped and collapsed.
let optionValue (option: DomNode) =
    match getAttribute option "value" with
    | Some value -> value
    | None ->
        (textOf option).Split([| ' '; '\t'; '\n'; '\r'; '\012' |], System.StringSplitOptions.RemoveEmptyEntries)
        |> String.concat " "

/// The selected options of a select: those with the selected attribute (for a single-choice
/// select the last of them, or else its first option that is not disabled).
let selectedOptions (select: DomNode) : DomNode list =
    let options = optionsOf select
    let selected = options |> List.filter (fun o -> (getAttribute o "selected").IsSome)
    if (getAttribute select "multiple").IsSome then selected
    else
        match List.tryLast selected with
        | Some o -> [ o ]
        | None ->
            match options |> List.tryFind (fun o -> (getAttribute o "disabled").IsNone) with
            | Some o -> [ o ]
            | None -> []

/// A textarea's value: the value the host edited, or its text content (its default value).
let textareaValue (textarea: DomNode) =
    match getAttribute textarea "value" with
    | Some value -> value
    | None -> textOf textarea

/// An entry of the entry list: a name and a string value, or a file (always empty here).
type Entry = { Name: string; Value: string; IsFile: bool }

/// Constructing the entry list (HTML §4.10.21.4) of a form submitted from `submitter` (a
/// submit button, or the form itself).
let entryList (form: DomNode) (submitter: DomNode) : Entry list =
    let entries = ResizeArray<Entry>()
    let add name value = entries.Add { Name = name; Value = value; IsFile = false }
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
                && (getAttribute field "checked").IsNone)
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
                    | "file" -> entries.Add { Name = name; Value = ""; IsFile = true }
                    | "hidden" when name.ToLowerInvariant() = "_charset_" -> add name "UTF-8"
                    | _ -> add name (defaultArg (getAttribute field "value") "")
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

/// application/x-www-form-urlencoded (a file is its name, empty here).
let urlencoded (entries: Entry list) =
    entries
    |> List.map (fun e -> urlencode (normalizeNewlines e.Name) + "=" + urlencode (normalizeNewlines e.Value))
    |> String.concat "&"

/// text/plain: `name=value` lines, CRLF-terminated.
let textPlain (entries: Entry list) =
    entries |> List.map (fun e -> normalizeNewlines e.Name + "=" + normalizeNewlines e.Value + "\r\n") |> String.concat ""

/// The boundary of the multipart/form-data bodies this engine makes.
let multipartBoundary = "----BrowserFormBoundary7MA4YWxkTrZu0gW"

/// multipart/form-data (RFC 7578, HTML §4.10.21.8): names (and file names) escape `"`, CR and LF.
let multipart (entries: Entry list) =
    let escape (s: string) = s.Replace("\"", "%22").Replace("\r", "%0D").Replace("\n", "%0A")
    let sb = System.Text.StringBuilder()
    for e in entries do
        sb.Append("--").Append(multipartBoundary).Append("\r\n") |> ignore
        sb.Append("Content-Disposition: form-data; name=\"").Append(escape (normalizeNewlines e.Name)).Append("\"") |> ignore
        if e.IsFile then
            sb.Append("; filename=\"\"\r\nContent-Type: application/octet-stream\r\n\r\n\r\n") |> ignore
        else
            sb.Append("\r\n\r\n").Append(normalizeNewlines e.Value).Append("\r\n") |> ignore
    sb.Append("--").Append(multipartBoundary).Append("--\r\n") |> ignore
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

/// The value and checkedness (input) or selectedness (option) an element had when it was made.
let recordDefaults (element: DomNode) =
    if isElementNamed element "input" || isElementNamed element "option" || isElementNamed element "textarea" then
        let w = world ()
        let flag = if isElementNamed element "option" then "selected" else "checked"
        w.FormDefaults.[element.id] <- (getAttribute element "value", (getAttribute element flag).IsSome)

/// The reset algorithm of a control (HTML §4.10.21.9 "reset"): its defaults back.
let resetControl (control: DomNode) =
    let w = world ()
    let restore (node: DomNode) (flag: string) =
        match w.FormDefaults.TryGetValue node.id with
        | true, (value, isSet) ->
            (match value with
             | Some v -> setAttribute node "value" v
             | None -> removeAttribute node "value")
            if flag <> "" then
                if isSet then setAttribute node flag "" else removeAttribute node flag
        | _ -> ()
    if isElementNamed control "input" then restore control "checked"
    elif isElementNamed control "textarea" then
        // Its default value is its text content.
        removeAttribute control "value"
    elif isElementNamed control "select" then
        for option in optionsOf control do restore option "selected"
