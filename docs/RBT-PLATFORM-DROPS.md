# Rbt.Platform: file drops on Wayland (the package change)

Status: proposal. Nothing is published; the browser keeps Rbt.Platform 0.1.0 until this is
built, checked headed on both backends, and released by tag push (see the Forge notes).

## Where things stand

- **X11.** The browser takes OS file drops itself: `app/src/Shell/Xdnd.fs` speaks XDND v5
  through `X11Window.OnClientMessage` (event 33) and `X11Window.Client`. One gap: the package
  passes only ClientMessage events out, so after `ConvertSelection` the browser cannot see
  `SelectionNotify` (event 31) and polls `GetProperty` every 20 ms (up to 2 s) instead.
- **Wayland.** No drop reaches the browser. `WaylandWindow` binds `wl_compositor`, `wl_shm`,
  `wl_seat`, `xdg_wm_base`, `zwp_text_input_manager_v3`, `zwp_linux_dmabuf_v1`,
  `wp_cursor_shape_manager_v1` and `zxdg_decoration_manager_v1`; it never binds
  `wl_data_device_manager`, and it exposes no hook through which the browser could (its
  client, seat id and object table are internal). What the change needs is already in the
  package:
  - `WlProtocol` already has the codecs generated from wayland.xml: `WlDataDeviceEvent`
    (DataOffer, Enter, Leave, Motion, Drop, Selection), `WlDataOfferEvent` (Offer,
    SourceActions, Action), `encodeWlDataDeviceManagerGetDataDevice`,
    `encodeWlDataOfferAccept / Receive / Finish / SetActions / Destroy`.
  - `WaylandClient` already passes file descriptors both ways (`SendWithFds`,
    `ExtractFds`), as `wl_shm.create_pool` and the keymap already use.

## The change

### 1. Wayland: a data device per seat (WaylandWindow)

1. `HandleRegistryGlobal`: bind `wl_data_device_manager` at min(version, 3). When the manager
   and the seat are both bound, send `get_data_device(new id, seat)` and register the id as
   `wl_data_device`.
2. `HandleEvent`, `wl_data_device`:
   - `data_offer(id)`: register `id` as `wl_data_offer` and start an empty MIME list for it.
     Its `offer(mime)` events, which follow at once, fill the list.
   - `enter(serial, surface, x, y, offer)`: keep the serial and the offer. If the list has
     `text/uri-list`, send `accept(serial, "text/uri-list")`, and with version 3 also
     `set_actions(copy, copy)`. Otherwise send `accept(serial, null)`. Then call `OnDragOver`
     (below) with the position, converted as `wl_pointer.motion` positions are (wl_fixed / 256,
     times the buffer scale the pointer path uses).
   - `motion(time, x, y)`: call `OnDragOver`. If it refuses, `accept(serial, null)`.
   - `leave`: `destroy` the offer, forget it, and call `OnDragLeave`.
   - `drop`:
     - Make a pipe with `pipe2(O_CLOEXEC)`.
     - Send `receive("text/uri-list", fd)`, passing the write end in `SendWithFds`, then close
       the write end here.
     - Read the read end to EOF on the window's io_uring loop. The dispatch thread must not
       block: the source client writes only after the compositor forwards the request.
     - Then send `finish` (version 3 only) and `destroy` the offer.
     - Parse the URI list (the rules of `Xdnd.pathsOfUriList`: skip `#` lines, keep only
       `file:` URIs, percent-decode them, drop `localhost`) and call
       `OnFileDrop x y paths` with the last drag position.
   - `selection(offer)`: the clipboard offer. It is not needed for drops. It is listed here
     because it is the same object and could later replace the browser's own paste path.
3. Lifetimes: an offer replaced by a newer `data_offer` before `enter` is destroyed. A leave
   with no drop destroys its offer. A read that fails gives `OnFileDrop` no paths, never an
   exception on the dispatch thread.

### 2. The hooks, on both window types

Callback properties, as `X11Window.OnClientMessage` is. `InputEvent` gets no new cases:
consumers match it exhaustively (the browser's `handleInput` has no wildcard), so a new case
would compile with only an incomplete-match warning and fail at run time.

```fsharp
/// The pointer drags data over the window, at window coordinates (physical pixels). Return
/// whether the window takes a drop there (the drag source shows "copy" or "no").
member val OnDragOver: (float -> float -> bool) option = None with get, set
/// The drag left the window, or its drop was refused.
member val OnDragLeave: (unit -> unit) option = None with get, set
/// Files dropped at window coordinates: local paths, in the order the source gave them.
member val OnFileDrop: (float -> float -> string list -> unit) option = None with get, set
```

The callbacks run on the window's event-loop thread, as `OnClientMessage` does. The
browser marshals them to its UI turn (`window.SetTimeout 0`), as it does for XDND today.

### 3. X11: move XDND into the package

`Xdnd.fs` is X11 protocol code: atom interning, `XdndAware`, the XdndEnter, XdndPosition,
XdndStatus, XdndLeave, XdndDrop and XdndFinished exchange, and `TranslateCoordinates`. It
belongs next to `X11Window`, behind the same three hooks. Inside the package it can wait for
`SelectionNotify` (event 31 on the window, property `BROWSER_XDND_DROP` or a package-named
one) instead of polling. Until it moves, a smaller step would let the browser stop polling:
an `OnEvent: (byte[] -> int -> bool) option` passthrough for event types other than 33.

### 4. Browser side, once released

- `createWindow`: on Wayland, set `OnFileDrop` to the same handler as X11. That handler reads
  the files (64 MiB cap), converts to content coordinates with `vmContentPoint`, and sends
  `VmWire.DropFiles` to the active VM tab.
- `OnDragOver`: answer from the content area: no drop on the browser chrome.
- `Xdnd.fs` is deleted when the X11 hooks exist. `tools/xdnd-drag.py` remains the X11 test
  source.

## Checks before a release

- Unit: the URI-list parser (CRLF lines, comments, `file://localhost/`, percent escapes,
  non-file URIs skipped).
- Headed, Wayland:
  - Drop one file, then two files, from a file manager onto `<input type=file multiple>`
    in a page on the VM engine.
  - The drop log page from the X11 check (`input:2,change:a.txt+b.png`) must give the same
    result.
  - Version-1 managers: no `finish` or `set_actions` may be sent.
  - A drag that leaves the window must destroy its offer (no leak across 100 drags).
- Headed, X11: `tools/xdnd-drag.py :97 x y file...` gives the same results through the
  package hooks as through `Xdnd.fs` today.
- A drop over the browser chrome is refused (the source shows "no").
