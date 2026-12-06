/// Import maps and HTML "resolve a module specifier"
/// (https://html.spec.whatwg.org/multipage/webappapis.html#import-maps), on the URL Standard
/// parser (WhatwgUrl.fs). The VM document parses and merges a page's import maps; the module
/// loader of the JS engine takes `resolveSpecifier` from the host as a function.
module Browser.ImportMap

open System.Text

/// A specifier map: normalized specifier key -> address (None: a blocked entry), in descending
/// code-unit order of the keys.
type SpecifierMap = (string * string option) list

type ImportMap = {
    Imports: SpecifierMap
    /// Normalized scope prefix -> its specifier map, in descending code-unit order of the prefixes.
    Scopes: (string * SpecifierMap) list
    /// Normalized URL -> integrity metadata.
    Integrity: (string * string) list
}

let empty = { Imports = []; Scopes = []; Integrity = [] }

let private indexOfKey (items: ResizeArray<string * 'a>) (key: string) =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < items.Count do
        if fst items.[i] = key then found <- i
        i <- i + 1
    found

// ---------------------------------------------------------------------------
// JSON (ECMA-404, as JSON.parse reads it). Numbers are recognized and dropped: no import map
// value is a number.

type private Json =
    | JNull
    | JBool of bool
    | JNumber
    | JString of string
    | JArray of Json list
    | JObject of (string * Json) list

exception private JsonError of string

let private parseJson (text: string) : Json =
    let mutable pos = 0
    let fail what = raise (JsonError (sprintf "%s at position %d" what pos))
    let peek () = if pos < text.Length then int text.[pos] else -1
    let skipSpace () =
        while pos < text.Length && (text.[pos] = ' ' || text.[pos] = '\t' || text.[pos] = '\n' || text.[pos] = '\r') do
            pos <- pos + 1
    let expect (c: char) =
        if pos < text.Length && text.[pos] = c then pos <- pos + 1
        else fail (sprintf "Expected '%c'" c)
    let literal (word: string) value =
        if pos + word.Length <= text.Length && text.Substring(pos, word.Length) = word then
            pos <- pos + word.Length
            value
        else fail "Unexpected token"
    let hexValue c =
        if c >= int '0' && c <= int '9' then c - int '0'
        elif c >= int 'a' && c <= int 'f' then c - int 'a' + 10
        elif c >= int 'A' && c <= int 'F' then c - int 'A' + 10
        else -1
    let parseString () =
        expect '"'
        let sb = StringBuilder()
        let mutable closed = false
        while not closed do
            if pos >= text.Length then fail "Unterminated string"
            let c = text.[pos]
            pos <- pos + 1
            if c = '"' then closed <- true
            elif int c < 0x20 then fail "Bad control character in string"
            elif c = '\\' then
                if pos >= text.Length then fail "Unterminated string"
                let e = text.[pos]
                pos <- pos + 1
                match e with
                | '"' -> sb.Append('"') |> ignore
                | '\\' -> sb.Append('\\') |> ignore
                | '/' -> sb.Append('/') |> ignore
                | 'b' -> sb.Append('\b') |> ignore
                | 'f' -> sb.Append('\012') |> ignore
                | 'n' -> sb.Append('\n') |> ignore
                | 'r' -> sb.Append('\r') |> ignore
                | 't' -> sb.Append('\t') |> ignore
                | 'u' ->
                    if pos + 4 > text.Length then fail "Bad Unicode escape"
                    let mutable v = 0
                    for i in 0 .. 3 do
                        let h = hexValue (int text.[pos + i])
                        if h < 0 then fail "Bad Unicode escape"
                        v <- v * 16 + h
                    pos <- pos + 4
                    sb.Append(char v) |> ignore
                | _ -> fail "Bad escaped character"
            else sb.Append(c) |> ignore
        sb.ToString()
    let digits () =
        let start = pos
        while pos < text.Length && text.[pos] >= '0' && text.[pos] <= '9' do pos <- pos + 1
        if pos = start then fail "No number after minus sign or in exponent"
    let parseNumber () =
        if peek () = int '-' then pos <- pos + 1
        if peek () = int '0' then pos <- pos + 1 else digits ()
        if peek () = int '.' then
            pos <- pos + 1
            digits ()
        if peek () = int 'e' || peek () = int 'E' then
            pos <- pos + 1
            if peek () = int '+' || peek () = int '-' then pos <- pos + 1
            digits ()
        JNumber
    let rec value () =
        skipSpace ()
        let c = peek ()
        if c = int '{' then
            pos <- pos + 1
            skipSpace ()
            if peek () = int '}' then
                pos <- pos + 1
                JObject []
            else
                let members = ResizeArray<string * Json>()
                let mutable more = true
                while more do
                    skipSpace ()
                    let key = parseString ()
                    skipSpace ()
                    expect ':'
                    let v = value ()
                    // JSON.parse: a repeated key keeps its first position and takes the last value.
                    let existing = indexOfKey members key
                    if existing >= 0 then members.[existing] <- (key, v) else members.Add((key, v))
                    skipSpace ()
                    if peek () = int ',' then pos <- pos + 1
                    else
                        expect '}'
                        more <- false
                JObject (List.ofSeq members)
        elif c = int '[' then
            pos <- pos + 1
            skipSpace ()
            if peek () = int ']' then
                pos <- pos + 1
                JArray []
            else
                let items = ResizeArray<Json>()
                let mutable more = true
                while more do
                    items.Add(value ())
                    skipSpace ()
                    if peek () = int ',' then pos <- pos + 1
                    else
                        expect ']'
                        more <- false
                JArray (List.ofSeq items)
        elif c = int '"' then JString (parseString ())
        elif c = int 't' then literal "true" (JBool true)
        elif c = int 'f' then literal "false" (JBool false)
        elif c = int 'n' then literal "null" JNull
        elif c = int '-' || (c >= int '0' && c <= int '9') then parseNumber ()
        else fail "Unexpected token"
    let result = value ()
    skipSpace ()
    if pos <> text.Length then fail "Unexpected non-whitespace character after JSON"
    result

let private hexDigits = "0123456789abcdef"

let private writeJsonString (sb: StringBuilder) (s: string) =
    sb.Append('"') |> ignore
    for c in s do
        match c with
        | '"' -> sb.Append("\\\"") |> ignore
        | '\\' -> sb.Append("\\\\") |> ignore
        | _ when int c < 0x20 ->
            let v = int c
            sb.Append("\\u00").Append(hexDigits.[(v >>> 4) &&& 15]).Append(hexDigits.[v &&& 15]) |> ignore
        | _ -> sb.Append(c) |> ignore
    sb.Append('"') |> ignore

/// `s` as a JSON (and JavaScript) string literal.
let stringLiteral (s: string) =
    let sb = StringBuilder()
    writeJsonString sb s
    sb.ToString()

// ---------------------------------------------------------------------------
// Helpers.

/// "code unit less than", as an ordering.
let private compareCodeUnits (a: string) (b: string) =
    let n = min a.Length b.Length
    let mutable i = 0
    let mutable result = 0
    while result = 0 && i < n do
        if a.[i] < b.[i] then result <- -1
        elif a.[i] > b.[i] then result <- 1
        i <- i + 1
    if result <> 0 then result else compare a.Length b.Length

let private sortDescending (entries: (string * 'a) list) =
    entries |> List.sortWith (fun (a, _) (b, _) -> compareCodeUnits b a)

let private startsWith (s: string) (prefix: string) =
    s.Length >= prefix.Length && s.Substring(0, prefix.Length) = prefix

let private endsWithSlash (s: string) = s.Length > 0 && s.[s.Length - 1] = '/'

let private parseBase (baseUrl: string) =
    if baseUrl = "" then None else WhatwgUrl.parse baseUrl None

/// HTML "resolve a URL-like module specifier": a URL for a specifier that starts with "/",
/// "./" or "../" (against the base) or that parses as an absolute URL; None for a bare one.
let resolveUrlLike (specifier: string) (baseUrl: WhatwgUrl.UrlRecord option) : WhatwgUrl.UrlRecord option =
    if startsWith specifier "/" || startsWith specifier "./" || startsWith specifier "../" then
        match baseUrl with
        | Some b -> WhatwgUrl.parse specifier (Some b)
        | None -> None
    else WhatwgUrl.parse specifier None

// ---------------------------------------------------------------------------
// Parsing (HTML "parse an import map string").

/// "sort and normalize a specifier map".
let private normalizeSpecifierMap (original: (string * Json) list) (baseUrl: WhatwgUrl.UrlRecord option) (warn: string -> unit) : SpecifierMap =
    let normalized = ResizeArray<string * string option>()
    let put key value =
        let existing = indexOfKey normalized key
        if existing >= 0 then normalized.[existing] <- (key, value) else normalized.Add((key, value))
    for specifierKey, value in original do
        // "normalize a specifier key"
        let normalizedKey =
            if specifierKey = "" then
                warn "Ignored an empty specifier key in an import map."
                None
            else
                match resolveUrlLike specifierKey baseUrl with
                | Some url -> Some (WhatwgUrl.href url)
                | None -> Some specifierKey
        match normalizedKey with
        | None -> ()
        | Some key ->
            match value with
            | JString address ->
                match resolveUrlLike address baseUrl with
                | None ->
                    warn (sprintf "Ignored import map address \"%s\" for \"%s\": not a valid URL-like specifier." address specifierKey)
                    put key None
                | Some addressUrl ->
                    let serialized = WhatwgUrl.href addressUrl
                    if endsWithSlash specifierKey && not (endsWithSlash serialized) then
                        warn (sprintf "Ignored import map address \"%s\" for \"%s\": a key ending in / needs an address ending in /." address specifierKey)
                        put key None
                    else put key (Some serialized)
            | _ ->
                warn (sprintf "Ignored import map address for \"%s\": not a string." specifierKey)
                put key None
    sortDescending (List.ofSeq normalized)

let private isObject json = match json with JObject _ -> true | _ -> false
let private members json = match json with JObject m -> m | _ -> []
let private tryMember name json = members json |> List.tryFind (fun (k, _) -> k = name) |> Option.map snd

/// HTML "parse an import map string": Error is the message of the TypeError the script element
/// reports (or of the SyntaxError for text that is not JSON).
let parseWithWarnings (input: string) (baseUrl: string) (warn: string -> unit) : Result<ImportMap, string> =
    let baseRecord = parseBase baseUrl
    try
        let parsed = parseJson input
        if not (isObject parsed) then Error "TypeError: The top-level value of an import map must be a JSON object."
        else
            let imports =
                match tryMember "imports" parsed with
                | None -> Ok []
                | Some (JObject m) -> Ok (normalizeSpecifierMap m baseRecord warn)
                | Some _ -> Error "TypeError: The value of \"imports\" in an import map must be a JSON object."
            let scopes =
                match tryMember "scopes" parsed with
                | None -> Ok []
                | Some (JObject m) ->
                    let rec go acc rest =
                        match rest with
                        | [] -> Ok (List.rev acc)
                        | (prefix, JObject specifiers) :: tail ->
                            match WhatwgUrl.parse prefix baseRecord with
                            | None ->
                                warn (sprintf "Ignored import map scope \"%s\": not a valid URL." prefix)
                                go acc tail
                            | Some prefixUrl ->
                                let key = WhatwgUrl.href prefixUrl
                                let acc = acc |> List.filter (fun (k, _) -> k <> key)
                                go ((key, normalizeSpecifierMap specifiers baseRecord warn) :: acc) tail
                        | (prefix, _) :: _ ->
                            Error (sprintf "TypeError: The value of scope \"%s\" in an import map must be a JSON object." prefix)
                    (match go [] m with Ok l -> Ok (sortDescending l) | Error e -> Error e)
                | Some _ -> Error "TypeError: The value of \"scopes\" in an import map must be a JSON object."
            let integrity =
                match tryMember "integrity" parsed with
                | None -> Ok []
                | Some (JObject m) ->
                    let normalized = ResizeArray<string * string>()
                    for key, value in m do
                        match resolveUrlLike key baseRecord, value with
                        | None, _ -> warn (sprintf "Ignored import map integrity key \"%s\": not a valid URL-like specifier." key)
                        | Some _, (JNull | JBool _ | JNumber | JArray _ | JObject _) ->
                            warn (sprintf "Ignored import map integrity for \"%s\": not a string." key)
                        | Some url, JString metadata ->
                            let k = WhatwgUrl.href url
                            let existing = indexOfKey normalized k
                            if existing >= 0 then normalized.[existing] <- (k, metadata) else normalized.Add((k, metadata))
                    Ok (List.ofSeq normalized)
                | Some _ -> Error "TypeError: The value of \"integrity\" in an import map must be a JSON object."
            for key, _ in members parsed do
                if key <> "imports" && key <> "scopes" && key <> "integrity" then
                    warn (sprintf "Ignored unknown import map key \"%s\"." key)
            match imports, scopes, integrity with
            | Ok i, Ok s, Ok g -> Ok { Imports = i; Scopes = s; Integrity = g }
            | Error e, _, _ | _, Error e, _ | _, _, Error e -> Error e
    with JsonError message -> Error ("SyntaxError: Invalid import map JSON: " + message)

let parse (input: string) (baseUrl: string) = parseWithWarnings input baseUrl ignore

// ---------------------------------------------------------------------------
// Resolution (HTML "resolve a module specifier").

/// One entry of a global's "resolved module set".
type ResolvedRecord = {
    SerializedBaseUrl: string
    Specifier: string
    AsUrlIsSpecial: bool option
}

/// "resolve an imports match": Ok None when no key matches, Error for a blocked or
/// backtracking match.
let private resolveImportsMatch (normalizedSpecifier: string) (asUrl: WhatwgUrl.UrlRecord option) (map: SpecifierMap) : Result<string option, string> =
    let rec go entries =
        match entries with
        | [] -> Ok None
        | (key, resolution) :: rest ->
            if key = normalizedSpecifier then
                match resolution with
                | None -> Error (sprintf "TypeError: Import of \"%s\" is blocked by a null entry in the import map." normalizedSpecifier)
                | Some address -> Ok (Some address)
            elif endsWithSlash key && startsWith normalizedSpecifier key
                 && (match asUrl with None -> true | Some u -> WhatwgUrl.isSpecial u) then
                match resolution with
                | None -> Error (sprintf "TypeError: Import of \"%s\" is blocked by a null entry in the import map." normalizedSpecifier)
                | Some address ->
                    let afterPrefix = normalizedSpecifier.Substring(key.Length)
                    match WhatwgUrl.parse afterPrefix (WhatwgUrl.parse address None) with
                    | None -> Error (sprintf "TypeError: Import of \"%s\" through the import map entry \"%s\" is not a valid URL." normalizedSpecifier key)
                    | Some url ->
                        let serialized = WhatwgUrl.href url
                        if not (startsWith serialized address) then
                            Error (sprintf "TypeError: Import of \"%s\" backtracks above its import map prefix \"%s\"." normalizedSpecifier key)
                        else Ok (Some serialized)
            else go rest
    go map

let private inScope (scopePrefix: string) (serializedBaseUrl: string) =
    scopePrefix = serializedBaseUrl || (endsWithSlash scopePrefix && startsWith serializedBaseUrl scopePrefix)

/// HTML "resolve a module specifier" for a script whose base URL is `baseUrl` (a module's own
/// URL, or the document base URL for an inline module script). Ok is the serialized URL; Error
/// the TypeError's message. `record` receives the resolved-module-set entry of a success.
let resolveSpecifierRecording (map: ImportMap) (record: ResolvedRecord -> unit) (baseUrl: string) (specifier: string) : Result<string, string> =
    let baseRecord = parseBase baseUrl
    let serializedBaseUrl = match baseRecord with Some b -> WhatwgUrl.href b | None -> baseUrl
    let asUrl = resolveUrlLike specifier baseRecord
    let normalizedSpecifier = match asUrl with Some u -> WhatwgUrl.href u | None -> specifier
    let rec scopes entries =
        match entries with
        | [] -> Ok None
        | (prefix, scopeImports) :: rest ->
            if inScope prefix serializedBaseUrl then
                match resolveImportsMatch normalizedSpecifier asUrl scopeImports with
                | Ok None -> scopes rest
                | other -> other
            else scopes rest
    let result =
        match scopes map.Scopes with
        | Ok None ->
            match resolveImportsMatch normalizedSpecifier asUrl map.Imports with
            | Ok None ->
                match asUrl with
                | Some u -> Ok (WhatwgUrl.href u)
                | None ->
                    Error (sprintf "TypeError: Failed to resolve module specifier \"%s\". Relative references must start with either \"/\", \"./\", or \"../\"." specifier)
            | Ok (Some url) -> Ok url
            | Error e -> Error e
        | Ok (Some url) -> Ok url
        | Error e -> Error e
    match result with
    | Ok _ ->
        record { SerializedBaseUrl = serializedBaseUrl; Specifier = normalizedSpecifier
                 AsUrlIsSpecial = asUrl |> Option.map WhatwgUrl.isSpecial }
    | Error _ -> ()
    result

let resolveSpecifier (map: ImportMap) (baseUrl: string) (specifier: string) =
    resolveSpecifierRecording map ignore baseUrl specifier

// ---------------------------------------------------------------------------
// Merging (HTML "merge existing and new import maps").

let private mergeSpecifierMaps (newMap: SpecifierMap) (oldMap: SpecifierMap) (warn: string -> unit) : SpecifierMap =
    let added =
        newMap |> List.filter (fun (specifier, _) ->
            if oldMap |> List.exists (fun (k, _) -> k = specifier) then
                warn (sprintf "Ignored import map rule for \"%s\": an earlier import map defines it." specifier)
                false
            else true)
    sortDescending (oldMap @ added)

/// The global's import map after registering `newMap`, given the global's resolved module set.
let mergeWithWarnings (existing: ImportMap) (resolved: ResolvedRecord list) (newMap: ImportMap) (warn: string -> unit) : ImportMap =
    let mutable scopes = existing.Scopes
    for scopePrefix, scopeImports in newMap.Scopes do
        let impacted (specifierKey: string) =
            resolved |> List.exists (fun r ->
                inScope scopePrefix r.SerializedBaseUrl
                && (specifierKey = r.Specifier
                    || (endsWithSlash specifierKey && startsWith r.Specifier specifierKey
                        && (match r.AsUrlIsSpecial with None -> true | Some special -> special))))
        let scopeImports =
            scopeImports |> List.filter (fun (k, _) ->
                if impacted k then
                    warn (sprintf "Ignored import map rule for \"%s\" in scope \"%s\": a module already resolved it." k scopePrefix)
                    false
                else true)
        match scopes |> List.tryFind (fun (p, _) -> p = scopePrefix) with
        | Some (_, old) ->
            let merged = mergeSpecifierMaps scopeImports old warn
            scopes <- scopes |> List.map (fun (p, m) -> if p = scopePrefix then (p, merged) else (p, m))
        | None -> scopes <- sortDescending ((scopePrefix, scopeImports) :: scopes)
    let mutable integrity = existing.Integrity
    for url, metadata in newMap.Integrity do
        if integrity |> List.exists (fun (u, _) -> u = url) then
            warn (sprintf "Ignored import map integrity for \"%s\": an earlier import map defines it." url)
        else integrity <- integrity @ [ url, metadata ]
    let imports =
        newMap.Imports |> List.filter (fun (k, _) ->
            if resolved |> List.exists (fun r -> startsWith k r.Specifier || (endsWithSlash k && startsWith r.Specifier k)) then
                warn (sprintf "Ignored import map rule for \"%s\": a module already resolved it." k)
                false
            else true)
    { Imports = mergeSpecifierMaps imports existing.Imports warn; Scopes = scopes; Integrity = integrity }

let merge existing resolved newMap = mergeWithWarnings existing resolved newMap ignore

// ---------------------------------------------------------------------------
// Serialization: the normalized map as JSON, which `parse` reads back unchanged (every key and
// address in it is already normalized; it has no line break).

let private writeSpecifierMap (sb: StringBuilder) (map: SpecifierMap) =
    sb.Append('{') |> ignore
    map |> List.iteri (fun i (key, address) ->
        if i > 0 then sb.Append(',') |> ignore
        writeJsonString sb key
        sb.Append(':') |> ignore
        match address with
        | Some a -> writeJsonString sb a
        | None -> sb.Append("null") |> ignore)
    sb.Append('}') |> ignore

let serialize (map: ImportMap) =
    let sb = StringBuilder()
    sb.Append("{\"imports\":") |> ignore
    writeSpecifierMap sb map.Imports
    sb.Append(",\"scopes\":{") |> ignore
    map.Scopes |> List.iteri (fun i (prefix, specifiers) ->
        if i > 0 then sb.Append(',') |> ignore
        writeJsonString sb prefix
        sb.Append(':') |> ignore
        writeSpecifierMap sb specifiers)
    sb.Append("},\"integrity\":{") |> ignore
    map.Integrity |> List.iteri (fun i (url, metadata) ->
        if i > 0 then sb.Append(',') |> ignore
        writeJsonString sb url
        sb.Append(':') |> ignore
        writeJsonString sb metadata)
    sb.Append("}}") |> ignore
    sb.ToString()

/// Resolved-module-set entries as JSON, for the host to hand them to the VM document:
/// [[serializedBaseUrl, specifier, null | true | false (asURL is special)], ...].
let serializeRecords (records: ResolvedRecord list) =
    let sb = StringBuilder()
    sb.Append('[') |> ignore
    records |> List.iteri (fun i r ->
        if i > 0 then sb.Append(',') |> ignore
        sb.Append('[') |> ignore
        writeJsonString sb r.SerializedBaseUrl
        sb.Append(',') |> ignore
        writeJsonString sb r.Specifier
        sb.Append(',') |> ignore
        sb.Append(match r.AsUrlIsSpecial with None -> "null" | Some true -> "true" | Some false -> "false") |> ignore
        sb.Append(']') |> ignore)
    sb.Append(']') |> ignore
    sb.ToString()

/// The entries `serializeRecords` wrote; an empty list for text that is not such an array.
let parseRecords (text: string) : ResolvedRecord list =
    if text = "" then []
    else
        try
            match parseJson text with
            | JArray items ->
                items |> List.choose (fun item ->
                    match item with
                    | JArray [ JString baseUrl; JString specifier; special ] ->
                        let asUrl = match special with JBool b -> Some b | _ -> None
                        Some { SerializedBaseUrl = baseUrl; Specifier = specifier; AsUrlIsSpecial = asUrl }
                    | _ -> None)
            | _ -> []
        with JsonError _ -> []
