/// The ValueShape lattice of the typed FCS front-end (TypedLower.fs) and its emitters.
module FSharpLayoutCompiler.LayoutShapes

open Js.IR.Types

type IntSign =
    | Signed
    | Unsigned

type ValueShape =
    | UnknownValue
    | RecordValue of string
    | GenericRecordValue of string * string list
    | AnonRecordValue of (string * ValueShape) list
    | UnionValue of string
    | EnumValue of string
    | IntValue of Width * IntSign
    | CharValue
    // Tagged JS/F# number value. Raw F# float64 bits use RawFloat64Value.
    | FloatValue
    | RawFloat64Value
    | StringValue
    | OptionValue of ValueShape
    | ValueOptionValue of ValueShape
    | ResultValue of ValueShape * ValueShape
    | ChoiceValue of ValueShape list
    | LazyValue of ValueShape
    | TupleValue of ValueShape list
    | ArrayValue of ValueShape
    | Array2DValue of ValueShape
    | JsArrayValue of ValueShape
    | ResizeArrayValue of ValueShape
    | DictionaryValue of ValueShape * ValueShape
    | HashSetValue of ValueShape
    | StackValue of ValueShape
    | StringBuilderValue
    | AssemblyValue
    | MemoryStreamValue
    | CompressionStreamValue
    | ResourceStreamValue
    | ClassValue of string * ValueShape list
    | ArrayBackedListValue of ValueShape
    | ListValue of ValueShape
    | MapValue
    | TypedMapValue of ValueShape * ValueShape
    | TypedSetValue of ValueShape
    | StaticStringMapValue of helperName: string * valueShape: ValueShape
    | FunctionValue of ValueShape list * ValueShape
    | RegexMatchCollectionValue
    | RegexGroupCollectionValue
    | RegexMatchValue
    | RegexGroupValue
