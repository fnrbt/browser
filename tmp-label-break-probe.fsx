#r "js/bin/Debug/net10.0/Js.dll"

let run label source =
    try
        let text = Js.Program.runPageScriptToString source
        printfn "%s => %s" label text
    with ex ->
        printfn "%s EXN %s" label ex.Message

run "label-break-basic" "function f(){ var out='a'; b:{ out+='b'; break b; out+='c'; } out+='d'; return out } f()"
run "label-break-if" "function f(e){ var out='a'; if(e)b:{ out+='b'; break b; out+='c'; } out+='d'; return out } f(true)"
run "label-break-if-false" "function f(e){ var out='a'; if(e)b:{ out+='b'; break b; out+='c'; } out+='d'; return out } f(false)"
run "label-break-yq-shape" "function f(flag){ var out='a', e, x; if(e=flag){ if(x=e!==0)b:{ x=[1]; if(x.length>0) for(var g=0; g<x.length; g++) if('mm_is'===x[g]){ x=true; break b } x=false } x ? out+='t' : out+='f' } out+='d'; return out } f(true)"
