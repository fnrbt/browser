/// Suspension conformance gate (stage S0 of docs/SUSPENSION-DESIGN.md).
/// A table of small self-contained generator / async / finally scripts, each
/// producing one string, checked against an expected string that was obtained
/// from Node 24 (see tools/suspend-conformance-oracle.sh). Cases the engine
/// cannot yet run are registered Xfail: they pass the gate while they fail and
/// fail the gate loudly the moment they start passing. Cases that would hang
/// are Skip and never executed.
module App.Sim.SuspendConformanceTests

type Status =
    | Run
    | Xfail
    | Skip of string

type Case =
    { Category: string
      Name: string
      Status: Status
      Script: string
      Expected: string }

/// Harness prefix: collects output in __log; `log` appends, `all` drains an iterator.
/// Everything the cases observe goes through __log so sync and async cases look alike.
let prefix =
    "globalThis.__log = []; function log(x) { __log.push(String(x)); } "
    + "function all(it) { var o = []; var s = it.next(); while (!s.done) { o.push(s.value); s = it.next(); } return o.join('+'); }\n"

let private c cat name script expected =
    { Category = cat; Name = name; Status = Run; Script = script; Expected = expected }
let private x cat name script expected =
    { Category = cat; Name = name; Status = Xfail; Script = script; Expected = expected }
let private skip reason cat name script expected =
    { Category = cat; Name = name; Status = Skip reason; Script = script; Expected = expected }

