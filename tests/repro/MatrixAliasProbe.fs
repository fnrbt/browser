module Browser.MatrixAliasProbe
open Browser.Svg.Geometry
let private mul = Svg.Transform.mulMatrix
let private compose = Svg.Transform.composeMatrix
let matrixAlias (n:int) =
    let ts,uw,uh = viewport (Map.ofList ["viewBox","0 0 10 10"]) 100. 100.
    let a,b,c,d,e,f = mul (translation 0. 0.) (compose ts)
    int64 (float n + a+b+c+d+e+f+uw+uh)

// Keep each application visible to the compiler exactly as written; passing the
// aliases to a common higher-order driver would introduce another indirect call.
let private mulDirect a b = Svg.Transform.mulMatrix a b
let private composeDirect ts = Svg.Transform.composeMatrix ts
let matrixDirect (n:int) =
    let ts,uw,uh = viewport (Map.ofList ["viewBox","0 0 10 10"]) 100. 100.
    let a,b,c,d,e,f = mulDirect (translation 0. 0.) (composeDirect ts)
    int64 (float n + a+b+c+d+e+f+uw+uh)
let matrixMulAlias (n:int) =
    let ts,uw,uh = viewport (Map.ofList ["viewBox","0 0 10 10"]) 100. 100.
    let a,b,c,d,e,f = mul (translation 0. 0.) (composeDirect ts)
    int64 (float n + a+b+c+d+e+f+uw+uh)
let matrixComposeAlias (n:int) =
    let ts,uw,uh = viewport (Map.ofList ["viewBox","0 0 10 10"]) 100. 100.
    let a,b,c,d,e,f = mulDirect (translation 0. 0.) (compose ts)
    int64 (float n + a+b+c+d+e+f+uw+uh)
