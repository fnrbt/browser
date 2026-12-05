/// HTMLFormElement (HTML §4.10.3): submitting and resetting (Events.fs, Forms.fs).
module Browser.DomImpl.HTMLFormElement

open Browser
open Browser.MutableDom
open Browser.DomBindings
open Browser.DomBindings.Types

let is (node: DomNode) = isHtmlElement node && localNameOf node = "form"

/// submit(): submits the form from itself, without the submit event.
let submit (self: DomNode) = Events.submitForm self self true

let requestSubmit (self: DomNode) (submitter: DomNode option) = Events.requestSubmit self submitter

let reset (self: DomNode) = Events.resetForm self
