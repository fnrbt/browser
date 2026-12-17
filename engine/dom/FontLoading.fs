/// CSS Font Loading for URL-backed faces. The VM owns faces, promises and set membership;
/// the existing resource query decodes WOFF/WOFF2 and supplies the same sfnt to both engines.
module Browser.DomBindings.FontLoading

open System
open System.Collections.Generic
open Browser
open Browser.MutableDom

type private Status = Unloaded | Loading | Loaded of int | Failed of string * string

type private Capability = { Promise: JsValue; Resolve: JsValue; Reject: JsValue }

[<SharedJsObject>]
type private Face =
    { Family: string
      FamilyKey: string
      Style: string
      Weight: string
      Display: string
      Range: string
      WeightMin: int
      WeightMax: int
      Ranges: (int * int) list
      mutable Sources: string list
      mutable Status: Status
      mutable Promise: Capability option
      mutable InActiveSet: bool
      CssConnected: bool
      CssUrl: string option }

[<SharedJsObject>]
type private FaceSet =
    { Members: ResizeArray<JsValue * Face>
      Active: bool
      mutable Ready: Capability option
      mutable ReadySettled: bool }

let private createCapability (realm: Binding.Realm) =
    let callbacks = JsInterop.newArray 2
    let executor = JsInterop.export2 "fontPromiseExecutor" 2 (fun _ _ resolve reject ->
        JsInterop.setIndex callbacks 0 resolve
        JsInterop.setIndex callbacks 1 reject
        JsInterop.undefined ())
    let promise = Binding.construct realm (JsInterop.get realm.Global "Promise") [executor]
    { Promise = promise; Resolve = JsInterop.getIndex callbacks 0; Reject = JsInterop.getIndex callbacks 1 }

let private domError (realm: Binding.Realm) name message =
    Binding.construct realm (JsInterop.get realm.Global "DOMException") [JsInterop.ofString message; JsInterop.ofString name]

let private finishPromise realm (face: Face) value =
    match face.Promise with
    | Some callbacks ->
        match face.Status with
        | Loaded _ -> Binding.callWith callbacks.Resolve (JsInterop.undefined ()) [value] |> ignore
        | Failed (name, message) ->
            Binding.callWith callbacks.Reject (JsInterop.undefined ()) [domError realm name message] |> ignore
        | _ -> ()
    | None -> ()

let private promiseFor realm (face: Face) value =
    match face.Promise with
    | Some callbacks -> callbacks.Promise
    | None ->
        let callbacks = createCapability realm
        face.Promise <- Some callbacks
        finishPromise realm face value
        callbacks.Promise

let private parseWeight (text: string) =
    let number (s: string) =
        match s with
        | "normal" -> Some 400
        | "bold" -> Some 700
        | _ -> match Int32.TryParse s with true, w when w >= 1 && w <= 1000 -> Some w | _ -> None
    match text.Split([|' '; '\t'; '\r'; '\n'|], StringSplitOptions.RemoveEmptyEntries) |> Array.toList with
    | [a] -> number a |> Option.map (fun n -> n, n)
    | [a; b] ->
        match number a, number b with Some lo, Some hi when lo <= hi -> Some (lo, hi) | _ -> None
    | _ -> None

let private italic (face: Face) = face.Style <> "normal"

let private affectsText (face: Face) (text: string) =
    if text.Length = 0 then false
    elif face.Ranges.IsEmpty then true
    else
        let mutable i = 0
        let mutable matches = false
        while not matches && i < text.Length do
            let high = int text.[i]
            i <- i + 1
            let mutable cp = high
            if high >= 0xD800 && high <= 0xDBFF && i < text.Length then
                let low = int text.[i]
                if low >= 0xDC00 && low <= 0xDFFF then
                    cp <- 0x10000 + (high - 0xD800) * 0x400 + low - 0xDC00
                    i <- i + 1
            for lo, hi in face.Ranges do
                if cp >= lo && cp <= hi then matches <- true
        matches

