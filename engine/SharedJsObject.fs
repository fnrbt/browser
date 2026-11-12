namespace Browser

open System

/// Opts a record into ordinary JavaScript-object storage in the typed compiler.
/// The attribute has no effect on the .NET representation.
[<AttributeUsage(AttributeTargets.Class ||| AttributeTargets.Struct, AllowMultiple = false)>]
type SharedJsObjectAttribute() =
    inherit Attribute()
