/// DOMTokenList (DOM §7.1): the token set of an element's attribute (classList).
module Browser.DomImpl.DOMTokenList

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types
open Browser.DomBindings.Collections

let receiver (value: JsValue) =
    match stateOf value with
    | Some state when state.Kind = Kind.tokens -> Some state
    | _ -> None

let get_length (self: CollectionState) = int64 (length self)

let item (self: CollectionState) (index: int64) : string option =
    if index > 2147483647L then None else tokenAt self (int index)

let contains (self: CollectionState) (token: string) =
    ignore (length self)
    self.Tokens.Contains token

let private validate (operation: string) (token: string) =
    if token = "" then
        Binding.throwDomException<unit> "SyntaxError" ("Failed to execute '" + operation + "' on 'DOMTokenList': The token provided must not be empty.")
    if token |> Seq.exists (fun c -> c = ' ' || c = '\t' || c = '\n' || c = '\012' || c = '\r') then
        Binding.throwDomException<unit> "InvalidCharacterError"
            ("Failed to execute '" + operation + "' on 'DOMTokenList': The token provided ('" + token + "') contains HTML space characters, which are not valid in tokens.")

/// The "update steps": the attribute takes the serialized set.
let private update (ctx: VmDom.Context) (self: CollectionState) (tokens: ResizeArray<string>) =
    if (Attributes.value self.Root self.Key).IsSome || tokens.Count > 0 then
        Attributes.set ctx self.Root self.Key (String.concat " " tokens) None

let private current (self: CollectionState) =
    ignore (length self)
    let copy = ResizeArray<string>()
    for i in 0 .. self.Tokens.Count - 1 do copy.Add self.Tokens.[i]
    copy

let private indexOf (set: ResizeArray<string>) (token: string) =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < set.Count do
        if set.[i] = token then found <- i
        i <- i + 1
    found

let private removeToken (set: ResizeArray<string>) (token: string) =
    let i = indexOf set token
    if i >= 0 then set.RemoveAt i

let add (ctx: VmDom.Context) (self: CollectionState) (tokens: string list) =
    for t in tokens do validate "add" t
    let set = current self
    for t in tokens do if not (set.Contains t) then set.Add t
    update ctx self set

let remove (ctx: VmDom.Context) (self: CollectionState) (tokens: string list) =
    for t in tokens do validate "remove" t
    let set = current self
    for t in tokens do removeToken set t
    update ctx self set

let toggle (ctx: VmDom.Context) (self: CollectionState) (token: string) (force: bool option) =
    validate "toggle" token
    let set = current self
    if set.Contains token then
        if force = Some true then true
        else
            removeToken set token
            update ctx self set
            false
    elif force = Some false then false
    else
        set.Add token
        update ctx self set
        true

let replace (ctx: VmDom.Context) (self: CollectionState) (token: string) (newToken: string) =
    validate "replace" token
    validate "replace" newToken
    let set = current self
    let index = indexOf set token
    if index < 0 then false
    else
        let existing = indexOf set newToken
        if existing >= 0 && existing < index then set.RemoveAt index
        elif existing > index then
            set.[index] <- newToken
            set.RemoveAt existing
        else set.[index] <- newToken
        update ctx self set
        true

let supports (self: CollectionState) (token: string) : bool =
    if isHtmlElement self.Root then
        let lower = token.ToLowerInvariant()
        match self.Key, localNameOf self.Root with
        | "rel", "link" ->
            match lower with
            | "stylesheet" | "preload" | "modulepreload" | "icon" | "shortcut"
            | "prefetch" | "preconnect" | "dns-prefetch" | "canonical" | "alternate" | "manifest" -> true
            | _ -> false
        | "sandbox", "iframe" ->
            match lower with
            | "allow-downloads" | "allow-forms" | "allow-modals" | "allow-orientation-lock"
            | "allow-pointer-lock" | "allow-popups" | "allow-popups-to-escape-sandbox"
            | "allow-presentation" | "allow-same-origin" | "allow-scripts"
            | "allow-storage-access-by-user-activation" | "allow-top-navigation"
            | "allow-top-navigation-by-user-activation" | "allow-top-navigation-to-custom-protocols" -> true
            | _ -> false
        | "rel", ("a" | "area" | "form") ->
            match lower with
            | "noopener" | "noreferrer" | "opener" | "nofollow" | "external"
            | "help" | "license" | "next" | "prev" | "search" | "tag"
            | "author" | "bookmark" | "privacy-policy" | "terms-of-service" -> true
            | _ -> false
        | _ ->
            Binding.typeError<bool> ("Failed to execute 'supports' on 'DOMTokenList': The DOMTokenList associated with '" + self.Key + "' has no supported tokens.")
    else
        Binding.typeError<bool> ("Failed to execute 'supports' on 'DOMTokenList': The DOMTokenList associated with '" + self.Key + "' has no supported tokens.")

let get_value (self: CollectionState) = Attributes.value self.Root self.Key |> Option.defaultValue ""

let set_value (ctx: VmDom.Context) (self: CollectionState) (value: string) =
    Attributes.set ctx self.Root self.Key value None
