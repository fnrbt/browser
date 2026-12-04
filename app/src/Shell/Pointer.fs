module App.Shell.Pointer

open Wisp.Layout

let rec private origin (e: Element) x y =
    match e.Parent with
    | Some parent -> origin parent (x + e.X) (y + e.Y)
    | None -> x + e.X, y + e.Y

/// Retain the pressed element for drags and releases outside its bounds.
type Pointer() =
    let mutable captured: Element option = None
    let mutable hovered: (bool -> unit) option = None

    member _.Down(root: Element, x: float, y: float) =
        match hitTest root x y with
        | Some(e, lx, ly) ->
            captured <- Some e
            e.OnPointer |> Option.iter (fun handle -> handle Down lx ly)
            true
        | None ->
            captured <- None
            false

    member private _.Capture(kind, x, y) =
        match captured with
        | Some e ->
            let ax, ay = origin e 0.0 0.0
            e.OnPointer |> Option.iter (fun handle -> handle kind (x - ax) (y - ay))
        | None -> ()

    member this.Up(x, y) =
        this.Capture(Up, x, y)
        captured <- None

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
        captured <- None
