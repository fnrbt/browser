module BarrierMutationBench

// Escaping closures force mutable slots onto the heap; both readers must see the last store.
let cells seed =
    let mutable a = [seed]
    let mutable b = [seed + 1]
    let set x y = a <- x; b <- y
    let checksum () = List.head a + List.head b
    set, checksum

let mutationBench (iterations:int) =
    let set, checksum = cells 0
    let mutable sum = 0L
    for i = 1 to iterations do
        let x = [i]
        let y = [i + 1]
        for j = 1 to 256 do
            set x y
            set y x
        sum <- sum + int64 (checksum ())
    sum
