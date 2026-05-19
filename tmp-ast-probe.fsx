#r "js/bin/Debug/net10.0/Js.dll"

let print code =
    printfn "-- %s" code
    let ast = Js.Lang.Parser.parse code
    printfn "%A" ast

print "function Td(){console.log('x'); function a(){throw Error();} console.log('y'); return a};"
print "Td=function(){console.log('x'); function a(){throw Error();} console.log('y'); return a};"