let cases : Case list =
  [
    // ---- generators, basic ----
    c "gen-basic" "yield-sequence" """function* g(){yield 1;yield 2;yield 3} log(all(g()))""" "1+2+3"
    c "gen-basic" "return-value" """function* g(){yield 1;return 9} var it=g();var a=it.next(),b=it.next();log(a.value+':'+a.done);log(b.value+':'+b.done)""" "1:false,9:true"
    c "gen-basic" "done-flags" """function* g(){yield 'a'} var it=g(); log(it.next().done); log(it.next().done); log(it.next().done)""" "false,true,true"
    c "gen-basic" "parameters" """function* g(a,b){yield a;yield b;yield a+b} log(all(g(3,4)))""" "3+4+7"
    x "gen-basic" "closure-factory" """function mk(n){return function*(){for(var i=0;i<n;i++) yield i*n}} log(all(mk(3)()))""" "0+3+6"
    c "gen-basic" "independent-objects" """function* g(){yield 1;yield 2} var a=g(),b=g(); log(a.next().value);log(b.next().value);log(a.next().value);log(b.next().value);log(a.next().done)""" "1,1,2,2,true"
    x "gen-basic" "object-method-this" """var o={*g(){yield this.x;yield this.x+1},x:5}; log(all(o.g()))""" "5+6"
    x "gen-basic" "locals-persist" """function* g(){var s=0; s+=1; yield s; s+=10; yield s; s*=2; yield s} log(all(g()))""" "1+11+22"
    c "gen-basic" "iterator-is-self" """function* g(){yield 1} var it=g(); log(it[Symbol.iterator]()===it)""" "true"
    x "gen-basic" "lazy-start" """var started=false; function* g(){started=true; yield 1} var it=g(); log(started); it.next(); log(started)""" "false,true"
    x "gen-basic" "gen-class-method" """class A{*g(){yield 1;yield 2}} log(all(new A().g()))""" "1+2"
    c "gen-basic" "function-expression" """var g=function*(){yield 'x'}; log(all(g()))""" "x"

    // ---- generator state machine ----
    c "gen-state" "next-after-complete" """function* g(){yield 1} var it=g(); it.next();it.next(); var r=it.next(); log(r.value+':'+r.done)""" "undefined:true"
    x "gen-state" "reentrant-next-throws" """var it; function* g(){ try{ it.next() }catch(e){ log(e instanceof TypeError) } yield 1} it=g(); it.next()""" "true"
    x "gen-state" "return-on-suspended-start" """function* g(){log('body'); yield 1} var it=g(); var r=it.return(5); log(r.value+':'+r.done); var s=it.next(); log(s.value+':'+s.done)""" "5:true,undefined:true"
    x "gen-state" "throw-on-suspended-start" """function* g(){log('body');yield 1} var it=g(); try{it.throw(new Error('boom'))}catch(e){log(e.message)} log(it.next().done)""" "boom,true"
    c "gen-state" "return-on-completed" """function* g(){yield 1} var it=g(); it.next();it.next(); var r=it.return(7); log(r.value+':'+r.done)""" "7:true"
    x "gen-state" "throw-on-completed" """function* g(){yield 1} var it=g(); it.next();it.next(); try{it.throw('x')}catch(e){log(e)}""" "x"
    c "gen-state" "return-on-suspended-yield" """function* g(){yield 1;yield 2} var it=g(); it.next(); var r=it.return(3); log(r.value+':'+r.done); log(it.next().done)""" "3:true,true"
    x "gen-state" "throw-on-suspended-uncaught" """function* g(){yield 1; log('no')} var it=g();it.next(); try{it.throw('e')}catch(x){log('caught '+x)} log(it.next().done)""" "caught e,true"
    x "gen-state" "done-after-body-throws" """function* g(){ throw 'bad' } var it=g(); try{it.next()}catch(e){log(e)} var r=it.next(); log(r.done)""" "bad,true"
    c "gen-state" "return-no-argument" """function* g(){yield 1} var it=g(); var r=it.return(); log(r.value+':'+r.done)""" "undefined:true"

    // ---- sent values ----
    x "sent-values" "basic-exchange" """function* g(){var x=yield 1; log('got '+x); var y=yield x*2; log('got '+y); return x+y} var it=g(); log(it.next('ignored').value); log(it.next(10).value); var r=it.next(5); log(r.value+':'+r.done)""" "1,got 10,20,got 5,15:true"
    x "sent-values" "first-next-value-ignored" """function* g(){var x=yield 'a'; log(x)} var it=g(); it.next('FIRST'); it.next('second')""" "second"
    x "sent-values" "yield-as-operand" """function* g(){var a=10; var r=a+(yield 1); log(r)} var it=g(); it.next(); it.next(5)""" "15"
    x "sent-values" "yield-in-call-args" """function f(a,b,c){return a+'/'+b+'/'+c} function* g(){log(f(1,yield 2,3))} var it=g(); it.next(); it.next('X')""" "1/X/3"
    x "sent-values" "yield-in-template" """function* g(){log(`a${yield 1}b${yield 2}c`)} var it=g(); it.next(); it.next('X'); it.next('Y')""" "aXbYc"
    x "sent-values" "yield-in-array-literal" """function* g(){log([yield 1, yield 2, 3].join('-'))} var it=g(); it.next(); it.next('A'); it.next('B')""" "A-B-3"
    x "sent-values" "yield-in-object-literal" """function* g(){var o={a:yield 1,b:yield 2}; log(o.a+':'+o.b)} var it=g(); it.next(); it.next('A'); it.next('B')""" "A:B"
    x "sent-values" "two-yields-in-binary" """function* g(){log((yield 1)+(yield 2))} var it=g(); it.next(); it.next(3); it.next(4)""" "7"
    x "sent-values" "yield-as-condition" """function* g(){var v = (yield 1) ? 'yes':'no'; log(v)} var it=g(); it.next(); it.next(0)""" "no"
    x "sent-values" "yield-in-method-call-args" """var o={f:function(x,y){return this.k+x+y},k:'K'}; function* g(){log(o.f(yield 1, yield 2))} var it=g(); it.next(); it.next('a'); it.next('b')""" "Kab"
    x "sent-values" "bare-yield-receives" """function* g(){var x=yield; log(x)} var it=g(); it.next(); it.next(4)""" "4"

    // ---- control flow ----
    x "control-flow" "if-else" """function* g(n){if(n>1){yield 'big'}else{yield 'small'} yield 'end'} log(all(g(2))+'|'+all(g(0)))""" "big+end|small+end"
    x "control-flow" "while" """function* g(){var i=0; while(i<3){yield i; i++}} log(all(g()))""" "0+1+2"
    x "control-flow" "for" """function* g(){for(var i=0;i<3;i++) yield i*i} log(all(g()))""" "0+1+4"
    x "control-flow" "for-in" """function* g(o){for(var k in o) yield k} log(all(g({a:1,b:2})))""" "a+b"
    x "control-flow" "do-while" """function* g(){var i=0; do{yield i; i++}while(i<3)} log(all(g()))""" "0+1+2"
    x "control-flow" "switch-fallthrough" """function* g(x){switch(x){case 1: yield 'one'; case 2: yield 'two'; break; default: yield 'dflt'} yield 'end'} log(all(g(1))+'|'+all(g(2))+'|'+all(g(9)))""" "one+two+end|two+end|dflt+end"
    x "control-flow" "nested-break-continue" """function* g(){for(var i=0;i<4;i++){ if(i==1) continue; for(var j=0;j<4;j++){ if(j==2) break; yield i+''+j } }} log(all(g()))""" "00+01+20+21+30+31"
    x "control-flow" "labeled-break" """function* g(){outer: for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(j==1&&i==1) break outer; yield i+''+j } } yield 'done'} log(all(g()))""" "00+01+02+10+done"
    x "control-flow" "labeled-continue" """function* g(){outer: for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(j==1) continue outer; yield i+''+j } }} log(all(g()))""" "00+10+20"
    x "control-flow" "for-let-closures" """function* g(){for(let i=0;i<3;i++){ yield function(){return i} }} var fs=[]; var it=g(); var s; while(!(s=it.next()).done) fs.push(s.value); log(fs.map(function(f){return f()}).join('+'))""" "0+1+2"
    x "control-flow" "yield-in-conditional-expr" """function* g(){ var v = true ? yield 1 : yield 2; log(v)} var it=g(); it.next(); it.next('Z')""" "Z"
    x "control-flow" "yield-in-loop-condition" """function* g(){var n=0; while((yield n)!=='stop'){n++} return n} var it=g(); it.next();it.next('a');it.next('b'); var r=it.next('stop'); log(r.value+':'+r.done)""" "2:true"
    x "control-flow" "for-of-inside-generator" """function* g(a){for(var v of a) yield v*2} log(all(g([1,2,3])))""" "2+4+6"

    // ---- try/catch/finally with generators ----
    x "try-gen" "yield-in-try" """function* g(){try{yield 1;yield 2}catch(e){yield 'c'} yield 3} log(all(g()))""" "1+2+3"
    x "try-gen" "throw-caught-by-generator" """function* g(){try{yield 1}catch(e){log('caught '+e); yield 'after'} yield 'end'} var it=g(); it.next(); log(it.throw('E').value); log(it.next().value)""" "caught E,after,end"
    x "try-gen" "yield-in-catch" """function* g(){try{throw 'x'}catch(e){yield 'in catch '+e} yield 'z'} log(all(g()))""" "in catch x+z"
    x "try-gen" "yield-in-finally" """function* g(){try{yield 1}finally{yield 'fin'} yield 2} log(all(g()))""" "1+fin+2"
    x "try-gen" "return-runs-finally" """function* g(){try{yield 1;yield 2}finally{log('cleanup')}} var it=g(); it.next(); var r=it.return(9); log(r.value+':'+r.done)""" "cleanup,9:true"
    x "try-gen" "finally-yields-during-return" """function* g(){try{yield 1}finally{yield 'f'}} var it=g(); it.next(); var a=it.return(7); log(a.value+':'+a.done); var b=it.next(); log(b.value+':'+b.done)""" "f:false,7:true"
    x "try-gen" "finally-overrides-return" """function* g(){try{return 1}finally{return 2}} var r=g().next(); log(r.value+':'+r.done)""" "2:true"
    x "try-gen" "return-value-finally-runs" """function* g(){try{return 'v'}finally{log('fin')}} var r=g().next(); log(r.value)""" "fin,v"
    x "try-gen" "throw-runs-finally-uncaught" """function* g(){try{yield 1}finally{log('fin')}} var it=g(); it.next(); try{it.throw('E')}catch(e){log('out '+e)}""" "fin,out E"
    x "try-gen" "nested-finally-on-return" """function* g(){try{try{yield 1}finally{log('inner')}}finally{log('outer')}} var it=g();it.next();it.return(0)""" "inner,outer"
    x "try-gen" "catch-rethrows" """function* g(){try{yield 1}catch(e){throw 'again '+e}} var it=g(); it.next(); try{it.throw('x')}catch(e){log(e)} log(it.next().done)""" "again x,true"
    x "try-gen" "try-catch-finally-in-loop" """function* g(){for(var i=0;i<3;i++){try{ if(i==1) throw 'e'+i; yield i}catch(e){yield e}finally{log('f'+i)}}} log(all(g()))""" "f0,f1,f2,0+e1+2"
    x "try-gen" "body-throws-uncaught" """function* g(){yield 1; throw new Error('inside')} var it=g(); it.next(); try{it.next()}catch(e){log(e.message)}""" "inside"

    // ---- yield* ----
    c "yield-star" "delegate-to-generator" """function* inner(){yield 1;yield 2} function* outer(){yield 0; yield* inner(); yield 3} log(all(outer()))""" "0+1+2+3"
    x "yield-star" "delegate-to-array" """function* g(){yield* [1,2,3]} log(all(g()))""" "1+2+3"
    x "yield-star" "delegate-to-custom-iterator" """var iter={[Symbol.iterator](){var i=0;return {next(){return i<3?{value:i++,done:false}:{value:'R',done:true}}}}}; function* g(){var r=yield* iter; log('r='+r)} log(all(g()))""" "r=R,0+1+2"
    x "yield-star" "expression-value" """function* inner(){yield 1; return 'ret'} function* outer(){var v=yield* inner(); yield 'got '+v} log(all(outer()))""" "1+got ret"
    x "yield-star" "forwards-next-value" """function* inner(){var a=yield 'i1'; log('inner got '+a); var b=yield 'i2'; log('inner got '+b)} function* outer(){yield* inner()} var it=outer(); it.next('x'); it.next('A'); it.next('B')""" "inner got A,inner got B"
    x "yield-star" "forwards-throw" """function* inner(){try{yield 1}catch(e){log('inner caught '+e); yield 'recovered'}} function* outer(){yield* inner(); yield 'outer-end'} var it=outer(); it.next(); log(it.throw('T').value); log(it.next().value)""" "inner caught T,recovered,outer-end"
    x "yield-star" "forwards-return" """function* inner(){try{yield 1}finally{log('inner fin')}} function* outer(){try{yield* inner()}finally{log('outer fin')}} var it=outer(); it.next(); var r=it.return('R'); log(r.value+':'+r.done)""" "inner fin,outer fin,R:true"
    x "yield-star" "inner-without-throw" """var iter={[Symbol.iterator](){return {next(){return {value:1,done:false}}, return(){log('closed');return {}}}}}; function* g(){yield* iter} var it=g(); it.next(); try{it.throw('x')}catch(e){log(e instanceof TypeError)}""" "closed,true"
    x "yield-star" "delegate-to-string" """function* g(){yield* 'ab'} log(all(g()))""" "a+b"
    c "yield-star" "three-level-chain" """function* a(){yield 1; yield* b()} function* b(){yield 2; yield* c()} function* c(){yield 3} log(all(a()))""" "1+2+3"
    x "yield-star" "return-calls-custom-return" """var iter={[Symbol.iterator](){return {next(){return {value:1,done:false}}, return(v){log('ret '+v);return {value:v,done:true}}}}}; function* g(){yield* iter} var it=g(); it.next(); var r=it.return('Q'); log(r.value+':'+r.done)""" "ret Q,Q:true"
    x "yield-star" "delegate-to-empty" """function* g(){yield* []; yield 'x'} log(all(g()))""" "x"

    // ---- iteration protocol consumers ----
    x "iter-protocol" "for-of-generator" """function* g(){yield 1;yield 2;yield 3} var o=[]; for(var v of g()) o.push(v); log(o.join('+'))""" "1+2+3"
    x "iter-protocol" "for-of-break-calls-return" """function* g(){try{yield 1;yield 2;yield 3}finally{log('closed')}} for(var v of g()){ log(v); if(v==2) break }""" "1,2,closed"
    c "iter-protocol" "spread" """function* g(){yield 1;yield 2} log([...g(),3].join('+'))""" "1+2+3"
    x "iter-protocol" "destructuring-closes" """function* g(){try{yield 1;yield 2;yield 3}finally{log('closed')}} var [a,b]=g(); log(a+':'+b)""" "closed,1:2"
    c "iter-protocol" "array-from" """function* g(){yield 1;yield 2} log(Array.from(g()).join('+'))""" "1+2"
    skip "infinite generator: fails to compile today (unsupported generator body shape) but would hang on for-of/destructuring eager materialisation once it compiles" "iter-protocol" "for-of-infinite-break" """function* nat(){var i=0; while(true) yield i++} for(var v of nat()){ if(v>=3) break } log(v)""" "3"
    skip "infinite generator: fails to compile today (unsupported generator body shape) but would hang on for-of/destructuring eager materialisation once it compiles" "iter-protocol" "for-of-infinite-break-closes" """function* nat(){try{var i=0; while(true) yield i++}finally{log('closed')}} for(var v of nat()){ if(v>=2) break } log(v)""" "closed,2"
    skip "infinite generator: fails to compile today (unsupported generator body shape) but would hang on for-of/destructuring eager materialisation once it compiles" "iter-protocol" "destructure-infinite" """function* nat(){var i=0;while(true)yield i++} var [a,b]=nat(); log(a+':'+b)""" "0:1"
    x "iter-protocol" "for-of-return-closes" """function* g(){try{yield 1;yield 2}finally{log('closed')}} function f(){for(var v of g()){return v}} log(f())""" "closed,1"
    x "iter-protocol" "for-of-continue" """function* g(){yield 1;yield 2;yield 3} for(var v of g()){ if(v==2) continue; log(v)}""" "1,3"
    x "iter-protocol" "for-of-is-lazy" """function* g(){log('p1'); yield 1; log('p2'); yield 2} for(var v of g()){ log('v'+v) }""" "p1,v1,p2,v2"
    x "iter-protocol" "for-of-throw-closes" """function* g(){try{yield 1;yield 2}finally{log('closed')}} try{ for(var v of g()){ throw 'x' } }catch(e){log(e)}""" "closed,x"
    c "iter-protocol" "map-from-generator" """function* g(){yield ['a',1];yield ['b',2]} var m=new Map(g()); log(m.get('b'))""" "2"
    c "iter-protocol" "spread-call" """function f(a,b,c){return a+b+c} function* g(){yield 1;yield 2;yield 3} log(f(...g()))""" "6"
    skip "verified hang: eager forOfIter loops forever on an infinite custom iterator (10s timeout probe)" "iter-protocol" "for-of-custom-infinite-return" """var it={[Symbol.iterator](){var i=0;return{next(){return {value:i++,done:false}},return(){log('ret');return {}}}}}; for(var v of it){ if(v==2) break} log(v)""" "ret,2"

    // ---- plain finally semantics (no generators) ----
    c "plain-finally" "return-nested-in-block" """function f(){ try{ if(true){ { return 'r' } } }finally{ log('fin') } } log(f())""" "fin,r"
    c "plain-finally" "break-out-of-try" """for(var i=0;i<3;i++){ try{ if(i==1) break; log('b'+i) }finally{ log('f'+i) } } log('end')""" "b0,f0,f1,end"
    c "plain-finally" "continue-out-of-try" """for(var i=0;i<3;i++){ try{ if(i==1) continue; log('b'+i) }finally{ log('f'+i) } }""" "b0,f0,f1,b2,f2"
    c "plain-finally" "throw-inside-catch" """try{ try{ throw 'a' }catch(e){ throw 'b' }finally{ log('fin') } }catch(e){ log('outer '+e) }""" "fin,outer b"
    c "plain-finally" "nested-order" """try{ try{ log(1) }finally{ log(2) } log(3) }finally{ log(4) }""" "1,2,3,4"
    c "plain-finally" "overrides-return" """function f(){ try{ return 'try' }finally{ return 'fin' } } log(f())""" "fin"
    c "plain-finally" "runs-on-exception" """function f(){ try{ throw 'x' }finally{ log('fin') } } try{ f() }catch(e){ log('caught '+e) }""" "fin,caught x"
    c "plain-finally" "return-value-captured-first" """function f(){ var x=1; try{ return x }finally{ x=2; log('fin') } } log(f())""" "fin,1"
    c "plain-finally" "labeled-break-out" """outer: for(var i=0;i<2;i++){ for(var j=0;j<2;j++){ try{ if(j==1) break outer; log('b'+i+j) }finally{ log('f'+i+j) } } } log('end')""" "b00,f00,f01,end"
    c "plain-finally" "return-through-two-finallies" """function f(){ try{ try{ return 'r' }finally{ log('in') } }finally{ log('out') } } log(f())""" "in,out,r"
    c "plain-finally" "return-in-catch" """function f(){ try{ throw 'x' }catch(e){ return 'c' }finally{ log('fin') } } log(f())""" "fin,c"
    c "plain-finally" "return-in-loop-try" """function f(){ for(var i=0;i<3;i++){ try{ if(i==1) return 'ret'+i }finally{ log('f'+i) } } } log(f())""" "f0,f1,ret1"
    c "plain-finally" "finally-throw-overrides-return" """function f(){ try{ return 1 }finally{ throw 'fx' } } try{f()}catch(e){log(e)}""" "fx"
    c "plain-finally" "break-in-finally-swallows-throw" """function f(){ for(var i=0;i<2;i++){ try{ throw 'x' }finally{ break } } return 'done' } log(f())""" "done"
    c "plain-finally" "switch-break-through-finally" """switch(1){ case 1: try{ break }finally{ log('fin') } } log('after')""" "fin,after"
    // Shapes added with stage S1 (completion-record finally in baseline).
    c "plain-finally" "labeled-continue-outer-through-finally" """outer: for(var i=0;i<2;i++){ for(var j=0;j<3;j++){ try{ if(j==1) continue outer; log('b'+i+j) }finally{ log('f'+i+j) } } log('never') } log('end')""" "b00,f00,f01,b10,f10,f11,end"
    c "plain-finally" "return-in-nested-try-in-catch" """function f(){ try{ throw 'x' }catch(e){ try{ return 'r'+e }finally{ log('in') } }finally{ log('out') } } log(f())""" "in,out,rx"
    c "plain-finally" "finally-with-internal-loop-break" """function f(){ try{ return 'r' }finally{ for(var i=0;i<3;i++){ if(i==1) break; log('l'+i) } log('fin') } } log(f())""" "l0,fin,r"
    c "plain-finally" "break-through-two-finallies" """for(var i=0;i<2;i++){ try{ try{ break }finally{ log('in') } }finally{ log('out') } } log('end')""" "in,out,end"
    c "plain-finally" "outer-finally-continue-overrides-return" """function f(){ for(var i=0;i<2;i++){ try{ try{ return 'r' }finally{ log('in'+i) } }finally{ log('out'+i); continue } } return 'done' } log(f())""" "in0,out0,in1,out1,done"
    c "plain-finally" "catch-rethrow-then-outer-catch-returns" """function f(){ try{ try{ throw 'a' }catch(e){ log('c1'); throw 'b' }finally{ log('f1') } }catch(e2){ log('c2 '+e2); return 'ret' }finally{ log('f2') } } log(f())""" "c1,f1,c2 b,f2,ret"
    c "plain-finally" "return-object-survives-allocating-finally" """function f(){ try{ return {v:'obj'} }finally{ var a=[]; for(var i=0;i<2000;i++) a.push({i:i}); log('fin'+a.length) } } log(f().v)""" "fin2000,obj"
    c "plain-finally" "inner-catch-break-and-continue-through-finally" """for(var i=0;i<2;i++){ try{ try{ if(i==0) continue; throw 'x' }catch(e){ log('c'+i); break } }finally{ log('f'+i) } } log('end')""" "f0,c1,f1,end"
    c "plain-finally" "catch-then-finally-normal" """try{ throw 'a' }catch(e){ log('c') }finally{ log('f') } log('end')""" "c,f,end"
    c "plain-finally" "handler-chain-intact-after-return-through-finally" """function g(){ for(var i=0;i<3;i++){ try{ try{ if(i==1) return 'g'+i }catch(e){} }finally{ log('gf'+i) } } } try{ log(g()); throw 'after' }catch(e){ log('caught '+e) }""" "gf0,gf1,g1,caught after"
    c "plain-finally" "switch-continue-through-finally" """for(var i=0;i<3;i++){ switch(i){ case 1: try{ continue }finally{ log('f'+i) } default: log('d'+i) } }""" "d0,f1,d2"
    c "plain-finally" "rethrow-after-finally-caught-then-continue" """for(var i=0;i<2;i++){ try{ try{ throw 'e'+i }finally{ log('f'+i) } }catch(e){ log('c '+e); continue } log('no') }""" "f0,c e0,f1,c e1"
    c "plain-finally" "labeled-block-break-through-finally" """blk: { try{ break blk }finally{ log('fin') } log('no') } log('after')""" "fin,after"
    c "plain-finally" "inner-finally-return-swallows-throw-outer-runs" """function f(){ try{ try{ throw 'x' }finally{ return 'inner' } }finally{ log('out') } } log(f())""" "out,inner"
    c "plain-finally" "break-and-return-exits-of-one-try" """function f(n){ for(var i=0;i<3;i++){ try{ if(i==n) return 'r'+i; if(i==1) break; if(i==0) continue; log('b'+i) }finally{ log('f'+i) } } return 'end' } log(f(0)); log(f(5)); log(f(1))""" "f0,r0,f0,f1,end,f0,f1,r1"
    c "plain-finally" "throw-in-catch-without-binding" """function f(){ try{ throw 'a' }catch{ throw 'b' }finally{ log('fin') } } try{ f() }catch(e){ log(e) }""" "fin,b"

    // ---- async functions ----
    c "async" "return-resolves" """async function f(){return 5} f().then(function(v){log('v'+v)})""" "v5"
    x "async" "throw-rejects" """async function f(){throw 'bad'} f().then(null,function(e){log('rej '+e)})""" "rej bad"
    c "async" "await-non-promise" """async function f(){var x=await 3; log('x='+x); return x+1} f().then(function(v){log(v)})""" "x=3,4"
    c "async" "await-resolved-promise" """async function f(){var x=await Promise.resolve('p'); log(x)} f()""" "p"
    c "async" "await-rejected-caught" """async function f(){try{await Promise.reject('no')}catch(e){log('caught '+e)}} f()""" "caught no"
    c "async" "sequential-awaits" """async function f(){var a=await 1; var b=await (a+1); var c=await (b+1); log(a+'+'+b+'+'+c)} f()""" "1+2+3"
    c "async" "await-in-finally" """async function f(){try{await 1; log('try')}finally{await 2; log('fin')} return 'r'} f().then(log)""" "try,fin,r"
    x "async" "await-in-catch" """async function f(){try{throw 'e'}catch(x){var y=await 'in-catch'; log(x+':'+y)}} f()""" "e:in-catch"
    x "async" "await-in-call-args" """function g(a,b,c){return a+'/'+b+'/'+c} async function f(){log(g('a', await 'B', 'c'))} f()""" "a/B/c"
    c "async" "await-in-binary-operands" """async function f(){var r=(await 1)+(await 2)*(await 3); log(r)} f()""" "7"
    c "async" "await-in-for-loop" """async function f(){var s=0; for(var i=0;i<3;i++){ s+=await i } log(s)} f()""" "3"
    c "async" "await-in-condition" """async function f(x){ if(await x){ log('yes') } else { log('no') } } f(0)""" "no"
    x "async" "await-thenable" """async function f(){var v=await {then(res){res('thenable')}}; log(v)} f()""" "thenable"
    x "async" "await-rejecting-thenable" """async function f(){try{ await {then(res,rej){rej('tr')}} }catch(e){log('caught '+e)}} f()""" "caught tr"
    c "async" "async-arrow-block" """var f=async (x)=>{ var y=await x; return y*2 }; f(4).then(log)""" "8"
    c "async" "async-arrow-expression" """var f=async x=>x+1; f(1).then(log)""" "2"
    x "async" "async-object-method" """var o={async m(x){ var y=await x; return this.k+y }, k:'K'}; o.m('v').then(log)""" "Kv"
    c "async" "async-class-method" """class A{ constructor(){this.n=1} async m(){ await 0; return this.n } } new A().m().then(log)""" "1"
    x "async" "this-preserved" """var o={n:'obj', f:async function(){ var before=this.n; await 1; return before+this.n }}; o.f().then(log)""" "objobj"
    x "async" "arguments-preserved" """async function f(a,b){ await 1; return a+b+arguments.length } f(1,2,3).then(log)""" "6"
    c "async" "params-and-locals-preserved" """async function f(a){ var x=a*2; var o={k:x}; await 1; x+=1; await 2; return [a,x,o.k].join('+') } f(5).then(log)""" "5+11+10"
    x "async" "closure-captures-across-await" """async function f(){ var fs=[]; for(var i=0;i<3;i++){ await 0; fs.push(function(){return i}) } log(fs.map(function(g){return g()}).join('+')) } f()""" "3+3+3"
    c "async" "return-await" """async function f(){ return await Promise.resolve('ra') } f().then(log)""" "ra"
    c "async" "nested-async-calls" """async function inner(){ await 1; return 'in' } async function outer(){ var v=await inner(); return v+'-out' } outer().then(log)""" "in-out"
    c "async" "await-promise-all" """async function f(){ var r=await Promise.all([1,Promise.resolve(2),(async function(){await 0;return 3})()]); log(r.join('+')) } f()""" "1+2+3"
    x "async" "rest-parameters" """async function f(...r){ await 1; return r.length } f(1,2,3).then(log)""" "3"
    c "async" "default-parameters" """async function f(a,b=a+1){ await 0; return a+b } f(1).then(log)""" "3"
    c "async" "await-in-template" """async function f(){ log(`v=${await 'T'}`) } f()""" "v=T"
    x "async" "return-in-try-await-in-finally" """async function f(){ try{ return 'tr' }finally{ await 1; log('fin') } } f().then(log)""" "fin,tr"
    c "async" "await-in-object-literal" """async function f(){ var o={a:await 1,b:await 2}; log(o.a+o.b) } f()""" "3"
    x "async" "for-of-with-await" """async function f(){ var s=[]; for(var v of [1,2,3]){ s.push(await v*2) } log(s.join('+')) } f()""" "2+4+6"
    c "async" "rejection-from-awaited-propagates" """async function f(){ await Promise.reject('boom'); log('unreachable') } f().catch(function(e){log('rej '+e)})""" "rej boom"
    c "async" "return-in-try-sync-finally" """async function f(){ try{ return 'tr' }finally{ log('fin') } } f().then(log)""" "fin,tr"
    c "async" "return-in-nested-block-sync-finally" """async function f(x){ try{ if(x){ return 'tr' } }finally{ log('fin') } return 'no' } f(1).then(log)""" "fin,tr"
    x "async" "catch-and-rethrow-after-await" """async function f(){ try{ await 1; throw 'a' }catch(e){ await 2; throw e+'b' } } f().catch(log)""" "ab"

    // ---- microtask ordering ----
    c "ordering" "two-async-interleave" """async function a(){ log('a1'); await 0; log('a2'); await 0; log('a3') } async function b(){ log('b1'); await 0; log('b2'); await 0; log('b3') } a(); b(); log('sync')""" "a1,b1,sync,a2,b2,a3,b3"
    c "ordering" "await-resolved-still-yields" """async function f(){ log('f1'); await Promise.resolve(); log('f2') } f(); log('after')""" "f1,after,f2"
    c "ordering" "await-vs-then-order" """async function f(){ await 0; log('await') } f(); Promise.resolve().then(function(){ log('then1') }).then(function(){log('then2')})""" "await,then1,then2"
    c "ordering" "await-promise-vs-reaction" """var p=Promise.resolve(); async function f(){ await p; log('A') } f(); p.then(function(){log('B')})""" "A,B"
    x "ordering" "async-return-promise-extra-ticks" """async function f(){ return Promise.resolve('x') } f().then(function(){log('f')}); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,2,f,3"
    c "ordering" "await-non-promise-one-tick" """async function f(){ await 1; log('f') } f(); Promise.resolve().then(function(){log('t')})""" "f,t"
    c "ordering" "sync-prefix-runs-eagerly" """async function f(){ log('s1'); await 0; log('s2') } log('before'); f(); log('after')""" "before,s1,after,s2"
    x "ordering" "rejected-async-vs-then" """async function f(){ throw 'x' } f().catch(function(e){log('c')}); Promise.resolve().then(function(){log('t')})""" "c,t"
    x "ordering" "await-thenable-takes-extra-tick" """async function f(){ await {then(r){r(1)}}; log('thenable') } f(); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,thenable,2,3"
    c "ordering" "three-asyncs-round-robin" """async function w(n){ for(var i=0;i<2;i++){ log(n+i); await 0 } } w('a'); w('b'); w('c')""" "a0,b0,c0,a1,b1,c1"

    // ---- shadowed / interfered globals ----
    c "shadowed" "local-Promise-binding" """function main(){ var Promise={}; async function f(){ var x=await 5; log('x='+x); return x } f().then(function(v){log('then '+v)}) } main()""" "x=5,then 5"
    x "shadowed" "global-Promise-replaced-after-define" """async function f(){ await 1; log('a'); return 'ret' } var Orig=Promise; globalThis.Promise=function(){ log('FAKE') }; var p=f(); globalThis.Promise=Orig; p.then(log)""" "a,ret"
    c "shadowed" "Promise-resolve-patched" """var oldResolve=Promise.resolve; Promise.resolve=function(){ log('hijack'); return oldResolve.apply(this,arguments) }; async function f(){ await 1; log('ok') } f()""" "ok"
    c "shadowed" "Promise-prototype-then-patched" """var origThen=Promise.prototype.then; Promise.prototype.then=function(){ log('then-hijack'); return origThen.apply(this,arguments) }; async function f(){ await 1; log('ok') } f()""" "ok"
    c "shadowed" "generator-unaffected-by-array-iterator" """function* g(){ yield 1; yield 2 } var saved=Array.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=function(){ log('arr-iter'); return saved.call(this) }; log(all(g()))""" "1+2"
    x "shadowed" "yield-star-array-uses-patched-iterator" """var saved=Array.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=function(){ log('arr-iter'); var i=0, self=this; return {next(){return i<self.length?{value:self[i++]*10,done:false}:{value:undefined,done:true}}}}; function* g(){ yield* [1,2] } log(all(g()))""" "arr-iter,10+20"
    x "shadowed" "generator-next-patched-direct-call" """var GP=Object.getPrototypeOf(function*(){}).prototype; var orig=GP.next; GP.next=function(v){ log('patched'); return orig.call(this,v) }; function* g(){yield 1} var it=g(); it.next()""" "patched"
    x "shadowed" "for-of-uses-patched-next" """var GP=Object.getPrototypeOf(function*(){}).prototype; var orig=GP.next; GP.next=function(v){ log('patched'); return orig.call(this,v) }; function* g(){yield 1} for(var v of g()){ log('v'+v) }""" "patched,v1,patched"

    // ---- async generators and for await ----
    x "async-gen" "basic-next" """async function* g(){ yield 1; yield 2 } var it=g(); it.next().then(function(r){ log(r.value+':'+r.done) })""" "1:false"
    x "async-gen" "for-await-async-generator" """async function* g(){ yield 'a'; await 0; yield 'b' } (async function(){ var o=[]; for await (var x of g()) o.push(x); log(o.join('+')) })()""" "a+b"
    x "async-gen" "for-await-array-of-promises" """(async function(){ var o=[]; for await (var x of [Promise.resolve(1),2,Promise.resolve(3)]) o.push(x); log(o.join('+')) })()""" "1+2+3"
    x "async-gen" "ag-return-value" """async function* g(){ yield 1; return 'R' } var it=g(); it.next().then(function(){ return it.next() }).then(function(r){ log(r.value+':'+r.done) })""" "R:true"
    x "async-gen" "await-then-yield" """async function* g(){ var x=await Promise.resolve(7); yield x*2 } g().next().then(function(r){log(r.value)})""" "14"
    x "async-gen" "for-await-break-closes" """async function* g(){ try{ yield 1; yield 2 }finally{ log('closed') } } (async function(){ for await (var x of g()){ log(x); break } log('end') })()""" "1,closed,end"
    x "async-gen" "ag-object-method" """var o={async *g(){ yield 1 }}; o.g().next().then(function(r){log(r.value)})""" "1"
    x "async-gen" "yield-star-async" """async function* i(){yield 1;yield 2} async function* o(){ yield* i(); yield 3 } (async function(){ var a=[]; for await(var x of o()) a.push(x); log(a.join('+'))})()""" "1+2+3"
  ]