let private requesterScore desired (face: Face) =
    let closest = max face.WeightMin (min desired face.WeightMax)
    Fonts.fontWeightPreference desired closest

let private matching (set: FaceSet) (families: string list) weight wantItalic text =
    [ for family in families do
        let normalized = family.ToLowerInvariant()
        let mutable best = Int32.MaxValue
        let score (face: Face) = (if italic face = wantItalic then 0 else 4096) + requesterScore weight face
        for _, face in set.Members do
            if face.FamilyKey = normalized then best <- min best (score face)
        if best <> Int32.MaxValue then
            for value, face in set.Members do
                if face.FamilyKey = normalized && score face = best && affectsText face text then
                    yield value, face ]

let private invalidate (doc: VmDocument.Document) =
    VmDocument.invalidateResourceLayout doc
    doc.InvalidationVersion <- doc.InvalidationVersion + 1

let private setRegistration (doc: VmDocument.Document) (face: Face) (handle: int) adding =
    let weights = [face.WeightMin; face.WeightMax; 400; 700] |> List.distinct
    let mutable changed = false
    for weight in weights do
        if face.WeightMin <= weight && weight <= face.WeightMax then
            let applied =
                if adding then Fonts.addScriptFont doc.Fonts face.Family weight (italic face) handle
                else Fonts.removeScriptFont doc.Fonts face.Family weight (italic face) handle
            if applied then changed <- true
    if changed then invalidate doc

let private changeMembership doc (face: Face) adding =
    face.InActiveSet <- adding
    if not face.CssConnected then
        match face.Status with
        | Loaded handle -> setRegistration doc face handle adding
        | _ -> ()

let private appendHex (sb: System.Text.StringBuilder) (value: int) =
    let hex = "0123456789ABCDEF"
    if value <= 0 then sb.Append('0') |> ignore
    else
        let mutable v = value
        let digits = ResizeArray<char>()
        while v > 0 do
            digits.Add(hex.[v &&& 15])
            v <- v >>> 4
        for i in digits.Count - 1 .. -1 .. 0 do
            sb.Append(digits.[i]) |> ignore

let private formatUnicodeRanges (ranges: (int * int) list) =
    if ranges.IsEmpty then "U+0-10FFFF"
    else
        let sb = System.Text.StringBuilder()
        let mutable first = true
        for lo, hi in ranges do
            if not first then sb.Append(", ") |> ignore
            first <- false
            sb.Append("U+") |> ignore
            appendHex sb lo
            if hi <> lo then
                sb.Append('-') |> ignore
                appendHex sb hi
        sb.ToString()

let mutable private pollDocumentFonts: unit -> unit = ignore
let mutable private detachFontLoading: unit -> unit = ignore
let checkpoint () = pollDocumentFonts ()
let detach () =
    pollDocumentFonts <- ignore
    detachFontLoading ()
    detachFontLoading <- ignore

