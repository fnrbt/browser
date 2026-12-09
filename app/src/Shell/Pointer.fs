module App.Shell.Pointer

open Wisp.Layout

// A layout effect can replace the pressed subtree between events.
let rec private capturedOrigin (root: Element) (e: Element) x y =
    let x, y = x + e.X, y + e.Y
    if obj.ReferenceEquals(root, e) then ValueSome(struct (x, y))
    else
        match e.Parent with
        | Some parent when parent.Children.Contains e -> capturedOrigin root parent x y
        | _ -> ValueNone

/// Retain the pressed element for drags and releases outside its bounds.
type Pointer() =
    let mutable captured = ValueNone
    let mutable hovered: (bool -> unit) option = None

    member _.Down(root: Element, x: float, y: float) =
        match hitTest root x y with
        | Some(e, lx, ly) ->
            captured <- ValueSome(struct (root, e))
            e.OnPointer |> Option.iter (fun handle -> handle Down lx ly)
            true
        | None ->
            captured <- ValueNone
            false

    member private _.Capture(kind, x, y) =
        match captured with
        | ValueSome(struct (root, e)) ->
            match capturedOrigin root e 0.0 0.0 with
            | ValueSome(struct (ax, ay)) ->
                e.OnPointer |> Option.iter (fun handle -> handle kind (x - ax) (y - ay))
            | ValueNone -> captured <- ValueNone
        | ValueNone -> ()

    member this.Up(x, y) =
        this.Capture(Up, x, y)
        captured <- ValueNone

    member this.Move(root: Element, x, y) =
        this.Capture(Move, x, y)
        let next = hoverTest root x y
        if not (obj.ReferenceEquals(next, hovered)) then
            hovered |> Option.iter (fun handle -> handle false)
            next |> Option.iter (fun handle -> handle true)
            hovered <- next

    member _.Leave() =
        hovered |> Option.iter (fun handle -> handle false)
        hovered <- None

    member this.Cancel() =
        this.Leave()
        captured <- ValueNone
