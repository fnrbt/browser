namespace Browser

/// A tagged JavaScript value in the active VM world. The typed front end keeps
/// this nominal reference representation rooted; it is never a raw integer.
[<Sealed>]
type JsValue private () = class end

/// VM intrinsics implemented by the F# language pack. They are not callable by
/// the managed rendering oracle, which has no active JavaScript heap value.
module JsInterop =
    let private outsideVm () =
        invalidOp "JavaScript interop requires the compiled document world"

    let ofShared<'T> (_value: 'T) : JsValue = outsideVm ()
    let tryShared<'T> (_value: JsValue) : 'T option = outsideVm ()

    /// Callback arguments are a JS array, not a copied F# array.
    let export (_name: string) (_arity: int) (_callback: JsValue -> JsValue -> JsValue) : JsValue = outsideVm ()
    /// Like export, but also gives the interface object [[Construct]].
    let exportConstructor (_name: string) (_arity: int) (_callback: JsValue -> JsValue -> JsValue) : JsValue = outsideVm ()
    /// A JS function whose callback receives the receiver, the number of arguments given (an
    /// integer JsValue) and exactly N arguments (undefined when absent, extras dropped): no
    /// argument array. `arity` is the function's `length`.
    let export0 (_name: string) (_arity: int) (_callback: JsValue -> JsValue -> JsValue) : JsValue = outsideVm ()
    let export1 (_name: string) (_arity: int) (_callback: JsValue -> JsValue -> JsValue -> JsValue) : JsValue = outsideVm ()
    let export2 (_name: string) (_arity: int) (_callback: JsValue -> JsValue -> JsValue -> JsValue -> JsValue) : JsValue = outsideVm ()
    let export3 (_name: string) (_arity: int) (_callback: JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue) : JsValue = outsideVm ()
    let export4 (_name: string) (_arity: int) (_callback: JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue) : JsValue = outsideVm ()
    let export5 (_name: string) (_arity: int) (_callback: JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue) : JsValue = outsideVm ()
    let export6 (_name: string) (_arity: int) (_callback: JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue -> JsValue) : JsValue = outsideVm ()
    let invoke (_callee: JsValue) (_receiver: JsValue) (_arguments: JsValue) : JsValue = outsideVm ()
    /// `invoke`, but an exception the callee throws is passed to `onThrow` (called with
    /// undefined as `this` and the thrown value) and its result returned.
    let invokeCatching (_callee: JsValue) (_receiver: JsValue) (_arguments: JsValue) (_onThrow: JsValue) : JsValue = outsideVm ()
    /// The engine's CreateDynamicFunction, a function of (name, parameters, body, scopes):
    /// `parameters` an array of parameter names (or a string parsed as FormalParameters),
    /// `body` parsed alone as FunctionBody, `scopes` an array of objects (innermost first) on
    /// the function's scope chain before the global scope, or undefined. A body or parameter
    /// list that does not parse throws a SyntaxError.
    let dynamicFunctionCreator () : JsValue = outsideVm ()
    /// 0 undefined, 1 null, 2 false, 3 true, 4 number, 5 string, 6 array, 7 object, 8 function,
    /// 9 other (a symbol), 10 bigint.
    let valueKind (_value: JsValue) : int = outsideVm ()

    let undefined () : JsValue = outsideVm ()
    let nullValue () : JsValue = outsideVm ()
    let isNullOrUndefined (_value: JsValue) : bool = outsideVm ()
    let isCallable (_value: JsValue) : bool = outsideVm ()
    let strictEquals (_left: JsValue) (_right: JsValue) : bool = outsideVm ()
    let ofBoolean (_value: bool) : JsValue = outsideVm ()
    let toBoolean (_value: JsValue) : bool = outsideVm ()
    let ofInt (_value: int) : JsValue = outsideVm ()
    let toInt (_value: JsValue) : int = outsideVm ()
    let ofNumber (_value: float) : JsValue = outsideVm ()
    let toNumber (_value: JsValue) : float = outsideVm ()
    let ofString (_value: string) : JsValue = outsideVm ()
    let toString (_value: JsValue) : string = outsideVm ()

    let globalThis () : JsValue = outsideVm ()
    let newObject () : JsValue = outsideVm ()
    let get (_target: JsValue) (_name: string) : JsValue = outsideVm ()
    let set (_target: JsValue) (_name: string) (_value: JsValue) : unit = outsideVm ()
    let has (_target: JsValue) (_name: string) : bool = outsideVm ()
    let delete (_target: JsValue) (_name: string) : bool = outsideVm ()

    let newArray (_length: int) : JsValue = outsideVm ()
    let arrayLength (_array: JsValue) : int = outsideVm ()
    let getIndex (_array: JsValue) (_index: int) : JsValue = outsideVm ()
    let setIndex (_array: JsValue) (_index: int) (_value: JsValue) : unit = outsideVm ()

    let throwValue<'T> (_value: JsValue) : 'T = outsideVm ()
    let typeError<'T> (_message: string) : 'T = outsideVm ()
    let copyViewToBytes (_view: JsValue) (_dest: byte[]) : int = outsideVm ()
    let copyBytesToView (_view: JsValue) (_src: byte[]) : int = outsideVm ()
    let stageViewToCanvasShm (_view: JsValue) (_expectedBytes: int) : int = outsideVm ()
