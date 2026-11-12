module FSharpJsInteropRegression

open Browser

[<SharedJsObject>]
type Shared = { mutable value: int; mutable label: string }

[<SharedJsObject>]
type Other = { value: int }

let render () =
    let node = { value = 10; label = "before" }
    let exposed = JsInterop.ofShared node
    let state = JsInterop.newObject ()
    JsInterop.set state "node" exposed
    let saved = JsInterop.tryShared<Shared> (JsInterop.get state "node")
    let rejected = JsInterop.tryShared<Other> exposed
    let args = JsInterop.newArray 1
    JsInterop.setIndex args 0 (JsInterop.ofInt 7)
    let mutable count = 0
    let nested =
        JsInterop.export "nested" 0 (fun receiver _ ->
            // Exceed the stress interval while both callback frames hold live values.
            let allocation = JsInterop.newArray 32768
            JsInterop.setIndex allocation 32767 (JsInterop.ofInt 3)
            if JsInterop.strictEquals (JsInterop.get receiver "node") (JsInterop.ofShared node) then
                JsInterop.getIndex allocation 32767
            else JsInterop.ofInt -1000)
    let callback =
        JsInterop.export "test" 1 (fun receiver values ->
            count <- count + 1
            count <- count + JsInterop.toInt (JsInterop.invoke nested receiver (JsInterop.newArray 0))
            node.value <- node.value + JsInterop.toInt (JsInterop.getIndex values 0)
            node.label <- JsInterop.toString (JsInterop.get receiver "label")
            JsInterop.ofShared node)
    JsInterop.set state "label" (JsInterop.ofString "after")
    let result = JsInterop.invoke callback state args
    let wide = JsInterop.ofInt 2000000000
    let same = JsInterop.strictEquals result exposed
    let throwing = JsInterop.export "throwing" 0 (fun _ _ -> JsInterop.throwValue (JsInterop.ofString "thrown"))
    let caught =
        try
            JsInterop.invoke throwing state (JsInterop.newArray 0) |> ignore
            false
        with _ -> true
    let wrongType = JsInterop.tryShared<Shared> (JsInterop.newObject ())
    let wrongPrimitive = JsInterop.tryShared<Shared> (JsInterop.ofInt 23)
    let caughtTypeError =
        try
            JsInterop.typeError<unit> "bad receiver"
            false
        with _ -> true
    if JsInterop.isCallable callback && same && caught && caughtTypeError
       && count = 4 && node.value = 17 && node.label = "after"
       && JsInterop.toInt wide = 2000000000 && JsInterop.arrayLength args = 1
       && JsInterop.toNumber (JsInterop.ofNumber 42.5) = 42.5
       && JsInterop.toBoolean (JsInterop.ofBoolean true)
       && JsInterop.isNullOrUndefined (JsInterop.undefined ())
       && saved.IsSome && rejected.IsNone && wrongType.IsNone && wrongPrimitive.IsNone
       && JsInterop.has state "node" && JsInterop.delete state "node" && not (JsInterop.has state "node") then 1L
    else 0L
