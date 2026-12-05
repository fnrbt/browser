/// MutationRecord (DOM §4.3.3).
module Browser.DomImpl.MutationRecord

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let receiver (value: JsValue) = JsInterop.tryShared<MutationRecordState> value

let get_type (self: MutationRecordState) = self.Type
let get_target (self: MutationRecordState) = self.Target

let get_addedNodes (self: MutationRecordState) =
    match self.AddedList with
    | Some list -> list
    | None ->
        let list = Collections.staticNodeList self.Added
        self.AddedList <- Some list
        list

let get_removedNodes (self: MutationRecordState) =
    match self.RemovedList with
    | Some list -> list
    | None ->
        let list = Collections.staticNodeList self.Removed
        self.RemovedList <- Some list
        list

let get_previousSibling (self: MutationRecordState) = self.Previous
let get_nextSibling (self: MutationRecordState) = self.Next
let get_attributeName (self: MutationRecordState) = self.AttributeName
let get_attributeNamespace (self: MutationRecordState) = self.AttributeNamespace
let get_oldValue (self: MutationRecordState) = self.OldValue