let install (realm: Binding.Realm) (doc: VmDocument.Document) =
    let pending = ResizeArray<JsValue * Face>()
    let faceOf value = Binding.receiverOf "FontFace" JsInterop.tryShared<Face> value
    let setOf value = Binding.receiverOf "FontFaceSet" JsInterop.tryShared<FaceSet> value
    let indexOf (set: FaceSet) value =
        let mutable i = 0
        while i < set.Members.Count && not (JsInterop.strictEquals (fst set.Members.[i]) value) do i <- i + 1
        i

    let isSetLoading (set: FaceSet) =
        let mutable loading = set.Active && doc.PendingFonts
        if not loading then
            let mutable i = 0
            while not loading && i < set.Members.Count do
                match (snd set.Members.[i]).Status with
                | Loading -> loading <- true
                | _ -> i <- i + 1
        loading

    let updateReady (set: FaceSet) (setValue: JsValue) =
        if isSetLoading set then
            match set.Ready with
            | Some _ when not set.ReadySettled -> ()
            | _ ->
                set.Ready <- Some (createCapability realm)
                set.ReadySettled <- false
        else
            match set.Ready with
            | Some cap when not set.ReadySettled ->
                set.ReadySettled <- true
                Binding.callWith cap.Resolve (JsInterop.undefined ()) [setValue] |> ignore
            | _ -> ()

    let facePrototype =
        Binding.defineInterface realm "FontFace" None 2 (Some (fun this args ->
            Binding.requireArguments "FontFace" "constructor" 2 args
            let family = (Binding.toDOMString (Binding.arg args 0)).Trim().Trim([|'\''; '"'|])
            let source = Binding.toDOMString (Binding.arg args 1)
            let descriptors = Binding.dictionary "FontFace" (Binding.arg args 2)
            let descriptor name fallback =
                let value = Binding.dictionaryValue descriptors name
                if Binding.isUndefined value then fallback else (Binding.toDOMString value).Trim()
            let style = (descriptor "style" "normal").ToLowerInvariant()
            let weight = (descriptor "weight" "normal").ToLowerInvariant()
            let display = (descriptor "display" "auto").ToLowerInvariant()
            let range = descriptor "unicodeRange" "U+0-10FFFF"
            let ranges = Cascade.parseUnicodeRanges range
            let baseUrl = VmDocument.documentBaseUrl doc
            let urls = Cascade.extractFontUrls source |> List.map (doc.Host.Resolve baseUrl)
            let bounds = parseWeight weight
            let lo, hi = Option.defaultValue (400, 400) bounds
            let valid = family <> "" && not urls.IsEmpty && bounds.IsSome && not ranges.IsEmpty
                        && (style = "normal" || style = "italic" || style = "oblique")
            let status = if valid then Unloaded else Failed("SyntaxError", "Invalid font family, source or descriptors.")
            let value = JsInterop.ofShared
                            { Family = family; FamilyKey = family.ToLowerInvariant(); Style = style; Weight = weight
                              Display = display; Range = range
                              WeightMin = lo; WeightMax = hi; Ranges = ranges; Sources = urls; Status = status
                              Promise = None; InActiveSet = false
                              CssConnected = false; CssUrl = None }
            Binding.constructed realm this value))
    for name, get in ["family", (fun (f: Face) -> f.Family); "style", (fun f -> f.Style); "weight", (fun f -> f.Weight)
                      "display", (fun f -> f.Display); "unicodeRange", (fun f -> f.Range)] do
        Binding.attribute realm facePrototype name (fun this -> JsInterop.ofString (get (faceOf this))) None
    Binding.attribute realm facePrototype "status" (fun this ->
        JsInterop.ofString (match (faceOf this).Status with Unloaded -> "unloaded" | Loading -> "loading" | Loaded _ -> "loaded" | Failed _ -> "error")) None
    Binding.attribute realm facePrototype "loaded" (fun this -> promiseFor realm (faceOf this) this) None

    let setPrototype = Binding.defineInterface realm "FontFaceSet" None 0 None
    let sets = Dictionary<int, JsValue>()
    let activeSet = { Members = ResizeArray(); Active = true; Ready = None; ReadySettled = false }
    let activeSetValue = JsInterop.ofShared activeSet
    Binding.setPrototype realm activeSetValue setPrototype
    sets.[doc.DocumentNode.id] <- activeSetValue

    let lastCssSheet : CssParser.StyleSheet option ref = ref None
    let cssFacesByKey = Dictionary<string, JsValue * Face>()
    let syncingCss = ref false
    let syncCssFaces (refreshIfDirty: bool) =
        if not syncingCss.Value then
            syncingCss.Value <- true
            try
                if refreshIfDirty && doc.ResourcesDirty then
                    VmDocument.refreshResources doc
                let sheetChanged =
                    match lastCssSheet.Value with
                    | Some prev -> not (obj.ReferenceEquals(prev, doc.Sheet))
                    | None -> true
                if sheetChanged then
                    lastCssSheet.Value <- Some doc.Sheet
                    let baseUrl = VmDocument.documentBaseUrl doc
                    let nextByKey = Dictionary<string, JsValue * Face>()
                    let nextCssMembers = ResizeArray<JsValue * Face>()
                    for ff in VmDocument.fontFaces doc do
                        let urls =
                            Cascade.extractFontUrls ff.Src
                            |> List.filter (fun u -> Cascade.fontUrlPriority u < 30)
                            |> List.sortBy Cascade.fontUrlPriority
                            |> List.map (doc.Host.Resolve baseUrl)
                        if not urls.IsEmpty then
                            let primaryUrl = urls.Head
                            let familyKey = ff.Family.ToLowerInvariant()
                            let rangeStr = formatUnicodeRanges ff.UnicodeRanges
                            let key =
                                familyKey + "|" + ff.Style + "|" + string ff.Weight + "-" + string ff.WeightMax
                                + "|" + rangeStr + "|" + primaryUrl
                            if not (nextByKey.ContainsKey key) then
                                let entry =
                                    match cssFacesByKey.TryGetValue key with
                                    | true, existing -> existing
                                    | _ ->
                                        let weightStr =
                                            if ff.Weight = ff.WeightMax then string ff.Weight
                                            else string ff.Weight + " " + string ff.WeightMax
                                        let face =
                                            { Family = ff.Family; FamilyKey = familyKey; Style = ff.Style; Weight = weightStr
                                              Display = "auto"; Range = rangeStr
                                              WeightMin = ff.Weight; WeightMax = ff.WeightMax; Ranges = ff.UnicodeRanges
                                              Sources = urls; Status = Unloaded
                                              Promise = None; InActiveSet = true
                                              CssConnected = true; CssUrl = Some primaryUrl }
                                        let value = JsInterop.ofShared face
                                        Binding.setPrototype realm value facePrototype
                                        value, face
                                nextByKey.[key] <- entry
                                nextCssMembers.Add(entry)
                    let scriptMembers = ResizeArray<JsValue * Face>()
                    for entry in activeSet.Members do
                        if not (snd entry).CssConnected then scriptMembers.Add(entry)
                    activeSet.Members.Clear()
                    for entry in nextCssMembers do activeSet.Members.Add(entry)
                    for entry in scriptMembers do activeSet.Members.Add(entry)
                    cssFacesByKey.Clear()
                    for KeyValue(k, entry) in nextByKey do cssFacesByKey.[k] <- entry
                for KeyValue(_, (value, face)) in cssFacesByKey do
                    match face.CssUrl with
                    | Some url ->
                        match doc.WebFontFaces.TryGetValue url with
                        | true, Some (handle, _) ->
                            match face.Status with
                            | Loaded _ -> ()
                            | _ ->
                                face.Status <- Loaded handle
                                finishPromise realm face value
                        | true, None ->
                            match face.Status with
                            | Failed _ -> ()
                            | _ ->
                                face.Status <- Failed("NetworkError", "The font could not be loaded.")
                                finishPromise realm face value
                        | _ ->
                            if doc.PendingWebFonts.Contains url then
                                match face.Status with
                                | Unloaded -> face.Status <- Loading
                                | _ -> ()
                    | None -> ()
                updateReady activeSet activeSetValue
            finally
                syncingCss.Value <- false

    let poll () =
        for i in pending.Count - 1 .. -1 .. 0 do
            let value, face = pending.[i]
            let mutable waiting = false
            let mutable finished = false
            while not waiting && not finished do
                match face.Sources with
                | [] ->
                    face.Status <- Failed("NetworkError", "The font could not be loaded.")
                    finished <- true
                | url :: rest ->
                    match VmDocument.pollWebFont doc url with
                    | VmDocument.FontPending -> waiting <- true
                    | VmDocument.FontLoaded (handle, bytes) when Fonts.prepareWebFont doc.Fonts handle bytes ->
                        face.Status <- Loaded handle
                        if face.InActiveSet && not face.CssConnected then setRegistration doc face handle true
                        finished <- true
                    | _ -> face.Sources <- rest
            if finished then
                pending.RemoveAt i
                face.Sources <- []
                finishPromise realm face value
        updateReady activeSet activeSetValue
    pollDocumentFonts <- (fun () -> syncCssFaces false; poll ())
    detachFontLoading <- (fun () -> doc.OnFontSync <- None)
    doc.OnFontSync <- Some (fun () -> syncCssFaces false)

    let scheduled = ref false
    let pollTask = JsInterop.export0 "loadDocumentFonts" 0 (fun _ _ ->
        scheduled.Value <- false
        poll ()
        JsInterop.undefined ())
    let start (face: Face) value =
        let promise = promiseFor realm face value
        match face.Status with
        | Unloaded ->
            face.Status <- Loading
            pending.Add((value, face))
            updateReady activeSet activeSetValue
            // A load started inside an already-running microtask also gets to the native query.
            if not scheduled.Value then
                scheduled.Value <- true
                Binding.callMethod realm.Global "queueMicrotask" [pollTask] |> ignore
        | _ -> ()
        promise

    Binding.operation0 realm facePrototype "load" 0 (fun this _ -> start (faceOf this) this)

    let documentPrototype = Binding.prototypeOf realm "Document"
    Binding.attribute realm documentPrototype "fonts" (fun this ->
        let node = Binding.receiver "Document" Browser.DomImpl.Document.is this
        if node.id = doc.DocumentNode.id then
            syncCssFaces true
            activeSetValue
        else
            match sets.TryGetValue node.id with
            | true, value -> value
            | _ ->
                let value = JsInterop.ofShared { Members = ResizeArray(); Active = false; Ready = None; ReadySettled = false }
                Binding.setPrototype realm value setPrototype
                sets.[node.id] <- value
                value) None
    Binding.attribute realm setPrototype "size" (fun this ->
        let set = setOf this
        if set.Active then syncCssFaces true
        JsInterop.ofInt set.Members.Count) None
    Binding.attribute realm setPrototype "status" (fun this ->
        let set = setOf this
        if set.Active then syncCssFaces true
        JsInterop.ofString (if isSetLoading set then "loading" else "loaded")) None
    Binding.attribute realm setPrototype "ready" (fun this ->
        let set = setOf this
        if set.Active then syncCssFaces true
        updateReady set this
        match set.Ready with
        | Some cap -> cap.Promise
        | None ->
            let cap = createCapability realm
            set.Ready <- Some cap
            set.ReadySettled <- true
            Binding.callWith cap.Resolve (JsInterop.undefined ()) [this] |> ignore
            cap.Promise) None
    Binding.operation1 realm setPrototype "has" 1 (fun this _ value ->
        let set = setOf this
        if set.Active then syncCssFaces true
        JsInterop.ofBoolean (indexOf set value < set.Members.Count))
    Binding.operation1 realm setPrototype "add" 1 (fun this count value ->
        let set = setOf this
        Binding.requireArgumentCount "FontFaceSet" "add" 1 count
        if set.Active then syncCssFaces true
        let face = faceOf value
        if indexOf set value = set.Members.Count then
            set.Members.Add((value, face))
            if set.Active then changeMembership doc face true
            updateReady set this
        this)
    Binding.operation1 realm setPrototype "delete" 1 (fun this _ value ->
        let set = setOf this
        if set.Active then syncCssFaces true
        let i = indexOf set value
        let removed =
            if i < set.Members.Count then
                let _, face = set.Members.[i]
                if face.CssConnected then false
                else
                    set.Members.RemoveAt i
                    if set.Active then changeMembership doc face false
                    updateReady set this
                    true
            else false
        JsInterop.ofBoolean removed)
    Binding.operation0 realm setPrototype "clear" 0 (fun this _ ->
        let set = setOf this
        if set.Active then syncCssFaces true
        let kept = ResizeArray<JsValue * Face>()
        for entry in set.Members do
            let _, face = entry
            if face.CssConnected then kept.Add(entry)
            elif set.Active then changeMembership doc face false
        set.Members.Clear()
        for entry in kept do set.Members.Add(entry)
        updateReady set this
        JsInterop.undefined ())
    let arrayValues = JsInterop.get (JsInterop.get (JsInterop.get realm.Global "Array") "prototype") "values"
    let iterate (project: JsValue -> JsValue) (this: JsValue) =
        let set = setOf this
        if set.Active then syncCssFaces true
        let array = JsInterop.newArray set.Members.Count
        for i in 0 .. set.Members.Count - 1 do
            JsInterop.setIndex array i (project (fst set.Members.[i]))
        Binding.callWith arrayValues array []
    let valuesFn = JsInterop.export0 "values" 0 (fun this _ -> iterate (fun v -> v) this)
    Binding.defineValue realm setPrototype "values" valuesFn true true true
    Binding.defineValue realm setPrototype "keys"
        (JsInterop.export0 "keys" 0 (fun this _ -> iterate (fun v -> v) this)) true true true
    Binding.defineValue realm setPrototype "entries"
        (JsInterop.export0 "entries" 0 (fun this _ ->
            iterate (fun v ->
                let pair = JsInterop.newArray 2
                JsInterop.setIndex pair 0 v
                JsInterop.setIndex pair 1 v
                pair) this)) true true true
    Binding.defineValue realm setPrototype "forEach"
        (JsInterop.export "forEach" 1 (fun this args ->
            let set = setOf this
            if set.Active then syncCssFaces true
            let callback = Binding.arg args 0
            if not (JsInterop.isCallable callback) then
                Binding.typeError<unit> "Failed to execute 'forEach' on 'FontFaceSet': parameter 1 is not of type 'Function'."
            let thisArg = Binding.arg args 1
            let snapshot = ResizeArray<JsValue>()
            for v, _ in set.Members do snapshot.Add(v)
            for v in snapshot do
                Binding.callWith callback thisArg [ v; v; this ] |> ignore
            JsInterop.undefined ())) true true true
    Binding.defineValueKey realm setPrototype (JsInterop.get (JsInterop.get realm.Global "Symbol") "iterator") valuesFn true false true
    let matchRequest set font text =
        if set.Active then syncCssFaces true
        let text = if Binding.isUndefined text then " " else Binding.toDOMString text
        match CanvasBacking.fontRequest (Binding.toDOMString font) with
        | Some (families, weight, italic) -> Some (matching set families weight italic text)
        | None -> None
    Binding.operation2 realm setPrototype "check" 1 (fun this count font text ->
        let set = setOf this
        Binding.requireArgumentCount "FontFaceSet" "check" 1 count
        match matchRequest set font text with
        | None -> Binding.throwDomException<JsValue> "SyntaxError" "Invalid font shorthand."
        | Some faces ->
            JsInterop.ofBoolean (List.forall (fun (_, face) -> match face.Status with Loaded _ -> true | _ -> false) faces))
    Binding.operation2 realm setPrototype "load" 1 (fun this count font text ->
        let set = setOf this
        Binding.requireArgumentCount "FontFaceSet" "load" 1 count
        let promise = JsInterop.get realm.Global "Promise"
        match matchRequest set font text with
        | None -> Binding.callMethod promise "reject" [domError realm "SyntaxError" "Invalid font shorthand."]
        | Some faces ->
            let promises = JsInterop.newArray faces.Length
            let mutable i = 0
            for value, face in faces do
                JsInterop.setIndex promises i (start face value)
                i <- i + 1
            Binding.callMethod promise "all" [promises])
    syncCssFaces false