// ---------------------------------------------------------------------------
// Runner
// ---------------------------------------------------------------------------

type Observed =
    | Value of string
    | Failure of string

let private flatten (s: string) =
    let t = s.Replace("\r", " ").Replace("\n", " ")
    if t.Length > 140 then t.Substring(0, 140) + "..." else t

let private envOn name = System.Environment.GetEnvironmentVariable name = "1"

/// Snapshot / restore of the globals some cases interfere with, so a case that
/// fails half way cannot poison the next one (the engine is not reset per case).
let private snapshotScript =
    "globalThis.__orig = { P: Promise, then: Promise.prototype.then, resolve: Promise.resolve, ai: Array.prototype[Symbol.iterator] }; 0"
let private snapshotGpScript =
    "globalThis.__origGp = Object.getPrototypeOf(function*(){}).prototype.next; 0"
let private restoreScript =
    "if (globalThis.__orig) { globalThis.Promise = __orig.P; Promise.prototype.then = __orig.then; Promise.resolve = __orig.resolve; Array.prototype[Symbol.iterator] = __orig.ai; } 0"
let private restoreGpScript =
    "if (globalThis.__origGp) { Object.getPrototypeOf(function*(){}).prototype.next = __origGp; } 0"

let private tryRun (code: string) =
    try Js.Program.runToString code |> ignore with _ -> ()

