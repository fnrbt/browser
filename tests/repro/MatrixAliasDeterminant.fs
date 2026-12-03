module MatrixAliasDeterminant

module Ops =
    let det (a: float, b: float) (c: float, d: float) = a*d - b*c

    let mutable stages = 0
    let staged left =
        stages <- stages + 1
        fun right -> det left right

let private alias = Ops.det
let private direct left right = Ops.det left right
let private stagedAlias = Ops.staged

let detAlias (n: int) = int64 (alias (float n, 2.) (3., 4.))
let detDirect (n: int) = int64 (direct (float n, 2.) (3., 4.))

// The same two-arrow type can describe an effectful unary stage. Its effect
// happens when the partial is created, not each time its result is called.
let detStaged (n: int) =
    Ops.stages <- 0
    let later = stagedAlias (float n, 2.)
    let early = Ops.stages
    let first = later (3., 4.)
    let second = later (1., 5.)
    int64 (1000*early + 100*Ops.stages) + 10L * int64 first + int64 second