/// Run one case. The script runs, microtasks drain at the end of the run, then a
/// second snippet reads the collected log (how the existing async tests read results).
let private observe (cse: Case) : Observed =
    try
        Js.Program.runToString (prefix + cse.Script) |> ignore
        Value (Js.Program.runToString "__log.join(',')")
    with ex -> Failure (flatten ex.Message)

let private withTimeout (label: string) (seconds: int) (f: unit -> 'a) : 'a =
    use _timer =
        new System.Threading.Timer(
            System.Threading.TimerCallback(fun _ ->
                eprintfn "[suspend-conformance] TIMEOUT in case '%s' after %ds - the suite cannot continue (native code cannot be aborted); register this case as Skip" label seconds
                System.Console.Out.Flush()
                System.Environment.Exit 124),
            null, seconds * 1000, System.Threading.Timeout.Infinite)
    f ()

type private Outcome =
    | Pass
    | XfailOutcome of string
    | UnexpectedPass
    | Fail of string
    | Skipped of string

let private jsonString (s: string) = System.Text.Json.JsonSerializer.Serialize s

/// One JSON object per case: consumed by tools/suspend-conformance-oracle.sh.
let dumpCases (path: string) =
    let sb = System.Text.StringBuilder()
    sb.Append("[\n") |> ignore
    cases |> List.iteri (fun i k ->
        let status = match k.Status with Run -> "run" | Xfail -> "xfail" | Skip _ -> "skip"
        sb.AppendFormat("{0}{{\"name\":{1},\"category\":{2},\"status\":\"{3}\",\"script\":{4},\"expected\":{5}}}\n",
                        (if i = 0 then " " else ","), jsonString k.Name, jsonString k.Category, status,
                        jsonString (prefix + k.Script), jsonString k.Expected) |> ignore)
    sb.Append("]\n") |> ignore
    System.IO.File.WriteAllText(path, sb.ToString())
    printfn "wrote %d cases to %s" cases.Length path

let runAll () : bool =
    // Page scripts run on baseline V4 (BrowserApp sets useBaselineJIT), and the unified
    // suspension mechanism is baseline-native, so that is the tier this gate measures.
    // SUSPEND_TIER=hlcps runs the cases on the HL/CPS tier instead.
    let baseline = System.Environment.GetEnvironmentVariable "SUSPEND_TIER" <> "hlcps"
    let discover = envOn "SUSPEND_ALL_RUN" // treat Xfail as Run: list what actually passes/fails
    let resetEach = envOn "SUSPEND_RESET"
    let filter = System.Environment.GetEnvironmentVariable "SUSPEND_FILTER"
    let timeoutSeconds =
        match System.Int32.TryParse(System.Environment.GetEnvironmentVariable "SUSPEND_CASE_TIMEOUT_S") with
        | true, n when n > 0 -> n
        | _ -> 30
    let names = cases |> List.map (fun k -> k.Name)
    if (names |> List.distinct).Length <> names.Length then failwith "duplicate case names in table"

    // Baseline setup mirrors the jsruntime testStrictBaselineV4 helper.
    let keys = [| "JS_MANAGED_BOUNDARY_STRICT"; "JS_BASELINE_V4"; "JS_BASELINE_V4_FAIL_UNSUPPORTED" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    if baseline then
        for k in keys do System.Environment.SetEnvironmentVariable(k, "1")
        Js.Compile.Compile.useBaselineJIT <- true
        Js.Program.resetEngineForTesting()

    printfn ""
    printfn "Suspension conformance gate (tier: %s)" (if baseline then "baseline V4 strict" else "HL/CPS")
    printfn "=========================================="
    tryRun snapshotScript
    tryRun snapshotGpScript

    let outcomes = System.Collections.Generic.List<Case * Outcome>()
    try
        for k in cases do
            if not (isNull filter) && filter <> "" && not (k.Name.Contains filter) then ()
            else
            let outcome =
                match k.Status with
                | Skip reason when not (envOn "SUSPEND_RUN_SKIPPED") -> Skipped reason
                | status ->
                    if resetEach then Js.Program.resetEngineForTesting()
                    let obs = withTimeout k.Name timeoutSeconds (fun () -> observe k)
                    tryRun restoreScript
                    tryRun restoreGpScript
                    let matches = (obs = Value k.Expected)
                    let why =
                        match obs with
                        | Value v -> sprintf "got '%s', expected '%s'" (flatten v) k.Expected
                        | Failure m -> "error: " + m
                    match status, matches with
                    | Xfail, true when not discover -> UnexpectedPass
                    | Xfail, false when not discover -> XfailOutcome why
                    | _, true -> Pass
                    | _, false -> if discover && status = Xfail then XfailOutcome why else Fail why
            outcomes.Add((k, outcome))
            // Printed after the run in one piece: the engine writes its own diagnostics to stdout.
            let verdict =
                match outcome with
                | Pass -> "PASS"
                | XfailOutcome w -> sprintf "xfail  (%s)" w
                | UnexpectedPass -> "UNEXPECTED PASS: unexpected pass — remove xfail"
                | Fail w -> sprintf "FAIL: %s" w
                | Skipped r -> sprintf "skipped (%s)" r
            printfn "CASE %-14s %-46s %s" k.Category k.Name verdict
            System.Console.Out.Flush()
    finally
        if baseline then
            for (key, value) in saved do System.Environment.SetEnvironmentVariable(key, value)
            Js.Compile.Compile.useBaselineJIT <- prevBaseline
            Js.Program.resetEngineForTesting()

    let count f = outcomes |> Seq.filter (fun (_, o) -> f o) |> Seq.length
    let pass = count (function Pass -> true | _ -> false)
    let xfail = count (function XfailOutcome _ -> true | _ -> false)
    let unexpected = count (function UnexpectedPass -> true | _ -> false)
    let fail = count (function Fail _ -> true | _ -> false)
    let skipped = count (function Skipped _ -> true | _ -> false)

    let listGroup title pick =
        let items = outcomes |> Seq.choose (fun (k, o) -> pick o |> Option.map (fun w -> k, w)) |> List.ofSeq
        if not items.IsEmpty then
            printfn ""
            printfn "%s" title
            for (cat, group) in items |> List.groupBy (fun (k, _) -> k.Category) do
                printfn "  [%s] (%d)" cat group.Length
                for (k, w) in group do printfn "    - %s: %s" k.Name w
    listGroup "Expected failures (xfail) by category:" (function XfailOutcome w -> Some w | _ -> None)
    listGroup "Skipped (never executed) by category:" (function Skipped r -> Some r | _ -> None)
    listGroup "UNEXPECTED PASSES (remove xfail):" (function UnexpectedPass -> Some "unexpected pass — remove xfail" | _ -> None)
    listGroup "FAILURES:" (function Fail w -> Some w | _ -> None)

    printfn ""
    printfn "=========================================="
    printfn " Suspend conformance: total=%d pass=%d xfail=%d unexpected-pass=%d fail=%d skipped=%d"
        outcomes.Count pass xfail unexpected fail skipped
    printfn "=========================================="
    unexpected = 0 && fail = 0
