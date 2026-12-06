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

/// Harness prefix: collects output in __log; `log` appends, `all` drains an iterator,
/// `gc` forces a collection (engine only).
/// Everything the cases observe goes through __log so sync and async cases look alike.
let prefix =
    "globalThis.__log = []; function log(x) { __log.push(String(x)); } "
    + "function all(it) { var o = []; var s = it.next(); while (!s.done) { o.push(s.value); s = it.next(); } return o.join('+'); } "
    // gc(): force a minor collection. `__forceMinorGC()` is a runtime global function
    // (builtin force_minor_gc, every tier calls it like any function); under Node it is a ReferenceError and gc() is a no-op.
    + "function gc() { try { __forceMinorGC() } catch (e) {} }\n"

let private c cat name script expected =
    { Category = cat; Name = name; Status = Run; Script = script; Expected = expected }
let private x cat name script expected =
    { Category = cat; Name = name; Status = Xfail; Script = script; Expected = expected }
let private skip reason cat name script expected =
    { Category = cat; Name = name; Status = Skip reason; Script = script; Expected = expected }

let cases : Case list =
  [
    c "ordinary-js" "script-lexical-closure-and-global-object"
        """let __lexicalCapture=2; function __readLexical(){return __lexicalCapture} __lexicalCapture=5; log(__readLexical()); log(Object.prototype.hasOwnProperty.call(globalThis,'__lexicalCapture'))"""
        "5,false"
    c "ordinary-js" "string-replace-all"
        """var r=[]; function t(f){try{r.push(String(f()))}catch(e){r.push(e.constructor.name)}} t(()=>'<!> <main><!></main>'.replaceAll('<!>','<!---->')); t(()=>'aXa'.replaceAll('a',(m,p,s)=>m+p+s.length)); t(()=>'a.b.c'.replaceAll(/\./g,'-')); t(()=>'a.b'.replaceAll(/\./,'-')); t(()=>'ab'.replaceAll('','_')); t(()=>'aaa'.replaceAll('aa','b')); t(()=>'x-y'.replaceAll('-','[$&]')); t(()=>'abc'.replaceAll('z','q')); t(()=>String.prototype.replaceAll.length); log(r.join('|'));"""
        "<!----> <main><!----></main>|a03Xa23|a-b-c|TypeError|_a_b_|ba|x[-]y|abc|2"
    c "ordinary-js" "reflect-get-calls-getters-with-receiver"
        """var cur={value:{path:'/p'}}; var o={}; Object.defineProperty(o,'path',{get:()=>cur.value.path,enumerable:true}); Object.defineProperty(o,'m',{get:function(){return this===o?'self':(this&&this.tag)},enumerable:true}); var other={tag:'other'}; var r=[o.path, Reflect.get(o,'path'), Reflect.get(o,'path',o), Reflect.get(o,'path',other), Reflect.get(o,'m'), Reflect.get(o,'m',other)]; var p=new Proxy(o,{get:function(t,k,rcv){return Reflect.get(t,k,rcv)}}); r.push(p.path, p.m===undefined?'u':p.m, Reflect.get({a:1},'a'), Reflect.get([5,6],1)); log(r.map(String).join(','))"""
        "/p,/p,/p,/p,self,other,/p,u,1,6"
    c "ordinary-js" "setter-only-accessor-reads-undefined"
        """var o={}; Object.defineProperty(o,'x',{set:function(v){this._x=v},configurable:true}); log(o.x); o.x=5; log(o._x); class A{set y(v){}}; log(new A().y); var p=Object.create(o); log(p.x); log(typeof Reflect.get(o,'x'))"""
        "undefined,5,undefined,undefined,undefined"
    c "ordinary-js" "primitive-wrapper-objects"
        """var n=new Number(5), s=new String('ab'), b=new Boolean(false); log(typeof n); log(n+1); log(n.toFixed(1)); log(String(n)); log(s.length); log(s+'!'); log(s.toUpperCase()); log(JSON.stringify([s,n,b])); log(b.valueOf()); log(b?'t':'f'); log((''.constructor===String)&&(true.constructor===Boolean)); try{String.prototype.toString.call({})}catch(e){log(e instanceof TypeError)} try{Number.prototype.valueOf.call({})}catch(e){log(e instanceof TypeError)}"""
        "object,6,5.0,5,2,ab!,AB,[\"ab\",5,false],false,t,true,true,true"

    // ---- generators, basic ----
    c "gen-basic" "yield-sequence" """function* g(){yield 1;yield 2;yield 3} log(all(g()))""" "1+2+3"
    c "gen-basic" "return-value" """function* g(){yield 1;return 9} var it=g();var a=it.next(),b=it.next();log(a.value+':'+a.done);log(b.value+':'+b.done)""" "1:false,9:true"
    c "gen-basic" "done-flags" """function* g(){yield 'a'} var it=g(); log(it.next().done); log(it.next().done); log(it.next().done)""" "false,true,true"
    c "gen-basic" "parameters" """function* g(a,b){yield a;yield b;yield a+b} log(all(g(3,4)))""" "3+4+7"
    c "gen-basic" "closure-factory" """function mk(n){return function*(){for(var i=0;i<n;i++) yield i*n}} log(all(mk(3)()))""" "0+3+6"
    c "gen-basic" "independent-objects" """function* g(){yield 1;yield 2} var a=g(),b=g(); log(a.next().value);log(b.next().value);log(a.next().value);log(b.next().value);log(a.next().done)""" "1,1,2,2,true"
    c "gen-basic" "object-method-this" """var o={*g(){yield this.x;yield this.x+1},x:5}; log(all(o.g()))""" "5+6"
    c "gen-basic" "locals-persist" """function* g(){var s=0; s+=1; yield s; s+=10; yield s; s*=2; yield s} log(all(g()))""" "1+11+22"
    c "gen-basic" "iterator-is-self" """function* g(){yield 1} var it=g(); log(it[Symbol.iterator]()===it)""" "true"
    c "gen-basic" "lazy-start" """var started=false; function* g(){started=true; yield 1} var it=g(); log(started); it.next(); log(started)""" "false,true"
    c "gen-basic" "gen-class-method" """class A{*g(){yield 1;yield 2}} log(all(new A().g()))""" "1+2"
    c "gen-basic" "function-expression" """var g=function*(){yield 'x'}; log(all(g()))""" "x"

    // ---- generator state machine ----
    c "gen-state" "next-after-complete" """function* g(){yield 1} var it=g(); it.next();it.next(); var r=it.next(); log(r.value+':'+r.done)""" "undefined:true"
    c "gen-state" "reentrant-next-throws" """var it; function* g(){ try{ it.next() }catch(e){ log(e instanceof TypeError) } yield 1} it=g(); it.next()""" "true"
    c "gen-state" "return-on-suspended-start" """function* g(){log('body'); yield 1} var it=g(); var r=it.return(5); log(r.value+':'+r.done); var s=it.next(); log(s.value+':'+s.done)""" "5:true,undefined:true"
    c "gen-state" "throw-on-suspended-start" """function* g(){log('body');yield 1} var it=g(); try{it.throw(new Error('boom'))}catch(e){log(e.message)} log(it.next().done)""" "boom,true"
    c "gen-state" "return-on-completed" """function* g(){yield 1} var it=g(); it.next();it.next(); var r=it.return(7); log(r.value+':'+r.done)""" "7:true"
    c "gen-state" "throw-on-completed" """function* g(){yield 1} var it=g(); it.next();it.next(); try{it.throw('x')}catch(e){log(e)}""" "x"
    c "gen-state" "return-on-suspended-yield" """function* g(){yield 1;yield 2} var it=g(); it.next(); var r=it.return(3); log(r.value+':'+r.done); log(it.next().done)""" "3:true,true"
    c "gen-state" "throw-on-suspended-uncaught" """function* g(){yield 1; log('no')} var it=g();it.next(); try{it.throw('e')}catch(x){log('caught '+x)} log(it.next().done)""" "caught e,true"
    c "gen-state" "done-after-body-throws" """function* g(){ throw 'bad' } var it=g(); try{it.next()}catch(e){log(e)} var r=it.next(); log(r.done)""" "bad,true"
    c "gen-state" "return-no-argument" """function* g(){yield 1} var it=g(); var r=it.return(); log(r.value+':'+r.done)""" "undefined:true"

    // ---- sent values ----
    c "sent-values" "basic-exchange" """function* g(){var x=yield 1; log('got '+x); var y=yield x*2; log('got '+y); return x+y} var it=g(); log(it.next('ignored').value); log(it.next(10).value); var r=it.next(5); log(r.value+':'+r.done)""" "1,got 10,20,got 5,15:true"
    c "sent-values" "first-next-value-ignored" """function* g(){var x=yield 'a'; log(x)} var it=g(); it.next('FIRST'); it.next('second')""" "second"
    c "sent-values" "yield-as-operand" """function* g(){var a=10; var r=a+(yield 1); log(r)} var it=g(); it.next(); it.next(5)""" "15"
    c "sent-values" "yield-in-call-args" """function f(a,b,c){return a+'/'+b+'/'+c} function* g(){log(f(1,yield 2,3))} var it=g(); it.next(); it.next('X')""" "1/X/3"
    c "sent-values" "yield-in-template" """function* g(){log(`a${yield 1}b${yield 2}c`)} var it=g(); it.next(); it.next('X'); it.next('Y')""" "aXbYc"
    c "sent-values" "yield-in-array-literal" """function* g(){log([yield 1, yield 2, 3].join('-'))} var it=g(); it.next(); it.next('A'); it.next('B')""" "A-B-3"
    c "sent-values" "yield-in-object-literal" """function* g(){var o={a:yield 1,b:yield 2}; log(o.a+':'+o.b)} var it=g(); it.next(); it.next('A'); it.next('B')""" "A:B"
    c "sent-values" "two-yields-in-binary" """function* g(){log((yield 1)+(yield 2))} var it=g(); it.next(); it.next(3); it.next(4)""" "7"
    c "sent-values" "yield-as-condition" """function* g(){var v = (yield 1) ? 'yes':'no'; log(v)} var it=g(); it.next(); it.next(0)""" "no"
    c "sent-values" "yield-in-method-call-args" """var o={f:function(x,y){return this.k+x+y},k:'K'}; function* g(){log(o.f(yield 1, yield 2))} var it=g(); it.next(); it.next('a'); it.next('b')""" "Kab"
    c "sent-values" "bare-yield-receives" """function* g(){var x=yield; log(x)} var it=g(); it.next(); it.next(4)""" "4"

    // ---- control flow ----
    c "control-flow" "if-else" """function* g(n){if(n>1){yield 'big'}else{yield 'small'} yield 'end'} log(all(g(2))+'|'+all(g(0)))""" "big+end|small+end"
    c "control-flow" "while" """function* g(){var i=0; while(i<3){yield i; i++}} log(all(g()))""" "0+1+2"
    c "control-flow" "for" """function* g(){for(var i=0;i<3;i++) yield i*i} log(all(g()))""" "0+1+4"
    c "control-flow" "for-in" """function* g(o){for(var k in o) yield k} log(all(g({a:1,b:2})))""" "a+b"
    c "control-flow" "do-while" """function* g(){var i=0; do{yield i; i++}while(i<3)} log(all(g()))""" "0+1+2"
    c "control-flow" "switch-fallthrough" """function* g(x){switch(x){case 1: yield 'one'; case 2: yield 'two'; break; default: yield 'dflt'} yield 'end'} log(all(g(1))+'|'+all(g(2))+'|'+all(g(9)))""" "one+two+end|two+end|dflt+end"
    c "control-flow" "nested-break-continue" """function* g(){for(var i=0;i<4;i++){ if(i==1) continue; for(var j=0;j<4;j++){ if(j==2) break; yield i+''+j } }} log(all(g()))""" "00+01+20+21+30+31"
    c "control-flow" "labeled-break" """function* g(){outer: for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(j==1&&i==1) break outer; yield i+''+j } } yield 'done'} log(all(g()))""" "00+01+02+10+done"
    c "control-flow" "labeled-continue" """function* g(){outer: for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(j==1) continue outer; yield i+''+j } }} log(all(g()))""" "00+10+20"
    c "control-flow" "for-let-closures" """function* g(){for(let i=0;i<3;i++){ yield function(){return i} }} var fs=[]; var it=g(); var s; while(!(s=it.next()).done) fs.push(s.value); log(fs.map(function(f){return f()}).join('+'))""" "0+1+2"
    c "control-flow" "yield-in-conditional-expr" """function* g(){ var v = true ? yield 1 : yield 2; log(v)} var it=g(); it.next(); it.next('Z')""" "Z"
    c "control-flow" "yield-in-loop-condition" """function* g(){var n=0; while((yield n)!=='stop'){n++} return n} var it=g(); it.next();it.next('a');it.next('b'); var r=it.next('stop'); log(r.value+':'+r.done)""" "2:true"
    c "control-flow" "for-of-inside-generator" """function* g(a){for(var v of a) yield v*2} log(all(g([1,2,3])))""" "2+4+6"

    // ---- try/catch/finally with generators ----
    c "try-gen" "yield-in-try" """function* g(){try{yield 1;yield 2}catch(e){yield 'c'} yield 3} log(all(g()))""" "1+2+3"
    c "try-gen" "throw-caught-by-generator" """function* g(){try{yield 1}catch(e){log('caught '+e); yield 'after'} yield 'end'} var it=g(); it.next(); log(it.throw('E').value); log(it.next().value)""" "caught E,after,end"
    c "try-gen" "yield-in-catch" """function* g(){try{throw 'x'}catch(e){yield 'in catch '+e} yield 'z'} log(all(g()))""" "in catch x+z"
    c "try-gen" "yield-in-finally" """function* g(){try{yield 1}finally{yield 'fin'} yield 2} log(all(g()))""" "1+fin+2"
    c "try-gen" "return-runs-finally" """function* g(){try{yield 1;yield 2}finally{log('cleanup')}} var it=g(); it.next(); var r=it.return(9); log(r.value+':'+r.done)""" "cleanup,9:true"
    c "try-gen" "finally-yields-during-return" """function* g(){try{yield 1}finally{yield 'f'}} var it=g(); it.next(); var a=it.return(7); log(a.value+':'+a.done); var b=it.next(); log(b.value+':'+b.done)""" "f:false,7:true"
    c "try-gen" "finally-overrides-return" """function* g(){try{return 1}finally{return 2}} var r=g().next(); log(r.value+':'+r.done)""" "2:true"
    c "try-gen" "return-value-finally-runs" """function* g(){try{return 'v'}finally{log('fin')}} var r=g().next(); log(r.value)""" "fin,v"
    c "try-gen" "throw-runs-finally-uncaught" """function* g(){try{yield 1}finally{log('fin')}} var it=g(); it.next(); try{it.throw('E')}catch(e){log('out '+e)}""" "fin,out E"
    c "try-gen" "nested-finally-on-return" """function* g(){try{try{yield 1}finally{log('inner')}}finally{log('outer')}} var it=g();it.next();it.return(0)""" "inner,outer"
    c "try-gen" "catch-rethrows" """function* g(){try{yield 1}catch(e){throw 'again '+e}} var it=g(); it.next(); try{it.throw('x')}catch(e){log(e)} log(it.next().done)""" "again x,true"
    c "try-gen" "try-catch-finally-in-loop" """function* g(){for(var i=0;i<3;i++){try{ if(i==1) throw 'e'+i; yield i}catch(e){yield e}finally{log('f'+i)}}} log(all(g()))""" "f0,f1,f2,0+e1+2"
    c "try-gen" "body-throws-uncaught" """function* g(){yield 1; throw new Error('inside')} var it=g(); it.next(); try{it.next()}catch(e){log(e.message)}""" "inside"

    // ---- shapes added with stage S2 (baseline-native suspend/resume; expectations from Node) ----
    c "control-flow" "deep-nesting" """function* g(){ for(var i=0;i<2;i++){ var j=0; while(j<2){ switch(j){ case 0: if(i==0){ do{ yield 'a'+i+j }while(false) } else { lbl:{ yield 'b'+i+j; break lbl } } break; default: try{ yield 'c'+i+j }finally{ yield 'f'+i+j } } j++ } } } log(all(g()))""" "a00+c01+f01+b10+c11+f11"
    c "gen-basic" "many-locals-live-across-yields" """function* g(){ var a=1,b=2,c=3,d=4,e=5,f=6,h=7,k=8,l=9,m=10,n=11,o=12,p='s',q=[1,2],r={z:3}; var x=yield a+b; a+=x; var y=yield c+d+e; q.push(y); r.z+=x; yield [a,b,c,d,e,f,h,k,l,m,n,o,p,q.join('|'),r.z].join(',') } var it=g(); it.next(); it.next(100); log(it.next(7).value)""" "101,2,3,4,5,6,7,8,9,10,11,12,s,1|2|7,103"
    c "try-gen" "return-through-nested-finally-that-yield" """function* g(){ try{ try{ yield 1 }finally{ log('i1'); yield 'if'; log('i2') } }finally{ log('o1'); yield 'of'; log('o2') } } var it=g(); it.next(); var a=it.return('R'); log(a.value+':'+a.done); var b=it.next(); log(b.value+':'+b.done); var c=it.next(); log(c.value+':'+c.done); log(it.next().done)""" "i1,if:false,i2,o1,of:false,o2,R:true,true"
    c "try-gen" "throw-through-inner-finally-to-outer-catch" """function* g(){ try{ try{ yield 1 }finally{ log('inner fin') } }catch(e){ log('outer caught '+e); yield 'rec' } finally { log('outer fin') } return 'end' } var it=g(); it.next(); var a=it.throw('T'); log(a.value+':'+a.done); var b=it.next(); log(b.value+':'+b.done)""" "inner fin,outer caught T,rec:false,outer fin,end:true"
    c "try-gen" "finally-return-overrides-injected-return" """function* g(){ try{ yield 1 }finally{ return 'fin-ret' } } var it=g(); it.next(); var r=it.return('R'); log(r.value+':'+r.done)""" "fin-ret:true"
    c "try-gen" "finally-throw-overrides-injected-return" """function* h(){ try{ yield 1 }finally{ throw 'fin-throw' } } var it2=h(); it2.next(); try{ it2.return('R') }catch(e){ log('caught '+e) } log(it2.next().done)""" "caught fin-throw,true"
    c "try-gen" "return-injected-mid-expression" """function f(a,b,c){ log('called'); return a+b+c } function* g(){ try{ log(f(1, yield 2, 3)) }finally{ log('fin') } } var it=g(); it.next(); var r=it.return(9); log(r.value+':'+r.done)""" "fin,9:true"
    c "try-gen" "throw-injected-mid-expression" """function* g(){ var a=[1]; try{ a.push(10+(yield 'y')) }catch(e){ log('c '+e+' '+a.length) } yield 'after' } var it=g(); it.next(); log(it.throw('X').value)""" "c X 1,after"
    c "try-gen" "throw-caught-in-loop-repeatedly" """function* g(){ var n=0; while(true){ try{ yield n++ }catch(e){ log('c'+e); if(e=='stop') return 'stopped' } } } var it=g(); it.next(); log(it.throw('a').value); log(it.throw('b').value); var r=it.throw('stop'); log(r.value+':'+r.done); log(it.next().done)""" "ca,1,cb,2,cstop,stopped:true,true"
    c "try-gen" "return-injected-into-catch-and-finally-bodies" """function* g(){ try{ throw 'x' }catch(e){ yield 'in-catch' }finally{ log('fin') } yield 'no' } var it=g(); log(it.next().value); var r=it.return('R'); log(r.value+':'+r.done); function* h(){ try{ yield 1 }finally{ yield 'in-fin'; log('fin-end') } yield 'tail' } var j=h(); j.next(); j.next(); var s=j.return('S'); log(s.value+':'+s.done)""" "in-catch,fin,R:true,S:true"
    c "gen-basic" "closure-shared-with-caller" """function* g(){ var n=0; var inc=function(){ n++ }; var get=function(){ return n }; yield {inc:inc,get:get}; yield n; inc(); yield n } var it=g(); var o=it.next().value; o.inc(); o.inc(); log(it.next().value); log(it.next().value); log(o.get())""" "2,3,3"
    c "gen-basic" "two-generators-share-captured-variable" """function mk(){ var total=0; function* g(k){ for(var i=1;i<=3;i++){ total+=i*k; yield total } } return {g:g, total:function(){return total}} } var m=mk(); var a=m.g(1), b=m.g(10); var o=[]; o.push(a.next().value); o.push(b.next().value); o.push(a.next().value); o.push(b.next().value); o.push(a.next().value); o.push(b.next().value); log(o.join('+')); log(m.total())""" "1+11+13+33+36+66,66"
    c "sent-values" "two-generators-interleaved" """function* ping(){ var v=0; while(v<3){ v=yield 'ping'+v } return 'pdone' } function* pong(){ var s=''; for(;;){ var x=yield s; if(x===undefined) return s; s+=x } } var a=ping(), b=pong(); b.next(); var r=a.next(); var i=0; while(!r.done){ b.next(r.value); r=a.next(++i) } log(r.value); log(b.next().value)""" "pdone,ping0ping1ping2"
    c "sent-values" "yield-as-callee-and-arguments" """function* g(){ var r=(yield 'f')(yield 'a', yield 'b'); log(r) } var it=g(); it.next(); it.next(function(x,y){return x+y}); it.next(3); it.next(4)""" "7"
    c "sent-values" "yield-in-compound-and-computed-assignment" """function* g(){ var o={n:1}; o.n += yield 'x'; var k = yield 'k'; o[k] = (yield 'v') * 2; log(o.n+':'+o.z) } var it=g(); it.next(); it.next(5); it.next('z'); it.next(21)""" "6:42"
    c "gen-state" "reentrant-return-and-throw-throw" """var it; function* g(){ try{ it.return(1) }catch(e){ log('r '+(e instanceof TypeError)) } try{ it.throw(1) }catch(e){ log('t '+(e instanceof TypeError)) } yield 1 } it=g(); log(it.next().value)""" "r true,t true,1"
    c "gen-state" "next-on-non-generator-throws" """function* g(){ yield 1 } var n=g().next; try{ n.call({}) }catch(e){ log(e instanceof TypeError) }""" "true"
    c "gen-basic" "prototype-from-callee-with-intrinsic-fallback" """function* g(){ yield 1 } var it=g(); var GP=Object.getPrototypeOf(g).prototype; log(Object.getPrototypeOf(it)===g.prototype); log(Object.getPrototypeOf(g.prototype)===GP); log(typeof it.next); g.prototype=null; var it2=g(); log(Object.getPrototypeOf(it2)===GP); log(it2.next().value)""" "true,true,function,true,1"
    c "gen-basic" "rest-and-default-parameters" """function* g(a, ...rest){ yield a; yield rest.length; for(var i=0;i<rest.length;i++) yield rest[i] } log(all(g(1,2,3))); function* h(a,b=a+1){ yield a+b } log(all(h(1)))""" "1+2+2+3,3"
    c "gen-basic" "recursive-generators-driven-by-hand" """function* walk(t){ if(!t) return; var l=walk(t.l), s; while(!(s=l.next()).done) yield s.value; yield t.v; var r=walk(t.r); while(!(s=r.next()).done) yield s.value } log(all(walk({v:2,l:{v:1},r:{v:4,l:{v:3}}})))""" "1+2+3+4"
    c "gen-basic" "nested-resume-depth" """function* chain(n){ if(n==0){ yield 'leaf'; return } var c=chain(n-1); var s=c.next(); yield n+':'+s.value } log(chain(40).next().value.length)""" "115"
    c "gen-basic" "arrow-in-generator-method-sees-this" """var o={k:3, *g(){ var f=()=>this.k; yield f(); yield this.k*2 }}; log(all(o.g()))""" "3+6"
    c "control-flow" "for-of-and-for-in-over-inner-generator" """function* inner(){ yield 1; yield 2 } function* outer(){ for(var v of inner()){ yield v*10 } for(var k in {a:1,b:2}){ yield k } } log(all(outer()))""" "10+20+a+b"
    c "iter-protocol" "spread-long-generator" """function* range(n){ for(var i=0;i<n;i++) yield i } var a=[...range(300)]; log(a.length+':'+a[299])""" "300:299"
    c "gen-gc" "suspended-across-collections" """function* g(){ var keep={v:'k'}; var arr=[]; for(var i=0;i<5;i++){ arr.push({i:i}); var got=yield {idx:i, keep:keep}; arr.push(got) } return arr.length+':'+keep.v+':'+arr[9].tag } var it=g(); var r=it.next(); var seen=[]; while(!r.done){ seen.push(r.value.idx); var junk=[]; for(var j=0;j<3000;j++) junk.push({j:j, s:'x'+j}); gc(); r=it.next({tag:seen.length}); gc() } log(seen.join('')); log(r.value)""" "01234,10:k:5"
    c "gen-gc" "collect-with-operands-on-eval-stack" """function mk(i){ return {n:i} } function sum(a,b,c){ return a.n+b.n+c.n } function* g(){ var t=0; for(var i=0;i<4;i++){ t+=sum(mk(i), yield i, (gc(), mk(i*2))) } return t } var it=g(); var r=it.next(); while(!r.done){ var pad=[]; for(var j=0;j<2000;j++) pad.push([j]); gc(); r=it.next(mk(100)) } log(r.value)""" "418"
    c "gen-gc" "fifty-suspended-generators" """function* g(id){ var o={id:id}; var s=0; while(true){ var x=yield o; if(x<0) return o.id+':'+s; s+=x } } var gens=[]; for(var i=0;i<50;i++){ var it=g(i); it.next(); gens.push(it) } for(var round=1;round<=3;round++){ gc(); var junk=[]; for(var j=0;j<2000;j++) junk.push({j:j}); for(var i=0;i<gens.length;i++) gens[i].next(round*i) } gc(); var out=[]; for(var i=0;i<gens.length;i+=7) out.push(gens[i].next(-1).value); log(out.join(','))""" "0:0,7:42,14:84,21:126,28:168,35:210,42:252,49:294"
    c "gen-gc" "only-the-iterator-keeps-the-frame-alive" """var it=(function(){ function* g(){ var big=[]; for(var i=0;i<100;i++) big.push('s'+i); yield big.length; yield big[99]; } return g() })(); log(it.next().value); gc(); var junk=[]; for(var j=0;j<5000;j++) junk.push({j:j}); gc(); log(it.next().value)""" "100,s99"
    c "gen-gc" "catch-in-generator-after-callee-collects" """function boom(o){ gc(); var j=[]; for(var i=0;i<500;i++) j.push({i:i}); gc(); throw 'boom'+o.v } function* g(){ var o={v:1}; var a=['a']; for(var i=0;i<3;i++){ try{ boom(o) }catch(e){ a.push(e); o.v++; yield a.join('+') } } return o.v } var it=g(); log(it.next().value); gc(); log(it.next().value); log(it.next().value); log(it.next().value)""" "a+boom1,a+boom1+boom2,a+boom1+boom2+boom3,4"
    c "gen-gc" "collect-inside-try-finally-around-yield" """function* g(){ var o={n:0}; try{ for(var i=0;i<3;i++){ try{ gc(); o.n+=(yield o.n) }finally{ gc(); o.n++ } } }finally{ log('end '+o.n) } return o } var it=g(); it.next(); gc(); it.next(10); gc(); it.next(20); gc(); var r=it.next(30); log(r.value.n+':'+r.done)""" "end 63,63:true"
    c "gen-gc" "in-place-baseline-roots-interleaved-resume"
        """function pair(o,x){return o.n+x.n} function* walk(){var local={n:5}, captured={n:11}; function fromEnv(){return captured.n} try{var a=pair({n:3},yield {n:1}); gc(); yield a+this.n+local.n+fromEnv()}finally{gc(); log(this.n+local.n+fromEnv())}} var a=({n:7,g:walk}).g(), b=({n:13,g:walk}).g(); log(a.next().value.n); log(b.next().value.n); gc(); log(b.next({n:17}).value); log(a.next({n:19}).value); log(a.return(31).value); log(b.return(37).value)"""
        "1,1,49,45,23,31,29,37"
    c "gen-gc" "heavy-allocation-between-resumes" """function* g(){ var parts=[]; for(var i=0;i<20;i++){ var s={i:i, t:'p'+i}; var x=yield s; parts.push(s.t+x.k) } return parts.join('') } var it=g(); var r=it.next(); var n=0; while(!r.done){ var junk=[]; for(var j=0;j<20000;j++) junk.push({j:j, a:[j, j+1], s:'q'+j}); r=it.next({k:n++}) } log(r.value.length+':'+r.value.slice(0,12))""" "80:p00p11p22p33"
    c "gc-roots" "catch-after-callee-collects" """function thrower(o){ var junk=[]; for(var i=0;i<3;i++){ gc(); junk.push({i:i}) } throw 'x' } function f(){ var obj={v:'obj'}; var arr=[1,2,3]; try{ thrower(obj) }catch(e){ } gc(); gc(); var pad=[]; for(var i=0;i<1000;i++) pad.push({p:i}); return obj.v+arr.join('') } log(f())""" "obj123"

    c "gen-gc" "outer-scope-chain-survives-collections" """function nop(){ return 'n' } function mk(){ var k=1; return function*(){ for(var i=0;i<3;i++){ gc(); var j=[]; for(var q=0;q<100;q++) j.push({q:q}); yield nop()+k+i } } } log(all(mk()()))""" "n10+n11+n12"
    c "gc-roots" "closure-scope-chain-survives-collections" """function nop(){ return 'n' } function mkIter(){ var i=0; return {next:function(){ gc(); var j=[]; for(var k=0;k<100;k++) j.push({k:k}); return nop()+(i++) }} } var it=mkIter(); log(it.next()); log(it.next()); log(it.next())""" "n0,n1,n2"
    c "iter-protocol" "spread-next-collects-and-defines-properties" """var n=0; var iter={[Symbol.iterator](){return {next(){ n++; gc(); var r={}; Object.defineProperty(r,'value',{value:n,enumerable:true}); r.done = n>2; return r }}}}; log([...iter,3].join('+'))""" "1+2+3"
    c "iter-protocol" "spread-generator-collecting-twice-per-step" """function* g(){ for(var i=0;i<4;i++){ gc(); var o={v:i}; gc(); yield o } } log([...g()].map(function(o){return o.v}).join('+'))""" "0+1+2+3"

    // ---- yield* ----
    c "yield-star" "delegate-to-generator" """function* inner(){yield 1;yield 2} function* outer(){yield 0; yield* inner(); yield 3} log(all(outer()))""" "0+1+2+3"
    c "yield-star" "delegate-to-array" """function* g(){yield* [1,2,3]} log(all(g()))""" "1+2+3"
    c "yield-star" "delegate-to-custom-iterator" """var iter={[Symbol.iterator](){var i=0;return {next(){return i<3?{value:i++,done:false}:{value:'R',done:true}}}}}; function* g(){var r=yield* iter; log('r='+r)} log(all(g()))""" "r=R,0+1+2"
    c "yield-star" "expression-value" """function* inner(){yield 1; return 'ret'} function* outer(){var v=yield* inner(); yield 'got '+v} log(all(outer()))""" "1+got ret"
    c "yield-star" "forwards-next-value" """function* inner(){var a=yield 'i1'; log('inner got '+a); var b=yield 'i2'; log('inner got '+b)} function* outer(){yield* inner()} var it=outer(); it.next('x'); it.next('A'); it.next('B')""" "inner got A,inner got B"
    c "yield-star" "forwards-throw" """function* inner(){try{yield 1}catch(e){log('inner caught '+e); yield 'recovered'}} function* outer(){yield* inner(); yield 'outer-end'} var it=outer(); it.next(); log(it.throw('T').value); log(it.next().value)""" "inner caught T,recovered,outer-end"
    c "yield-star" "forwards-return" """function* inner(){try{yield 1}finally{log('inner fin')}} function* outer(){try{yield* inner()}finally{log('outer fin')}} var it=outer(); it.next(); var r=it.return('R'); log(r.value+':'+r.done)""" "inner fin,outer fin,R:true"
    c "yield-star" "inner-without-throw" """var iter={[Symbol.iterator](){return {next(){return {value:1,done:false}}, return(){log('closed');return {}}}}}; function* g(){yield* iter} var it=g(); it.next(); try{it.throw('x')}catch(e){log(e instanceof TypeError)}""" "closed,true"
    c "yield-star" "delegate-to-string" """function* g(){yield* 'ab'} log(all(g()))""" "a+b"
    c "yield-star" "three-level-chain" """function* a(){yield 1; yield* b()} function* b(){yield 2; yield* c()} function* c(){yield 3} log(all(a()))""" "1+2+3"
    c "yield-star" "return-calls-custom-return" """var iter={[Symbol.iterator](){return {next(){return {value:1,done:false}}, return(v){log('ret '+v);return {value:v,done:true}}}}}; function* g(){yield* iter} var it=g(); it.next(); var r=it.return('Q'); log(r.value+':'+r.done)""" "ret Q,Q:true"
    c "yield-star" "delegate-to-empty" """function* g(){yield* []; yield 'x'} log(all(g()))""" "x"

    // ---- iteration protocol consumers ----
    c "iter-protocol" "for-of-generator" """function* g(){yield 1;yield 2;yield 3} var o=[]; for(var v of g()) o.push(v); log(o.join('+'))""" "1+2+3"
    c "iter-protocol" "for-of-break-calls-return" """function* g(){try{yield 1;yield 2;yield 3}finally{log('closed')}} for(var v of g()){ log(v); if(v==2) break }""" "1,2,closed"
    c "iter-protocol" "spread" """function* g(){yield 1;yield 2} log([...g(),3].join('+'))""" "1+2+3"
    c "iter-protocol" "destructuring-closes" """function* g(){try{yield 1;yield 2;yield 3}finally{log('closed')}} var [a,b]=g(); log(a+':'+b)""" "closed,1:2"
    c "iter-protocol" "array-from" """function* g(){yield 1;yield 2} log(Array.from(g()).join('+'))""" "1+2"
    c "iter-protocol" "for-of-infinite-break" """function* nat(){var i=0; while(true) yield i++} for(var v of nat()){ if(v>=3) break } log(v)""" "3"
    c "iter-protocol" "for-of-infinite-break-closes" """function* nat(){try{var i=0; while(true) yield i++}finally{log('closed')}} for(var v of nat()){ if(v>=2) break } log(v)""" "closed,2"
    c "iter-protocol" "destructure-infinite" """function* nat(){var i=0;while(true)yield i++} var [a,b]=nat(); log(a+':'+b)""" "0:1"
    c "iter-protocol" "for-of-return-closes" """function* g(){try{yield 1;yield 2}finally{log('closed')}} function f(){for(var v of g()){return v}} log(f())""" "closed,1"
    c "iter-protocol" "for-of-continue" """function* g(){yield 1;yield 2;yield 3} for(var v of g()){ if(v==2) continue; log(v)}""" "1,3"
    c "iter-protocol" "for-of-is-lazy" """function* g(){log('p1'); yield 1; log('p2'); yield 2} for(var v of g()){ log('v'+v) }""" "p1,v1,p2,v2"
    c "iter-protocol" "for-of-throw-closes" """function* g(){try{yield 1;yield 2}finally{log('closed')}} try{ for(var v of g()){ throw 'x' } }catch(e){log(e)}""" "closed,x"
    c "iter-protocol" "map-from-generator" """function* g(){yield ['a',1];yield ['b',2]} var m=new Map(g()); log(m.get('b'))""" "2"
    c "iter-protocol" "spread-call" """function f(a,b,c){return a+b+c} function* g(){yield 1;yield 2;yield 3} log(f(...g()))""" "6"
    c "iter-protocol" "for-of-custom-infinite-return" """var it={[Symbol.iterator](){var i=0;return{next(){return {value:i++,done:false}},return(){log('ret');return {}}}}}; for(var v of it){ if(v==2) break} log(v)""" "ret,2"

    // ---- stage S3: yield* delegation on baseline activations (expectations from Node) ----
    c "yield-star" "two-levels-forward-next-throw-return" """function* leaf(){ try{ var a=yield 'l1'; log('leaf got '+a); try{ yield 'l2' }catch(e){ log('leaf caught '+e); yield 'l3' } yield 'l4' }finally{ log('leaf fin') } } function* mid(){ try{ var r=yield* leaf(); log('mid r '+r) }finally{ log('mid fin') } } function* top(){ try{ yield* mid() }finally{ log('top fin') } } var it=top(); log(it.next().value); log(it.next('N').value); log(it.throw('T').value); var r=it.return('R'); log(r.value+':'+r.done); log(it.next().done)""" "l1,leaf got N,l2,leaf caught T,l3,leaf fin,mid fin,top fin,R:true,true"
    c "yield-star" "return-injected-inside-try-finally" """function* inner(){ try{ yield 1; yield 2 }finally{ log('inner fin') } } function* outer(){ try{ log('before'); yield* inner(); log('not reached') }finally{ log('outer fin'); yield 'cleanup' } } var it=outer(); log(it.next().value); var a=it.return('R'); log(a.value+':'+a.done); var b=it.next(); log(b.value+':'+b.done); log(it.next().done)""" "before,1,inner fin,outer fin,cleanup:false,R:true,true"
    c "yield-star" "inner-yields-while-returning" """function* inner(){ try{ yield 1 }finally{ yield 'pending' } } function* outer(){ var v=yield* inner(); log('v '+v); yield 'after' } var it=outer(); it.next(); var a=it.return('R'); log(a.value+':'+a.done); var b=it.next(); log(b.value+':'+b.done); log(it.next().done)""" "pending:false,v R,after:false,true"
    c "yield-star" "inner-result-object-passes-through" """var iter={[Symbol.iterator](){ var i=0; return {next(v){ i++; return i<3?{value:'v'+i,done:false,extra:'x'+i,sent:v}:{value:'fin',done:true,extra:'never'} }} }}; function* g(){ var r=yield* iter; log('r '+r) } var it=g(); var a=it.next('first'); log(a.value+':'+a.extra+':'+a.sent); var b=it.next('second'); log(b.value+':'+b.extra+':'+b.sent); var c=it.next(); log(c.value+':'+c.done+':'+c.extra)""" "v1:x1:undefined,v2:x2:second,r fin,undefined:true:undefined"
    c "yield-star" "value-mid-expression" """function* a(){ yield 'a1'; return 10 } function* b(){ yield 'b1'; return 5 } function f(x,y,z){ return x+'/'+y+'/'+z } function* g(){ var s=1+(yield* a()); log(s); log(f('p', yield* a(), yield* b())) } log(all(g()))""" "11,p/10/5,a1+a1+b1"
    c "yield-star" "throw-finishing-inner-continues-outer" """function* inner(){ try{ yield 1 }catch(e){ return 'handled '+e } } function* outer(){ var v=yield* inner(); log(v); yield 'next' } var it=outer(); it.next(); var r=it.throw('T'); log(r.value+':'+r.done)""" "handled T,next:false"
    c "yield-star" "inner-without-return-on-return" """var iter={[Symbol.iterator](){ return {next(){ return {value:1,done:false} }} }}; function* g(){ try{ yield* iter }finally{ log('fin') } } var it=g(); it.next(); var r=it.return('Q'); log(r.value+':'+r.done); log(it.next().done)""" "fin,Q:true,true"
    c "yield-star" "inner-return-not-done-keeps-delegating" """var n=0; var iter={[Symbol.iterator](){ return {next(){ return {value:'n'+(n++),done:false} }, return(v){ log('ret '+v); return n<3?{value:'still',done:false}:{value:'gone '+v,done:true} }} }}; function* g(){ yield* iter } var it=g(); it.next(); var a=it.return('A'); log(a.value+':'+a.done); it.next(); it.next(); var b=it.return('B'); log(b.value+':'+b.done)""" "ret A,still:false,ret B,gone B:true"
    c "yield-star" "non-iterable-operand-throws-inside" """function* g(){ try{ yield* 5 }catch(e){ log(e instanceof TypeError); yield 'recovered' } try{ yield* undefined }catch(e){ log(e instanceof TypeError) } } log(all(g()))""" "true,true,recovered"
    c "yield-star" "inner-next-result-not-object" """var iter={[Symbol.iterator](){ return {next(){ return 7 }} }}; function* g(){ try{ yield* iter }catch(e){ log(e instanceof TypeError) } } log(g().next().done)""" "true,true"
    c "yield-star" "inner-throws-propagates-through-outer-finally" """function* inner(){ yield 1; throw 'inner-boom' } function* outer(){ try{ yield* inner() }finally{ log('outer fin') } } var it=outer(); it.next(); try{ it.next() }catch(e){ log('caught '+e) } log(it.next().done)""" "outer fin,caught inner-boom,true"
    c "yield-star" "delegation-under-gc-pressure" """function mk(tag,n){ var i=0; return {[Symbol.iterator](){ return {next(v){ gc(); var j=[]; for(var k=0;k<300;k++) j.push({k:k,s:tag+k}); gc(); return i<n?{value:{t:tag+(i++),v:v},done:false}:{value:{r:tag+'-ret'},done:true} }} }} } function* mid(tag){ var r=yield* mk(tag,3); gc(); return r.r } function* top(){ var a=yield* mid('a'); var b=yield* mid('b'); return a+'+'+b } var it=top(); var out=[]; var r=it.next({s:0}); var n=0; while(!r.done){ out.push(r.value.t+(r.value.v?r.value.v.s:'')); var pad=[]; for(var q=0;q<500;q++) pad.push([q]); gc(); r=it.next({s:++n}) } log(out.join(',')); log(r.value)""" "a0,a11,a22,b0,b14,b25,a-ret+b-ret"
    c "yield-star" "recursive-tree-walk" """function* walk(t){ if(!t) return 0; var l=yield* walk(t.l); yield t.v; var r=yield* walk(t.r); return l+r+1 } var it=walk({v:2,l:{v:1},r:{v:4,l:{v:3},r:{v:5}}}); var o=[]; var s=it.next(); while(!s.done){ o.push(s.value); s=it.next() } log(o.join('+')); log(s.value)""" "1+2+3+4+5,5"
    c "gen-basic" "class-static-and-computed-generator-methods" """class S3Coll{ constructor(){ this.a=[1,2,3] } *[Symbol.iterator](){ yield* this.a } static *range(n){ for(var i=0;i<n;i++) yield i } *pairs(){ for(var v of this.a) yield v+':'+v*v } } log([...new S3Coll()].join('+')); log(all(S3Coll.range(3))); log(all(new S3Coll().pairs())); var o=[]; for(var v of new S3Coll()) o.push(v*2); log(o.join('+'))""" "1+2+3,0+1+2,1:1+2:4+3:9,2+4+6"

    // ---- stage S3: lazy, closing iteration protocol (expectations from Node) ----
    c "iter-protocol" "for-of-return-closes-before-later-values" """function* g(){ try{ log('y1'); yield 1; log('y2'); yield 2 }finally{ log('closed') } } function f(){ for(var v of g()){ log('body '+v); return v } } log(f())""" "y1,body 1,closed,1"
    c "iter-protocol" "for-of-throw-closes-before-later-values" """function* g(){ try{ log('y1'); yield 1; log('y2'); yield 2 }finally{ log('closed') } } try{ for(var v of g()){ log('body '+v); throw 'x' } }catch(e){ log(e) }""" "y1,body 1,closed,x"
    c "iter-protocol" "next-observes-loop-body-effects" """var limit=2; var it={[Symbol.iterator](){ var i=0; return {next(){ return i<limit?{value:i++,done:false}:{value:undefined,done:true} }} }}; var seen=[]; for(var v of it){ seen.push(v); if(v==1 && limit<5) limit=5 } log(seen.join('+'))""" "0+1+2+3+4"
    c "iter-protocol" "side-effects-interleave-per-iteration" """var it={[Symbol.iterator](){ var i=0; return {next(){ log('next'+i); return i<3?{value:i++,done:false}:{value:undefined,done:true} }} }}; for(var v of it){ log('body'+v) } log('end')""" "next0,body0,next1,body1,next2,body2,next3,end"
    c "iter-protocol" "for-of-break-in-nested-try-finally" """function* g(){ try{ yield 1; yield 2; yield 3 }finally{ log('gen closed') } } function f(){ for(var v of g()){ try{ try{ if(v==2) break; log('v'+v) }finally{ log('inner fin '+v) } }finally{ log('outer fin '+v) } } log('after') } f()""" "v1,inner fin 1,outer fin 1,inner fin 2,outer fin 2,gen closed,after"
    c "iter-protocol" "for-of-inside-try-finally-break-and-return" """function* g(){ try{ yield 1; yield 2 }finally{ log('closed') } } function f(mode){ try{ for(var v of g()){ if(mode=='b') break; if(mode=='r') return 'ret'; if(mode=='t') throw 'thr' } return 'normal' }finally{ log('fin '+mode) } } log(f('b')); log(f('r')); try{ f('t') }catch(e){ log(e) } log(f('n'))""" "closed,fin b,normal,closed,fin r,ret,closed,fin t,thr,closed,fin n,normal"
    c "iter-protocol" "labeled-continue-closes-inner-only" """function* mk(tag,n){ try{ for(var i=0;i<n;i++) yield tag+i }finally{ log('closed '+tag) } } outer: for(var a of mk('o',2)){ for(var b of mk('i',3)){ if(b=='i1') continue outer; log(a+b) } log('never') } log('end')""" "o0i0,closed i,o1i0,closed i,closed o,end"
    c "iter-protocol" "labeled-break-closes-inner-then-outer" """function* mk(tag,n){ try{ for(var i=0;i<n;i++) yield tag+i }finally{ log('closed '+tag) } } outer: for(var a of mk('o',3)){ for(var b of mk('i',3)){ if(a=='o1') break outer; if(b=='i1') break; log(a+b) } log('tail '+a) } log('end')""" "o0i0,closed i,tail o0,closed i,closed o,end"
    c "iter-protocol" "nested-return-closes-inner-then-outer" """function* mk(tag){ try{ yield tag+1; yield tag+2 }finally{ log('closed '+tag) } } function f(){ for(var a of mk('o')){ for(var b of mk('i')){ return a+b } } } log(f())""" "closed i,closed o,o1i1"
    c "iter-protocol" "continue-and-exhaustion-do-not-close" """var it={[Symbol.iterator](){ var i=0; return {next(){ return i<3?{value:i++,done:false}:{value:undefined,done:true} }, return(){ log('return'); return {} }} }}; for(var v of it){ if(v==1) continue; log('v'+v) } log('end')""" "v0,v2,end"
    c "iter-protocol" "return-method-throwing" """function mk(){ return {[Symbol.iterator](){ return this }, next(){ return {value:1,done:false} }, return(){ log('return'); throw 'from-return' }} } try{ for(var v of mk()){ throw 'body' } }catch(e){ log('1 '+e) } try{ for(var v of mk()){ break } }catch(e){ log('2 '+e) } function f(){ for(var v of mk()){ return 'r' } } try{ log(f()) }catch(e){ log('3 '+e) }""" "return,1 body,return,2 from-return,return,3 from-return"
    c "iter-protocol" "return-result-not-object" """function mk(){ return {[Symbol.iterator](){ return this }, next(){ return {value:1,done:false} }, return(){ log('return'); return 5 }} } try{ for(var v of mk()){ break } }catch(e){ log('1 '+(e instanceof TypeError)) } try{ for(var v of mk()){ throw 'body' } }catch(e){ log('2 '+e) }""" "return,1 true,return,2 body"
    c "iter-protocol" "next-throwing-does-not-close" """var n=0; var it={[Symbol.iterator](){ return this }, next(){ if(++n==2) throw 'next-boom'; return {value:n,done:false} }, return(){ log('return'); return {} }}; try{ for(var v of it){ log('v'+v) } }catch(e){ log(e) }""" "v1,next-boom"
    c "iter-protocol" "result-done-getter-throwing-does-not-close" """var it2={[Symbol.iterator](){ return this }, next(){ return {get done(){ throw 'done-boom' }, value:1} }, return(){ log('return'); return {} }}; try{ for(var v of it2){ log('never') } }catch(e){ log(e) }""" "done-boom"
    c "iter-protocol" "accessor-done-and-value-on-results" """var n=0; var it={[Symbol.iterator](){ return this }, get next(){ log('get next'); return function(){ return {get done(){ log('gd'); return n++>=2 }, get value(){ log('gv'); return 'val'+n }} } }}; for(var v of it){ log('body '+v) } log([...it].length); n=0; var [a]=it; log(a)""" "get next,gd,gv,body val1,gd,gv,body val2,gd,get next,gd,0,get next,gd,gv,val1"
    c "iter-protocol" "non-iterable-is-typeerror" """try{ for(var v of {a:1,[Symbol.iterator]:5}){ log('never') } }catch(e){ log(e instanceof TypeError) } try{ for(var v of {[Symbol.iterator](){ return 3 }}){ log('never') } }catch(e){ log(e instanceof TypeError) } try{ for(var v of {[Symbol.iterator](){ return {next(){ return 1 }} }}){ log('never') } }catch(e){ log(e instanceof TypeError) }""" "true,true,true"
    c "iter-protocol" "for-of-in-generator-suspends-mid-loop" """function* src(){ try{ yield 1; yield 2; yield 3 }finally{ log('src closed') } } function* g(){ try{ for(var v of src()){ var got=yield v*10; log('got '+got) } }finally{ log('g fin') } } var it=g(); log(it.next().value); gc(); log(it.next('a').value); gc(); var r=it.return('R'); log(r.value+':'+r.done); var it2=g(); it2.next(); try{ it2.throw('X') }catch(e){ log('caught '+e) } log(all(g()))""" "10,got a,20,src closed,g fin,R:true,src closed,g fin,caught X,got undefined,got undefined,got undefined,src closed,g fin,10+20+30"
    c "iter-protocol" "nested-for-of-in-generator-across-suspends" """function* mk(tag,n){ try{ for(var i=0;i<n;i++){ gc(); yield tag+i } }finally{ log('closed '+tag) } } function* g(){ for(var a of mk('o',2)){ for(var b of mk('i',2)){ var junk=[]; for(var k=0;k<200;k++) junk.push({k:k}); yield a+b } } } var it=g(); var o=[]; o.push(it.next().value); gc(); o.push(it.next().value); gc(); o.push(it.next().value); log(o.join('+')); var r=it.return('R'); log(r.value+':'+r.done)""" "closed i,o0i0+o0i1+o1i0,closed i,closed o,R:true"
    c "iter-protocol" "arrays-mutated-during-for-of" """var a=[1,2,3]; var n=0; for(var v of a){ if(n++<3) a.push(v*10) } log(a.join('+')+':'+n); var b=[1,2,3,4]; var s=[]; for(var v of b){ s.push(v); b.length=2 } log(s.join('+')); var c=[1,,3]; var t=[]; for(var v of c){ t.push(String(v)) } log(t.join('+')); var d=[]; for(var i=0;i<100;i++) d.push(i); var sum=0; for(var v of d){ sum+=v } log(sum)""" "1+2+3+10+20+30:6,1+2,1+undefined+3,4950"
    c "iter-protocol" "large-arrays" """var a=[]; for(var i=0;i<70000;i++) a.push(1); var n=0, s=0; for(var v of a){ n++; s+=v } log(n+':'+s); var b=new Array(70000).fill(2); n=0; s=0; for(var v of b){ n++; s+=v } log(n+':'+s)""" "70000:70000,70000:140000"
    c "iter-protocol" "for-of-destructuring-patterns" """var o=[]; for(var [k,v] of new Map([['a',1],['b',2]])) o.push(k+'='+v); for(const {x,y} of [{x:1,y:2},{x:3,y:4}]) o.push(x+y); for(let [p,[q,r]] of [[1,[2,3]]]) o.push(p+q+r); log(o.join('+')); function* g(){ try{ yield [1,2]; yield [3,4] }finally{ log('closed') } } for(var [m,n] of g()){ log(m+':'+n); break }""" "a=1+b=2+3+7+6,1:2,closed"
    c "iter-protocol" "for-of-strings-sets-maps" """var o=[]; for(var ch of 'abc') o.push(ch); for(var v of new Set([1,2,2,3])) o.push(v); for(var e of new Map([['k','v']])) o.push(e[0]+e[1]); log(o.join('+'))""" "a+b+c+1+2+3+kv"
    c "iter-protocol" "destructuring-does-not-close-when-exhausted" """function mk(n){ var i=0; return {[Symbol.iterator](){ return this }, next(){ log('next'); return i<n?{value:i++,done:false}:{value:undefined,done:true} }, return(){ log('return'); return {} }} } var [a,b,c]=mk(2); log(a+':'+b+':'+c); var [d]=mk(2); log(d); var [e,...rest]=mk(3); log(e+':'+rest.join('|')); var []=mk(1); log('empty')""" "next,next,next,0:1:undefined,next,return,0,next,next,next,next,0:1|2,return,empty"
    c "iter-protocol" "destructuring-assignment-parameters-nested" """function* g(){ try{ yield 1; yield [2,3]; yield 4 }finally{ log('closed') } } var x,y,z; [x,[y,z]]=g(); log(x+':'+y+':'+z); function f([p,q],{r:[s]}){ return p+':'+String(q)+':'+s } log(f(g(),{r:g()})); var [h=7,i=8]=(function*(){ yield undefined })(); log(h+':'+i)""" "closed,1:2:3,closed,closed,1:2,3:1,7:8"
    c "iter-protocol" "destructuring-arrays-and-strings" """var [a,b,...c]=[1,2,3,4]; log(a+':'+b+':'+c.join('|')); var [d,,e]='xyz'; log(d+e); var [f,g]=[1]; log(f+':'+g); var arr=[5,6]; var [h,i]=arr; arr.push(7); log(h+':'+i+':'+arr.length)""" "1:2:3|4,xz,1:undefined,5:6:3"
    c "iter-protocol" "spread-and-array-from-custom-iterators" """function mk(n){ var i=0; return {[Symbol.iterator](){ return this }, next(){ return i<n?{value:i++,done:false}:{value:undefined,done:true} }, return(){ log('return'); return {} }} } log([...mk(3)].join('+')); log(Math.max(...mk(4))); log(Array.from(mk(3),function(v,i){ return v*10+i }).join('+')); log(Array.from({length:2,0:'a',1:'b'}).join('+')); log(Array.from('hi').join('+')); log([...'yo',...[1,2],...new Set([3])].join('+'))""" "0+1+2,3,0+11+22,a+b,h+i,y+o+1+2+3"
    c "iter-protocol" "infinite-iterators-terminate" """function* nat(){ var i=0; while(true) yield i++ } var s=0; outer: for(var a of nat()){ for(var b of nat()){ if(b>a) continue outer; if(a>3) break outer; s+=a*b } } log(s); var [x,y,z]=nat(); log(x+':'+y+':'+z); function first(n){ var o=[]; for(var v of nat()){ if(o.length==n) return o; o.push(v) } } log(first(4).join('+'))""" "25,0:1:2,0+1+2+3"
    c "gc-roots" "spread-nested-in-spread-under-gc" """function mk2(tag){ var i=0; return {[Symbol.iterator](){ return {next(){ gc(); var j=[]; for(var k=0;k<200;k++) j.push({k:k}); return i<2?{value:tag+'.'+(i++),done:false}:{value:undefined,done:true} }} }} } var o={[Symbol.iterator](){ var i=0; return {next(){ gc(); if(i<3){ i++; var inner=[...mk2('t'+i)]; gc(); return {value:inner.join('|'),done:false} } return {done:true,value:undefined} }} }}; log(['head',...o,'tail'].join('+')); function cat(){ return Array.prototype.slice.call(arguments).join('/') } log(cat(...o,...mk2('z')))""" "head+t1.0|t1.1+t2.0|t2.1+t3.0|t3.1+tail,t1.0|t1.1/t2.0|t2.1/t3.0|t3.1/z.0/z.1"
    c "gc-roots" "array-from-custom-iterator-under-gc" """function mk(n){ return {[Symbol.iterator](){ var i=0; return {next(){ gc(); var j=[]; for(var k=0;k<400;k++) j.push({k:k,s:'x'+k}); gc(); return i<n?{value:{v:i++},done:false}:{value:undefined,done:true} }} }} } log(Array.from(mk(5)).map(function(o){ return o.v }).join('+')); log(Array.from(mk(4),function(o){ gc(); var pad=[]; for(var q=0;q<300;q++) pad.push([q]); return {w:o.v*2} }).map(function(o){ return o.w }).join('+'))""" "0+1+2+3+4,0+2+4+6"
    c "gc-roots" "for-of-record-survives-collections" """function mk(n){ return {[Symbol.iterator](){ var i=0; return {next(){ gc(); return i<n?{value:{v:i++},done:false}:{value:undefined,done:true} }, return(){ log('return'); return {} }} }} } var t=0; for(var o of mk(6)){ var junk=[]; for(var k=0;k<1500;k++) junk.push({k:k,a:[k]}); gc(); t+=o.v; gc() } log(t); for(var o of mk(6)){ var junk2=[]; for(var k=0;k<1500;k++) junk2.push({k:k}); gc(); if(o.v==3) break } log(o.v)""" "15,return,3"
    c "gc-roots" "destructuring-iterator-under-gc" """function mk(n){ return {[Symbol.iterator](){ var i=0; return {next(){ gc(); var j=[]; for(var k=0;k<400;k++) j.push({k:k}); gc(); return i<n?{value:{v:'e'+(i++)},done:false}:{value:undefined,done:true} }, return(){ gc(); log('return'); return {} }} }} } var [a,b,c]=mk(5); gc(); log(a.v+b.v+c.v); var [d,...rest]=mk(4); gc(); log(d.v+':'+rest.map(function(o){ return o.v }).join('|'))""" "return,e0e1e2,e0:e1|e2|e3"
    c "shadowed" "patched-array-iterator-honoured-by-all-consumers" """var saved=Array.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=function(){ log('patched'); var i=0, self=this; return {next(){ return i<self.length?{value:self[i++]+100,done:false}:{value:undefined,done:true} }} }; var o=[]; for(var v of [1,2]) o.push(v); var sp=[...[3,4]]; var [p,q]=[5,6]; var af=Array.from([7,8]); function f(a,b){ return a+'&'+b } var call=f(...[9,10]); Array.prototype[Symbol.iterator]=saved; log(o.join('+')); log(sp.join('+')); log(p+':'+q); log(af.join('+')); log(call); var o2=[]; for(var v of [1,2]) o2.push(v); log(o2.join('+'))""" "patched,patched,patched,patched,patched,101+102,103+104,105:106,107+108,109&110,1+2"
    c "shadowed" "patched-array-iterator-prototype-next" """var AIP=Object.getPrototypeOf([][Symbol.iterator]()); var orig=AIP.next; AIP.next=function(){ var r=orig.call(this); if(!r.done) r.value=r.value*2; return r }; var o=[], sp, a, b; try{ for(var v of [1,2,3]) o.push(v); sp=[...[4,5]]; [a,b]=[6,7] }finally{ AIP.next=orig } log(o.join('+')); log(sp.join('+')); log(a+':'+b); var o2=[]; for(var v of [1,2]) o2.push(v); log(o2.join('+'))""" "2+4+6,8+10,12:14,1+2"
    // xfail: an @@iterator defined on an array *instance* is found by a JS-level read
    // (`a[Symbol.iterator]`) but not by the runtime's property-read builtins the protocol uses
    // (they answer with Array.prototype's), so the array still counts as pristine. Assigning
    // `a[Symbol.iterator] = f` is worse still: it overwrites element 0. Both predate S3.
    c "shadowed" "own-iterator-on-array-instance" """var a=[1,2,3]; Object.defineProperty(a,Symbol.iterator,{value:function*(){ yield 'x'; yield 'y' }}); var o=[]; for(var v of a) o.push(v); log(o.join('+')); log([...a].join('+')); var [p,q,r]=a; log(p+':'+q+':'+r)""" "x+y,x+y,x:y:undefined"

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

    // ---- ordinary (non-suspending) JavaScript: closures, this, parameters, destructuring, labels,
    //      switch, loops, accessors, operators, try/catch (added with the HL-tier mode; expectations from Node) ----
    c "plain-closure" "counter-and-independent-instances" """function mk(){ var n=0; return function(){ return ++n } } var c=mk(); c(); log(c()); var d=mk(); log(d()); log(c())""" "2,1,3"
    c "plain-closure" "var-captured-in-loop-is-shared" """var fs=[]; for(var i=0;i<3;i++){ fs.push(function(){ return i }) } log(fs.map(function(f){ return f() }).join('+'))""" "3+3+3"
    c "plain-closure" "let-captured-per-iteration" """var fs=[]; for(let i=0;i<3;i++){ fs.push(function(){ return i }) } log(fs.map(function(f){ return f() }).join('+'))""" "0+1+2"
    c "plain-closure" "two-closures-share-one-variable" """function mk(){ var v=1; return {inc:function(){ v+=10 }, get:function(){ return v }} } var o=mk(); o.inc(); o.inc(); log(o.get())""" "21"
    c "plain-closure" "hoisted-inner-functions" """log(f()); function f(){ return g()+h(2); function g(){ return 'g' } function h(n){ return n*2 } }""" "g4"
    c "plain-closure" "recursion-and-mutual-recursion" """function fib(n){ return n<2?n:fib(n-1)+fib(n-2) } function ev(n){ return n==0?true:od(n-1) } function od(n){ return n==0?false:ev(n-1) } log(fib(15)); log(ev(10)); log(od(7))""" "610,true,true"
    c "plain-closure" "three-level-capture" """function a(x){ return function(y){ return function(z){ x++; return x+y+z } } } var f=a(1)(10); log(f(100)); log(f(100))""" "112,113"
    c "plain-closure" "iife-and-captured-parameter" """var r=(function(a,b){ var t=a; a=b; b=t; return function(){ return a+':'+b } })(1,2); log(r())""" "2:1"
    c "plain-closure" "named-function-expression-self-reference" """var f=function fact(n){ return n<=1?1:n*fact(n-1) }; var g=f; f=null; log(g(5))""" "120"
    c "plain-this" "method-call-and-detached" """var o={k:'K', m:function(){ return this.k }}; log(o.m()); var d=o.m; globalThis.k='G'; log(d()); log((0,o.m)())""" "K,G,G"
    c "plain-this" "call-apply-bind" """function f(a,b){ return this.p+a+b } log(f.call({p:'c'},1,2)); log(f.apply({p:'a'},[3,4])); var b=f.bind({p:'b'},5); log(b(6)); log(b.call({p:'x'},7))""" "c12,a34,b56,b57"
    c "plain-this" "arrow-captures-lexical-this" """var o={k:'K', m:function(){ var a=()=>this.k; var inner={k:'I', run:a}; return inner.run()+[1].map(()=>this.k).join('') }}; log(o.m())""" "KK"
    c "plain-this" "constructor-and-prototype" """function P(n){ this.n=n } P.prototype.get=function(){ return 'p'+this.n }; var a=new P(1), b=new P(2); log(a.get()+b.get()); log(a instanceof P); log(a.constructor===P); log(Object.getPrototypeOf(a)===P.prototype)""" "p1p2,true,true,true"
    c "plain-this" "constructor-returning-object" """function A(){ this.x=1; return {x:2} } function B(){ this.x=1; return 5 } log(new A().x); log(new B().x)""" "2,1"
    c "plain-this" "class-fields-methods-static" """class A{ constructor(n){ this.n=n } get(){ return this.n } static make(n){ return new A(n*2) } } log(new A(3).get()); log(A.make(3).get()); log(typeof A)""" "3,6,function"
    c "plain-this" "class-inheritance-and-super" """class A{ constructor(n){ this.n=n } who(){ return 'A'+this.n } } class B extends A{ constructor(n){ super(n+1); this.m=n } who(){ return 'B'+this.m+'>'+super.who() } } var b=new B(1); log(b.who()); log(b instanceof A); log(b instanceof B)""" "B1>A2,true,true"
    c "plain-this" "class-home-survives-name-shadowing" """class O { constructor(O){this.value=O} get(){return this.value} } class B extends O { constructor(B){super(B+1)} get(B){return super.get()+B} } log(new O(2).get()); log(new B(3).get(5)); try { O(7) } catch(e) { log(e instanceof TypeError) }""" "2,9,true"
    c "plain-this" "method-on-prototype-chain" """var base={hi:function(){ return 'hi '+this.name }}; var o=Object.create(base); o.name='o'; log(o.hi()); log(Object.prototype.hasOwnProperty.call(o,'hi'))""" "hi o,false"
    c "plain-params" "plain-rest-parameters" """function f(a,...r){ return a+':'+r.length+':'+r.join('|') } log(f(1)); log(f(1,2,3)); log(((...xs)=>xs.length)(1,2,3,4))""" "1:0:,1:2:2|3,4"
    c "plain-params" "plain-default-parameters" """function f(a,b=a+1,c=b*2){ return a+','+b+','+c } log(f(1)); log(f(1,5)); log(f(1,undefined,9)); log(f(1,null))""" "1,2,4,1,5,10,1,2,9,1,null,0"
    c "plain-params" "default-evaluated-per-call" """var n=0; function f(x=++n){ return x } f(); f(7); log(f()); log(n)""" "2,2"
    c "plain-params" "arguments-object" """function f(a){ return arguments.length+':'+arguments[1]+':'+Array.prototype.slice.call(arguments).join('|') } log(f(1,2,3)); log(f())""" "3:2:1|2|3,0:undefined:"
    c "plain-params" "missing-and-extra-arguments" """function f(a,b,c){ return String(a)+String(b)+String(c) } log(f(1)); log(f(1,2,3,4))""" "1undefinedundefined,123"
    c "plain-destructure" "object-pattern-defaults-rename-nested" """var {a,b:bb,c=3,d:{e,f=6}}={a:1,b:2,d:{e:5}}; log([a,bb,c,e,f].join('+'))""" "1+2+3+5+6"
    c "plain-destructure" "for-of-destructured-lexical-shadow" """var o={render:()=>42}; function view(){ for(let [k,o] of Object.entries({open:false})){log(o)} for(const {v:o} of [{v:1}]){log(o)} return o.render() } log(view()); function last(){for(var [v] of [[1],[2]]){} return v} log(last())""" "false,1,42,2"
    c "plain-destructure" "array-pattern-swap-holes-rest" """var x=1,y=2; [x,y]=[y,x]; log(x+':'+y); var [p,,q=9,...r]=[1,2,undefined,4,5]; log(p+':'+q+':'+r.join('|'))""" "2:1,1:9:4|5"
    c "plain-destructure" "parameter-patterns" """function f({a,b=2},[c,d]=[3,4]){ return a+b+c+d } log(f({a:1})); log(f({a:1,b:10},[20,30])); var g=({x},[y,z])=>x+y+z; log(g({x:1},[2,3]))""" "10,61,6"
    c "plain-destructure" "assignment-to-members-and-object-rest" """var o={}; ({a:o.x,b:o['y']}={a:1,b:2}); log(o.x+':'+o.y); var {k,...others}={k:1,m:2,n:3}; log(k+':'+Object.keys(others).sort().join('|'))""" "1:2,1:m|n"
    c "plain-label" "labeled-break-nested-loops" """var o=[]; outer: for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(i==1&&j==1) break outer; o.push(i+''+j) } } log(o.join('+')); log(i+':'+j)""" "00+01+02+10,1:1"
    c "plain-label" "labeled-continue-nested-loops" """var o=[]; outer: for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(j==1) continue outer; o.push(i+''+j) } o.push('never') } log(o.join('+'))""" "00+10+20"
    c "plain-label" "labeled-block-break" """var o=[]; blk: { o.push('a'); if(o.length) break blk; o.push('no') } o.push('b'); log(o.join('+'))""" "a+b"
    c "plain-label" "unlabeled-break-inside-labeled-block-in-loop" """var o=[]; for(var i=0;i<3;i++){ blk: { if(i==1) break; o.push('in'+i) } o.push('after'+i) } log(o.join('+'))""" "in0+after0"
    c "plain-label" "labeled-continue-in-while-and-do" """var o=[]; var i=0; a: while(i<3){ i++; var j=0; do{ j++; if(j==2) continue a; o.push(i+''+j) }while(j<3) } log(o.join('+'))""" "11+21+31"
    c "plain-switch" "fallthrough-and-default" """function f(x){ var o=[]; switch(x){ case 1: o.push('one'); case 2: o.push('two'); break; case 3: o.push('three'); default: o.push('dflt') } return o.join('+') } log(f(1)); log(f(2)); log(f(3)); log(f(9))""" "one+two,two,three+dflt,dflt"
    c "plain-switch" "default-in-the-middle" """function f(x){ var o=[]; switch(x){ case 1: o.push('one'); break; default: o.push('dflt'); case 2: o.push('two') } return o.join('+') } log(f(1)); log(f(2)); log(f(9))""" "one,two,dflt+two"
    c "plain-switch" "strict-matching-and-expression-cases" """function f(x){ switch(x){ case '1': return 'str'; case 1: return 'num'; case 1+1: return 'two'; case null: return 'null' } return 'none' } log(f(1)); log(f('1')); log(f(2)); log(f(null)); log(f(undefined))""" "num,str,two,null,none"
    c "plain-switch" "continue-inside-switch-in-loop" """var o=[]; for(var i=0;i<4;i++){ switch(i){ case 1: continue; case 2: break; default: o.push('d'+i) } o.push('a'+i) } log(o.join('+'))""" "d0+a0+a2+d3+a3"
    c "plain-switch" "return-and-nested-switch" """function f(a,b){ switch(a){ case 1: switch(b){ case 1: return 'x'; default: break } return 'y'; default: return 'z' } } log(f(1,1)+f(1,2)+f(2,1))""" "xyz"
    c "plain-switch" "case-tests-evaluated-lazily-in-order" """var o=[]; function t(v){ o.push('t'+v); return v } switch(2){ case t(1): o.push('b1'); break; case t(2): o.push('b2'); break; case t(3): o.push('b3') } log(o.join('+'))""" "t1+t2+b2"
    c "plain-loop" "for-continue-runs-update" """var o=[]; for(var i=0;i<5;i++){ if(i%2) continue; o.push(i) } log(o.join('+')); log(i)""" "0+2+4,5"
    c "plain-loop" "while-and-do-while-break-continue" """var o=[]; var i=0; while(true){ i++; if(i==2) continue; if(i>4) break; o.push(i) } var j=0; do{ j++; if(j==2) continue; o.push('d'+j) }while(j<3); log(o.join('+'))""" "1+3+4+d1+d3"
    c "plain-loop" "nested-loops-inner-break-only" """var o=[]; for(var i=0;i<3;i++){ for(var j=0;j<3;j++){ if(j>i) break; o.push(i+''+j) } } log(o.join('+'))""" "00+10+11+20+21+22"
    c "plain-loop" "for-in-own-and-inherited" """var p={inh:1}; var o=Object.create(p); o.a=1; o.b=2; var ks=[]; for(var k in o) ks.push(k); log(ks.join('+')); var arr=[]; for(var i in {x:1,y:2}) arr.push(typeof i+i); log(arr.join('+'))""" "a+b+inh,stringx+stringy"
    c "plain-loop" "for-with-empty-clauses-and-multiple-vars" """var o=[]; for(var i=0,j=10;;i++,j--){ if(i>=j) break; if(i==1) continue; o.push(i+':'+j) } log(o.length+':'+o[0]+':'+o[3])""" "4:0:10:4:6"
    c "plain-loop" "for-of-plain-array-break-continue" """var o=[]; for(var v of [1,2,3,4,5]){ if(v==2) continue; if(v==4) break; o.push(v) } log(o.join('+')); for(const ch of 'ab') o.push(ch); log(o.join('+'))""" "1+3,1+3+a+b"
    c "plain-loop" "for-of-in-function-with-return" """function find(a,p){ for(var v of a){ if(p(v)) return v } return 'none' } log(find([1,2,3],function(v){ return v>1 })); log(find([],function(){ return true }))""" "2,none"
    c "plain-accessor" "object-literal-getter-setter" """var o={_v:1, get v(){ return this._v*2 }, set v(x){ this._v=x+1 }}; log(o.v); o.v=10; log(o.v); o.v+=1; log(o._v)""" "2,22,24"
    c "plain-accessor" "class-getter-setter" """class A{ constructor(){ this._n=1 } get n(){ return 'g'+this._n } set n(v){ this._n=v*2 } } var a=new A(); log(a.n); a.n=4; log(a.n)""" "g1,g8"
    c "plain-accessor" "define-property-accessor-and-inheritance" """var calls=[]; var p={}; Object.defineProperty(p,'x',{get:function(){ calls.push('get'); return 7 }, set:function(v){ calls.push('set'+v) }, configurable:true}); var c=Object.create(p); log(c.x); c.x=3; log(Object.keys(c).length); log(calls.join('+'))""" "7,0,get+set3"
    c "plain-expr" "short-circuit-side-effects" """var o=[]; function t(v,n){ o.push(n); return v } t(0,'a')&&t(1,'b'); t(1,'c')||t(1,'d'); t(null,'e')??t(1,'f'); t(0,'g')??t(1,'h'); log(o.join('+')); log((0||'x')+(1&&'y')+(null??'z')+(0??'w'))""" "a+c+e+f+g,xyz0"
    c "plain-expr" "compound-assignment-and-increments" """var o={n:1,a:[1,2]}; o.n+=2; o.n*=3; o.a[1]-=5; var i=0; var a=i++ + ++i; var k='n'; o[k]++; --o.a[0]; log([o.n,o.a.join('|'),i,a].join('+')); var u; u??=5; var z=0; z||=7; var w=1; w&&=9; log(u+':'+z+':'+w)""" "10+0|-3+2+2,5:7:9"
    c "plain-expr" "conditional-comma-typeof-void" """var x=5; log(x>3?(x>4?'a':'b'):'c'); log((1,2,3)); log(typeof undeclaredName); log(typeof null+typeof function(){}+typeof 1+typeof 's'+typeof undefined+typeof {}); log(void 0)""" "a,3,undefined,objectfunctionnumberstringundefinedobject,undefined"
    c "plain-expr" "delete-in-instanceof" """var o={a:1,b:2}; log(delete o.a); log('a' in o); log('b' in o); log([] instanceof Array); log({} instanceof Array); log(Object.keys(o).join())""" "true,false,true,true,false,b"
    c "plain-expr" "arithmetic-and-bitwise" """log(7%3); log(-7%3); log(2**10); log(7/2); log(5&3); log(5|3); log(5^3); log(~5); log(1<<4); log(-16>>2); log(-16>>>28); log(0.1+0.2==0.3); log(1/0); log(0/0)""" "1,-1,1024,3.5,1,7,6,-6,16,-4,15,false,Infinity,NaN"
    c "plain-expr" "equality-and-relational" """log(1=='1'); log(1==='1'); log(null==undefined); log(null===undefined); log(NaN==NaN); log('a'<'b'); log('10'<'9'); log(10<9); log('10'<9); log(1+'2'); log('3'*'4')""" "true,false,true,false,false,true,true,false,false,12,12"
    c "plain-expr" "template-optional-chaining-spread" """var o={a:{b:[1,2]}}; log(`x${o.a.b[1]}y${1+1}`); log(o.z?.b); log(o.a?.b?.[0]); log(o.f?.()); function s(a,b,c){ return a+b+c } log(s(...[1,2],3)); log([0,...[1,2],3].join('')); var c={...o,k:1}; log(Object.keys(c).sort().join())""" "x2y2,undefined,1,undefined,6,0123,a,k"
    c "plain-expr" "evaluation-order-of-call-and-member" """var o=[]; function t(n){ o.push(n); return n } var obj={f:function(a,b){ return a+b }}; (t('obj'),obj)[(t('key'),'f')](t(1),t(2)); var arr=[]; arr[t(0)]=t('rhs'); log(o.join('+'))""" "obj+key+1+2+0+rhs"
    c "plain-expr" "object-literal-forms" """var k='dyn'; var v=5; var o={v, [k+'1']:1, m(){ return this.v }, 'q r':2, 3:'three'}; log(o.v+':'+o.dyn1+':'+o.m()+':'+o['q r']+':'+o[3]); log(Object.keys(o).sort().join('|'))""" "5:1:5:2:three,3|dyn1|m|q r|v"
    c "plain-try" "catch-thrown-value-and-error-object" """try{ throw 'v' }catch(e){ log(e) } try{ throw new Error('m') }catch(e){ log(e.message+':'+(e instanceof Error)) } log('end')""" "v,m:true,end"
    c "plain-try" "runtime-type-errors" """try{ var und=undefined; und.x }catch(e){ log(e instanceof TypeError) } try{ null() }catch(e){ log(e instanceof TypeError) } try{ (void 0).f() }catch(e){ log(e instanceof TypeError) }""" "true,true,true"
    c "plain-try" "throw-in-callee-caught-in-caller" """function a(){ throw 'deep' } function b(){ a(); log('no') } function c(){ try{ b() }catch(e){ return 'c:'+e } } log(c()); log(c())""" "c:deep,c:deep"
    c "plain-try" "nested-catch-and-rethrow" """try{ try{ throw 'a' }catch(e){ log('in '+e); throw e+'b' } }catch(e2){ log('out '+e2) } log('end')""" "in a,out ab,end"
    c "plain-try" "catch-parameter-scope" """var e='outer'; try{ throw 'inner' }catch(e){ log(e); var v='hoisted' } log(e); log(v);""" "inner,outer,hoisted"
    c "plain-try" "break-continue-return-out-of-try-catch" """function f(){ var o=[]; for(var i=0;i<4;i++){ try{ if(i==0) continue; if(i==2) break; o.push('t'+i) }catch(e){ o.push('no') } } try{ return o.join('+') }catch(e){} } log(f()); try{ throw 'after' }catch(e){ log(e) }""" "t1,after"
    c "plain-try" "handler-chain-intact-after-many-exits" """function g(n){ for(var i=0;i<n;i++){ try{ try{ if(i%3==0) continue; if(i==7) break; if(i==5) throw 'x' }catch(e){ continue } }catch(e){ } } return i } log(g(9)); function h(){ try{ try{ return 'h' }catch(e){} }catch(e){} } log(h()); try{ throw 'still caught' }catch(e){ log(e) }""" "7,h,still caught"
    c "plain-try" "exception-through-native-callback" """try{ [1,2,3].forEach(function(v){ if(v==2) throw 'cb'+v }) }catch(e){ log(e) } try{ [3,1,2].sort(function(){ throw 'cmp' }) }catch(e){ log(e) } log('end')""" "cb2,cmp,end"
    c "plain-try" "catch-in-loop-resumes" """var o=[]; for(var i=0;i<3;i++){ try{ if(i==1) throw 'e'; o.push('ok'+i) }catch(e){ o.push('c'+i) } } log(o.join('+'))""" "ok0+c1+ok2"
    c "plain-finally" "finally-normal-completion-in-loop" """var o=[]; for(var i=0;i<2;i++){ try{ o.push('t'+i) }finally{ o.push('f'+i) } } log(o.join('+'))""" "t0+f0+t1+f1"
    c "plain-finally" "throw-through-two-finallies-preserves-value" """function f(){ try{ try{ throw {tag:'T'} }finally{ log('in') } }finally{ log('out') } } try{ f() }catch(e){ log(e.tag) }""" "in,out,T"
    c "plain-finally" "runtime-error-through-finally" """function f(){ try{ null.x }finally{ log('fin') } } try{ f() }catch(e){ log(e instanceof TypeError) }""" "fin,true"
    c "plain-finally" "callee-throw-through-caller-finally" """function t(){ throw 'callee' } function f(){ try{ t() }finally{ log('fin') } } try{ f() }catch(e){ log(e) }""" "fin,callee"
    c "plain-finally" "finally-return-swallows-throw" """function f(){ try{ throw 'x' }finally{ return 'fin' } } log(f())""" "fin"
    c "plain-finally" "continue-in-finally-swallows-return" """function f(){ var o=[]; for(var i=0;i<2;i++){ try{ return 'r' }finally{ o.push(i); continue } } return o.join('+') } log(f())""" "0+1"
    c "plain-finally" "finally-in-switch-in-loop-with-labels" """var o=[]; a: for(var i=0;i<3;i++){ switch(i){ case 0: try{ continue a }finally{ o.push('f0') } case 1: try{ break }finally{ o.push('f1') } default: try{ break a }finally{ o.push('f2') } } o.push('after'+i) } log(o.join('+'))""" "f0+f1+after1+f2"
    c "plain-finally" "nested-functions-each-with-finally" """function inner(){ try{ return 'i' }finally{ log('inner fin') } } function outer(){ try{ return inner()+'o' }finally{ log('outer fin') } } log(outer())""" "inner fin,outer fin,io"
    c "plain-finally" "catch-param-visible-finally-sees-updates" """function f(){ var s=''; try{ throw 'e' }catch(x){ s+=x; return s }finally{ s+='F'; log(s) } } log(f())""" "eF,e"
    c "plain-finally" "three-nested-finallies-break-to-middle-label" """var o=[]; a: { try{ b: { try{ try{ break b }finally{ o.push(1) } }finally{ o.push(2) } o.push('no') } o.push('mid') }finally{ o.push(3) } } log(o.join('+'))""" "1+2+mid+3"

    // ---- known gaps in ordinary JS, tracked here instead of in a report (expectations from Node).
    //      Not fixed yet; each is xfail on the tier(s) where it fails, with the observed failure. ----
    c "plain-baseline-gaps" "function-length-property" """function f3(a,b,c){} log(f3.length); log((function(){}).length); log(((a,b)=>0).length)""" "3,0,2"
    c "plain-baseline-gaps" "object-rest-key-order" """var {k,...others}={k:1,m:2,n:3}; log(Object.keys(others).join('|'))""" "m|n"
    c "plain-baseline-gaps" "object-spread-key-order" """var src={a:1,b:2}; var c={...src,k:1}; log(Object.keys(c).join())""" "a,b,k"
    c "plain-baseline-gaps" "object-literal-key-order-with-integer-keys" """var dk='dyn'; var sv=5; var o={sv, [dk+'1']:1, m(){ return 1 }, 'q r':2, 3:'three'}; log(Object.keys(o).join('|'))""" "3|sv|dyn1|m|q r"
    c "plain-baseline-gaps" "for-in-over-array-yields-only-indices" """var seen=[]; for(var i in ['x','y']) seen.push(typeof i+i); log(seen.join('+'))""" "string0+string1"
    c "plain-baseline-gaps" "class-static-getter" """class SG{ static get S(){ return 'static' } } log(SG.S)""" "static"
    c "plain-baseline-gaps" "array-to-string-in-concatenation" """log([1,2]+''); log('a'+[3,[4,5]])""" "1,2,a3,4,5"
    // passes on baseline; HL tier only (see HlTierExpectations)
    c "plain-baseline-gaps" "undeclared-name-throws-reference-error" """try{ notDefinedAnywhere; log('no') }catch(e){ log(e instanceof ReferenceError) }""" "true"
    c "plain-baseline-gaps" "destructured-catch-parameter" """try{ throw {a:1} }catch({a}){ log(a) }""" "1"
    c "plain-baseline-gaps" "rest-element-pattern-parameter" """var g=({x},...[y,z])=>x+y+z; log(g({x:1},2,3))""" "6"
    c "plain-baseline-gaps" "array-literal-holes" """var a=[ , ,3]; log(0 in a); log(1 in a); log(2 in a); log(a.length); var n=0; a.forEach(function(){ n++ }); log(n); log(Object.keys(a).join()); log(JSON.stringify(a)); log([1,,3].lastIndexOf(undefined)); log([1,,3].indexOf(undefined)); log([1,,3].includes(undefined)); log([,'a'].join('-')); log([1,,3].map(function(x){ return x*2 }).join()); log(Object.keys([1,,3].map(function(x){ return x })).join()); log([,].length+':'+[1,,].length+':'+[,,].length); log(a.hasOwnProperty(0)+':'+a.hasOwnProperty(2))""" "false,false,true,3,1,2,[null,null,3],-1,-1,true,-a,2,,6,0,2,1:2:2,false:true"
    c "plain-baseline-gaps" "array-literal-holes-methods" """var c=[1,,3,4,5].copyWithin(0,1); log(Object.keys(c).join()+':'+c.length); var cnt=0; for(var k in [1,,3]) cnt++; log(cnt); log([...[1,,3]].hasOwnProperty(1)); log([1,,3].filter(function(){ return true }).length); log([1,,3].some(function(x){ return x===undefined })); log([1,,3].reduce(function(a,b){ return a+b })); log([1,,3].every(function(x){ return x>0 })); log(Object.keys([1,,3].slice(0)).join()); log(Object.keys([1,,3].concat([,5])).join()); log([1,,3].find(function(x){ return x===undefined })+':'+[1,,3].findIndex(function(x){ return x===undefined })); var u=[1,undefined,3]; log(1 in u); log(Object.keys([1,,3].reverse()).join()); log(Object.entries([,'b']).join())""" "1,2,3,4:5,2,true,2,false,4,true,0,2,0,2,4,undefined:1,true,0,2,1,b"
    c "plain-baseline-gaps" "compound-computed-key-evaluated-once" """var n=0; var o={p:1}; function k(){ n++; return 'p' } o[k()]+=5; log(n+':'+o.p); o[k()]++; log(n+':'+o.p); o[k()]??=9; log(n+':'+o.p); var b=0; function ob(){ b++; return o } ob().p+=1; ob()[k()]*=2; log(b+':'+n+':'+o.p); var a=[1,2]; var i=0; a[i++]+=10; log(i+':'+a.join())""" "1:6,2:7,3:7,2:4:16,1:11,2"
    // (One script holding both of the next two cases segfaulted in the GC stress gate at 65536 when the
    // cases from `catch-rethrow-then-outer-catch-returns` on ran before it in the same process; alone it
    // passes at every interval tried, 32 to 65536. Not root-caused: tests/repro/gc-stress-segfault-array-reflection-script.js.)
    c "plain-baseline-gaps" "array-index-own-property-hasown-and-in" """var a=[1,2,3]; log(a.hasOwnProperty(0)+':'+a.hasOwnProperty(2)+':'+a.hasOwnProperty(3)+':'+a.hasOwnProperty('1')+':'+a.hasOwnProperty('length')); var h=[,1]; log(h.hasOwnProperty(0)+':'+h.hasOwnProperty(1)); var h=[,1]; log((0 in h)+':'+(1 in h)+':'+(2 in h)+':'+('1' in h)+':'+('length' in h)+':'+('push' in h)); var d=[1,2,3]; delete d[1]; log((1 in d)+':'+d.hasOwnProperty(1)+':'+d.length);""" "true:true:false:true:true,false:true,false:true:false:true:true:true,false:false:3"
    c "plain-baseline-gaps" "array-index-own-property-descriptors" """var a=[1,2,3]; var g=Object.getOwnPropertyDescriptor(a,0); log(g.value+':'+g.writable+g.enumerable+g.configurable); log(Object.getOwnPropertyDescriptor(a,'1').value); var l=Object.getOwnPropertyDescriptor(a,'length'); log(l.value+':'+l.writable+l.enumerable+l.configurable); log(Object.getOwnPropertyDescriptor([,1],0)===undefined); var a=[1,2,3]; a.foo=1; log(a.hasOwnProperty('foo')+':'+a.hasOwnProperty('bar')); log([1].propertyIsEnumerable(0)+':'+[1].propertyIsEnumerable(1))""" "1:truetruetrue,2,3:truefalsefalse,true,true:false,true:false"

    // ---- array runtime contracts: validation, HasProperty and abstract conversions ----
    c "plain-array-runtime" "array-runtime-contract-constructor-invalid-length" """var bad=[-1,1.5,NaN,Infinity,-Infinity,4294967296,1e100]; var out=[]; for(var i=0;i<bad.length;i++){ try{ new Array(bad[i]); out.push(false) }catch(e){ out.push(e instanceof RangeError) } } log(out.join('|')); try{ Array(-1); log(false) }catch(e){ log(e instanceof RangeError) }""" "true|true|true|true|true|true|true,true"
    c "plain-array-runtime" "array-runtime-contract-constructor-valid-and-capacity" """var a=new Array(3); log(a.length+':'+a.hasOwnProperty(0)); log(new Array(0).length+':'+new Array(-0).length); var s=new Array('3'); log(s.length+':'+s[0]); var o={valueOf:function(){ throw 'coerced' }}; log(new Array(o)[0]===o); var large=[268435456,536870912,4294967295]; for(var i=0;i<large.length;i++){ try{ var b=new Array(large[i]); log(b.length===large[i]) }catch(e){ log(e instanceof RangeError) } }""" "3:false,0:0,1:3,true,true,true,true"
    c "plain-array-runtime" "array-runtime-contract-callback-validation" """var names=['forEach','map','filter','flatMap','reduce','reduceRight','find','findIndex','findLast','findLastIndex','every','some']; var out=[]; for(var i=0;i<names.length;i++){ var n=0; try{ Array.prototype[names[i]].call([],null,0) }catch(e){ if(e instanceof TypeError) n++ } try{ Array.prototype[names[i]].call([1],null,0) }catch(e){ if(e instanceof TypeError) n++ } out.push(n) } log(out.join('|')); var invalid=[undefined,123,'x',{}]; var n=0; for(var i=0;i<invalid.length;i++){ try{ [].map(invalid[i]) }catch(e){ if(e instanceof TypeError) n++ } } log(n)""" "2|2|2|2|2|2|2|2|2|2|2|2,4"
    c "plain-array-runtime" "array-runtime-contract-callback-validation-order" """var order=''; var o={get length(){ order+='L'; return {valueOf:function(){ order+='N'; return 1 }} }}; Object.defineProperty(o,'0',{get:function(){ order+='G'; return 7 }}); try{ Array.prototype.map.call(o,null) }catch(e){ log(e instanceof TypeError) } log(order); var a=[2]; var ctx={factor:3}; log(a.map(function(v,i,self){ return v*this.factor+i+(self===a?1:0) },ctx).join('|')); log([1,2].reduce(function(a,b){ return a+b },3))""" "true,LN,7,6"
    c "plain-array-runtime" "array-runtime-contract-present-undefined-and-holes" """var proto={1:undefined,3:8}; var o=Object.create(proto); o.length=5; o[0]=undefined; var seen=''; var a=Array.prototype.map.call(o,function(v,i){ seen+=i; return v===undefined?'u':v*2 }); log(seen); log(a.length+':'+Object.keys(a).join('|')+':'+a.join('|')); log(Array.prototype.indexOf.call(o,undefined)); log(Array.prototype.filter.call(o,function(){ return true }).length)""" "013,5:0|1|3:u|u||16|,0,3"
    c "plain-array-runtime" "array-runtime-contract-getter-read-once" """var reads=0,calls=0; var o={length:1}; Object.defineProperty(o,'0',{get:function(){ reads++; return undefined }}); var a=Array.prototype.map.call(o,function(v){ calls++; return v===undefined?'u':'bad' }); log(reads+':'+calls+':'+a[0]); var p={}; Object.defineProperty(p,'0',{get:function(){ reads++; return this.marker }}); var child=Object.create(p); child.length=1; child.marker=9; var b=Array.prototype.slice.call(child); log(reads+':'+b[0])""" "1:1:u,2:9"
    c "plain-array-runtime" "array-runtime-contract-inherited-array-element" """var a=new Array(3),reads=0,receiver=false,prior=Object.getOwnPropertyDescriptor(Array.prototype,'1'),priorLength=Object.getOwnPropertyDescriptor(Array.prototype,'length'); Object.defineProperty(Array.prototype,'1',{configurable:true,get:function(){ reads++; receiver=this===a; return undefined }}); var b,clean; try{ b=a.map(function(v,i){ return v===undefined?i+10:99 }) }finally{ var removed=Reflect.deleteProperty(Array.prototype,'1'); clean=removed&&!Object.prototype.hasOwnProperty.call(Array.prototype,'1')&&Object.getOwnPropertyDescriptor(Array.prototype,'1')===undefined; if(prior) Object.defineProperty(Array.prototype,'1',prior); if(priorLength) Object.defineProperty(Array.prototype,'length',priorLength); else Reflect.deleteProperty(Array.prototype,'length'); if(!clean) throw 'array prototype cleanup failed' } log(reads+':'+receiver+':'+b.length+':'+Object.keys(b).join('|')+':'+b[1])""" "1:true:3:1:11"
    c "plain-array-runtime" "array-runtime-contract-reflect-delete-own" """var calls=0,p={},o=Object.create(p); Object.defineProperty(p,'1',{configurable:true,get:function(){calls++;return 4},set:function(v){calls++}}); log(Reflect.deleteProperty(o,'1')+':'+Object.prototype.hasOwnProperty.call(p,'1')+':'+calls); Object.defineProperty(o,'1',{configurable:true,get:function(){calls++;return 5},set:function(v){calls++}}); log(Reflect.deleteProperty(o,1)+':'+Object.prototype.hasOwnProperty.call(o,'1')+':'+(Object.getOwnPropertyDescriptor(o,'1')===undefined)+':'+calls); Object.defineProperty(o,'2',{configurable:false,get:function(){calls++;return 6}}); log(Reflect.deleteProperty(o,'2')+':'+Object.prototype.hasOwnProperty.call(o,'2')+':'+calls); var a=[1,undefined,3]; log(Reflect.deleteProperty(a,1)+':'+a.length+':'+(1 in a)+':'+Reflect.deleteProperty(a,1))""" "true:true:0,true:false:true:0,false:true:0,true:3:false:true"
    c "plain-array-runtime" "array-runtime-contract-length-coercion" """var map=Array.prototype.map; log(map.call({0:7,length:'1'},function(v){ return v*2 }).join('|')); var calls=0; var o={0:5,1:6,get length(){ calls++; return {valueOf:function(){ calls++; return '1.9' }} }}; log(map.call(o,function(v){ return v+1 }).join('|')+':'+calls); log(map.call({0:7,length:true},function(v){ return v }).join('|')); var lengths=[NaN,-Infinity,-1,'bad',null]; var out=[]; for(var i=0;i<lengths.length;i++) out.push(map.call({length:lengths[i]},function(){ return 9 }).length); log(out.join('|'))""" "14,6:2,7,0|0|0|0|0"
    c "plain-array-runtime" "array-runtime-contract-index-coercion" """var a=[10,20,30]; log(a.slice('1').join('|')); log(a.slice({valueOf:function(){ return -2.9 }},Infinity).join('|')); log(a.slice(-Infinity,'2').join('|')); log(a.slice(NaN).join('|')); log(a.slice(1e100).length+':'+a.slice(-1e100).length); log(a.indexOf(20,'1')+':'+a.includes(10,Infinity)+':'+a.includes(10,-Infinity)); log(a.slice(true,null).length); var b=[1,2,3]; log(b.splice('1','1').join('|')+':'+b.join('|')); log([1,[2]].flat('1').join('|'))""" "20|30,20|30,10|20,10|20|30,0:3,1:false:true,0,2:1|3,1|2"
    c "plain-array-runtime" "array-runtime-contract-length-safe-integer-clamp" """var o={length:Infinity,'9007199254740990':'last'}; var a=Array.prototype.slice.call(o,-1); log(a.length+':'+a[0]); log(Array.prototype.slice.call(o,Infinity).length); o.length=1e100; log(Array.prototype.slice.call(o,-1)[0]); o.length=-Infinity; log(Array.prototype.slice.call(o).length)""" "1:last,0,last,0"
    c "plain-array-runtime" "array-runtime-contract-from-mapper-validation" """var bad=[123,null,{},'x']; var out=[]; for(var i=0;i<bad.length;i++){ var n=0; try{ Array.from([1],bad[i]) }catch(e){ if(e instanceof TypeError) n++ } try{ Array.from([],bad[i]) }catch(e){ if(e instanceof TypeError) n++ } out.push(n) } log(out.join('|')); var reads=0; var o={get length(){ reads++; return 1 }}; try{ Array.from(o,123) }catch(e){ log(e instanceof TypeError) } log(reads); log(Array.from([1,2],undefined).join('|')); log(Array.from([1,2],function(v,i){ return v*this.factor+i },{factor:3}).join('|'))""" "2|2|2|2,true,0,1|2,3|7"
    c "plain-array-runtime" "array-runtime-contract-borrowed-string-methods" """log(Array.prototype.map.call('ab',function(v,i){ return v+i }).join('|')); log(Array.prototype.slice.call('ab','1').join('|')); log(Array.prototype.indexOf.call('ab','b')); log(Array.prototype.filter.call('',function(){ return true }).length); try{ Array.prototype.map.call('',null); log(false) }catch(e){ log(e instanceof TypeError) }""" "a0|b1,b,1,0,true"
    c "plain-array-runtime" "array-runtime-contract-sparse-null-prototype" """var a=new Array(3); a[1]=undefined; Object.setPrototypeOf(a,null); var calls=0; var b=Array.prototype.map.call(a,function(v,i){ calls++; return v===undefined?i:99 }); log(calls+':'+b.length+':'+Object.keys(b).join('|')+':'+b[1]); log(Array.prototype.indexOf.call(a,undefined)); var c=Array.prototype.slice.call(a); log(c.length+':'+Object.keys(c).join('|'))""" "1:3:1:1,1,3:1"

    // ---- plain-keys (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-keys" "keys-literal-int-then-string" """var o={b:1,2:1,a:1,1:1}; log(Object.keys(o).join('|'))""" "1|2|b|a"
    c "plain-keys" "keys-assigned-order" """var o={}; o.z=1; o.a=2; o[5]=3; o.m=4; o[1]=5; log(Object.keys(o).join('|'))""" "1|5|z|a|m"
    c "plain-keys" "keys-twelve-computed" """var o={}; for(var i=0;i<12;i++){ o['p'+i+'_x']=i } var ks=Object.keys(o); log(ks.join('|')); log(ks[11])""" "p0_x|p1_x|p2_x|p3_x|p4_x|p5_x|p6_x|p7_x|p8_x|p9_x|p10_x|p11_x,p11_x"
    c "plain-keys" "keys-forty-computed" """var o={}; for(var i=0;i<40;i++){ o['k'+i]=i } log(Object.keys(o).join(''))""" "k0k1k2k3k4k5k6k7k8k9k10k11k12k13k14k15k16k17k18k19k20k21k22k23k24k25k26k27k28k29k30k31k32k33k34k35k36k37k38k39"
    c "plain-keys" "keys-twenty-literal" """var o={a:1,b:2,c:3,d:4,e:5,f:6,g:7,h:8,i:9,j:10,k:11,l:12,m:13,n:14,o:15,p:16,q:17,r:18,s:19,t:20}; log(Object.keys(o).join(''))""" "abcdefghijklmnopqrst"
    // baseline: got 'a|b|c,a|c', expected 'b|c|a,c|a'
    x "plain-keys" "keys-delete-readd" """var o={a:1,b:2,c:3}; delete o.a; o.a=9; log(Object.keys(o).join('|')); delete o.b; log(Object.keys(o).join('|'))""" "b|c|a,c|a"
    c "plain-keys" "keys-undefined-valued" """var o={a:undefined,b:1}; o.c=undefined; log(Object.keys(o).join('|')); log('a' in o); log(o.hasOwnProperty('c'))""" "a|b|c,true,true"
    c "plain-keys" "for-in-order-own-then-proto" """var p={z:1,1:1,y:1}; var o=Object.create(p); o.b=1; o[3]=1; o.a=1; o[0]=1; var s=[]; for(var k in o) s.push(k); log(s.join('|'))""" "0|3|b|a|1|z|y"
    c "plain-keys" "for-in-shadowed-and-nonenumerable" """var p={a:1,b:2}; var o=Object.create(p); Object.defineProperty(o,'a',{value:1,enumerable:false}); o.c=3; var s=[]; for(var k in o) s.push(k); log(s.join('|'))""" "c|b"
    c "plain-keys" "json-stringify-order" """var o={b:1,10:'x',a:{d:1,2:2,c:3},1:'y'}; log(JSON.stringify(o))""" "{\"1\":\"y\",\"10\":\"x\",\"b\":1,\"a\":{\"2\":2,\"d\":1,\"c\":3}}"
    c "plain-keys" "entries-values-order" """var o={y:1,2:'two',x:3,1:'one'}; log(Object.entries(o).join(';')); log(Object.values(o).join(';'))""" "1,one;2,two;y,1;x,3,one;two;1;3"
    c "plain-keys" "assign-order" """var t=Object.assign({q:0},{b:1,3:3,a:2},{1:1,c:3}); log(Object.keys(t).join('|'))""" "1|3|q|b|a|c"
    c "plain-keys" "spread-order-overrides" """var a={x:1,y:2,3:3}; var b={...a,x:9,1:1,z:0,...{y:5,w:1}}; log(Object.keys(b).join('|')); log(JSON.stringify(b))""" "1|3|x|y|z|w,{\"1\":1,\"3\":3,\"x\":9,\"y\":5,\"z\":0,\"w\":1}"
    c "plain-keys" "rest-order" """var {b,...r}={c:1,b:2,2:2,a:3,1:1}; log(Object.keys(r).join('|'))""" "1|2|c|a"
    c "plain-keys" "own-property-names-order" """var o={b:1,2:2}; Object.defineProperty(o,'h',{value:1,enumerable:false}); o.a=1; o[1]=1; log(Object.getOwnPropertyNames(o).join('|'))""" "1|2|b|h|a"
    c "plain-keys" "symbols-last-and-separate" """var s1=Symbol('s1'), s2=Symbol('s2'); var o={[s1]:1,b:2,[s2]:3,1:1,a:4}; log(Object.keys(o).join('|')); log(Object.getOwnPropertySymbols(o).length); log(Object.getOwnPropertySymbols(o)[0]===s1); log(Object.getOwnPropertySymbols(o)[1]===s2); log(JSON.stringify(o))""" "1|b|a,2,true,true,{\"1\":1,\"b\":2,\"a\":4}"
    c "plain-keys" "integer-like-key-forms" """var o={}; o['01']=1; o['1']=2; o['-1']=3; o['1.5']=4; o['4294967295']=5; o['4294967294']=6; o[0]=7; log(Object.keys(o).join('|'))""" "0|1|4294967294|01|-1|1.5|4294967295"
    c "plain-keys" "class-instance-field-order" """class A{ constructor(){ this.z=1; this.a=2 } } class B extends A{ constructor(){ super(); this.m=3; this[0]=4 } } log(Object.keys(new B()).join('|'))""" "0|z|a|m"
    // baseline: got '0|1|2|3|foo|bar,0|1|2|3|length|foo|bar,0,x;1,y;2,;3,z;foo,1;bar,2', expected '0|1|3|foo|bar,0|1|3|length|foo|bar,0,x;1,y;3,z;foo,1;bar,2'
    c "plain-keys" "keys-of-array-with-props" """var a=['x','y',,'z']; a.foo=1; a.bar=2; log(Object.keys(a).join('|')); log(Object.getOwnPropertyNames(a).join('|')); log(Object.entries(a).join(';'))""" "0|1|3|foo|bar,0|1|3|length|foo|bar,0,x;1,y;3,z;foo,1;bar,2"
    c "plain-keys" "for-in-array-with-props" """var a=['x','y']; a.foo=1; var s=[]; for(var k in a) s.push(k); log(s.join('|'))""" "0|1|foo"
    c "plain-keys" "array-expando-survives-growth" """var a=['x','y']; a.foo=1; a[3]='z'; a.push('w'); log(a.foo+':'+a.length); log(Object.keys(a).join('|'))""" "1:5,0|1|3|4|foo"
    // baseline: got '3,1|b|h,false', expected '4,1|b|h,true'
    c "plain-keys" "reflect-ownkeys-strings-then-symbols" """var s1=Symbol('s1'); var o={[s1]:1,b:2,1:1}; Object.defineProperty(o,'h',{value:1}); var k=Reflect.ownKeys(o); log(k.length); log(k.slice(0,3).join('|')); log(k[3]===s1)""" "4,1|b|h,true"
    c "plain-keys" "keys-of-string-and-function" """log(Object.keys('ab').join('|')); function f(){} f.b=1; f.a=2; log(Object.keys(f).join('|'))""" "0|1,b|a"
    c "plain-keys" "keys-many-objects-same-shape" """function mk(i){ var o={}; o.b=i; o.a=i; o[i]=i; return o } var r=[]; for(var i=0;i<3;i++) r.push(Object.keys(mk(i)).join('')); log(r.join('|'))""" "0ba|1ba|2ba"
    c "plain-keys" "define-property-order" """var o={}; Object.defineProperty(o,'b',{value:1,enumerable:true}); Object.defineProperty(o,'a',{get(){return 1},enumerable:true}); o.c=1; log(Object.keys(o).join('|'))""" "b|a|c"
    // baseline: got 'a|b|c', expected 'a|c'
    x "plain-keys" "for-in-mutation-during" """var o={a:1,b:2,c:3}; var s=[]; for(var k in o){ s.push(k); delete o.b; o.d=4 } log(s.join('|'))""" "a|c"
    c "plain-keys" "keys-literal-duplicate-and-computed" """var k='b'; var o={a:1,[k]:2,a:3,c:4,[k]:5}; log(Object.keys(o).join('|')+':'+o.a+o.b)""" "a|b|c:35"
    c "plain-keys" "named-and-computed-interleaved" """var o={a:1}; var k='x'; o[k+1]=2; o.b=3; o[k+2]=4; o.c=5; log(Object.keys(o).join('|')); log(JSON.stringify(o))""" "a|x1|b|x2|c,{\"a\":1,\"x1\":2,\"b\":3,\"x2\":4,\"c\":5}"
    c "plain-keys" "computed-delete-readd-moves-to-end" """var o={}; var ks=['p','q','r']; for(var i=0;i<3;i++) o[ks[i]+'_']=i; delete o[ks[0]+'_']; o[ks[0]+'_']=9; log(Object.keys(o).join('|')); log(JSON.stringify(o))""" "q_|r_|p_,{\"q_\":1,\"r_\":2,\"p_\":9}"
    c "plain-keys" "many-computed-with-deletes" """var o={}; for(var i=0;i<200;i++){ o['k'+i]=i } for(var i=0;i<200;i+=3){ delete o['k'+i] } o['k0']=0; var ks=Object.keys(o); log(ks.length+':'+ks[0]+':'+ks[1]+':'+ks[ks.length-1])""" "134:k1:k2:k0"
    c "plain-keys" "integer-keys-sorted-numerically" """var o={}; [10,9,100,1,0,33,2].forEach(function(n){ o[n]=n; o['s'+n]=n }); log(Object.keys(o).join('|'))""" "0|1|2|9|10|33|100|s10|s9|s100|s1|s0|s33|s2"
    c "plain-keys" "object-values-entries-run-getters" """var n=0; var o={get a(){ n++; return 'A' }, b:2}; log(Object.values(o).join('|')); log(Object.entries(o).join(';')); log(n); log(JSON.stringify(Object.assign({},o)))""" "A|2,a,A;b,2,2,{\"a\":\"A\",\"b\":2}"
    c "plain-keys" "for-in-prototype-methods-enumerable" """function F(){ this.a=1; this.b=2 } F.prototype.m=function(){}; F.prototype.b=0; F.prototype.z=1; var t=[]; for(var k in new F()) t.push(k); log(t.join('|'))""" "a|b|m|z"
    c "plain-keys" "descriptor-object-key-order" """var o={a:1,get b(){return 1}}; log(Object.keys(Object.getOwnPropertyDescriptor(o,'a')).join('|')); log(Object.keys(Object.getOwnPropertyDescriptor(o,'b')).join('|'))""" "value|writable|enumerable|configurable,get|set|enumerable|configurable"
    c "plain-keys" "spread-array-and-string-into-object" """var o={...['a','b'],...'xyz',k:1}; log(JSON.stringify(o)); log(JSON.stringify(Object.assign({},'hi',[7])))""" "{\"0\":\"x\",\"1\":\"y\",\"2\":\"z\",\"k\":1},{\"0\":7,\"1\":\"i\"}"
    c "plain-keys" "json-stringify-array-of-objects-order" """var a=[{b:1,a:2},{2:1,1:2,x:{z:1,y:2}}]; log(JSON.stringify(a))""" "[{\"b\":1,\"a\":2},{\"1\":2,\"2\":1,\"x\":{\"z\":1,\"y\":2}}]"

    // ---- plain-accessor (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-accessor" "static-getter-setter" """class S{ static get v(){ return S._v||'init' } static set v(x){ S._v='set:'+x } } log(S.v); S.v=3; log(S.v); log(typeof Object.getOwnPropertyDescriptor(S,'v').get)""" "init,set:3,function"
    c "plain-accessor" "static-getter-inherited" """class A{ static get who(){ return 'A:'+this.name } } class B extends A{} log(A.who); log(B.who)""" "A:A,A:B"
    c "plain-accessor" "instance-getter-setter-class" """class P{ constructor(){ this._x=1 } get x(){ return this._x*2 } set x(v){ this._x=v } } var p=new P(); log(p.x); p.x=5; log(p.x); log(p['x']); var k='x'; log(p[k]); p[k]=7; log(p._x)""" "2,10,10,10,7"
    c "plain-accessor" "getter-on-prototype-chain" """class A{ get g(){ return 'g'+this.n } } class B extends A{ constructor(){ super(); this.n=1 } } var b=new B(); log(b.g); log(Object.getPrototypeOf(b).g); log('g' in b); log(b.hasOwnProperty('g'))""" "g1,gundefined,true,false"
    c "plain-accessor" "define-property-getter" """var o={}; var n=0; Object.defineProperty(o,'g',{get:function(){ n++; return 'got'+n }, enumerable:true, configurable:true}); log(o.g); log(o['g']); var k='g'; log(o[k]); log(n)""" "got1,got2,got3,3"
    c "plain-accessor" "define-property-setter-only" """var o={}; var seen=[]; Object.defineProperty(o,'s',{set:function(v){ seen.push(v) }}); o.s=1; o['s']=2; var k='s'; o[k]=3; log(seen.join('|')); log(o.s)""" "1|2|3,undefined"
    c "plain-accessor" "getter-in-destructuring" """var o={get a(){ return 1 }, get b(){ return {c:2} }}; var {a, b:{c}}=o; log(a+':'+c); var [x]=[o.a]; log(x); function f({a}){ return a } log(f(o))""" "1:2,1,1"
    c "plain-accessor" "getter-in-loop-ic" """class C{ constructor(i){ this.i=i } get d(){ return this.i*2 } } var s=0; for(var i=0;i<50;i++){ s+=new C(i).d } log(s); var o={get z(){ return 1 }}; var t=0; for(var i=0;i<50;i++){ t+=o.z } log(t)""" "2450,50"
    c "plain-accessor" "getter-then-shape-change" """var o={get g(){ return this.k }}; o.k=1; log(o.g); o.j=2; log(o.g); delete o.k; log(o.g)""" "1,1,undefined"
    c "plain-accessor" "setter-in-compound-assignment" """var o={_n:1, get n(){ return this._n }, set n(v){ this._n=v }}; o.n+=5; o.n++; log(o.n); o.n*=2; log(o._n)""" "7,14"
    c "plain-accessor" "getter-values-entries-assign-spread" """var n=0; var o={get a(){ n++; return 'A' }, b:2}; log(Object.values(o).join('|')); log(Object.entries(o).join(';')); log(JSON.stringify(Object.assign({},o))); log(JSON.stringify({...o})); log(JSON.stringify(o)); log(n)""" "A|2,a,A;b,2,{\"a\":\"A\",\"b\":2},{\"a\":\"A\",\"b\":2},{\"a\":\"A\",\"b\":2},5"
    c "plain-accessor" "getter-via-call-apply-and-method" """var o={get f(){ return function(){ return 'called:'+(this===o) } }}; log(o.f()); log(o['f']()); var a=[{get len(){ return 3 }}]; log(a[0].len)""" "called:true,called:true,3"
    c "plain-accessor" "getter-descriptor-shape" """var o={get a(){ return 1 }, set a(v){}, b:1}; var d=Object.getOwnPropertyDescriptor(o,'a'); log(typeof d.get+':'+typeof d.set+':'+d.enumerable+':'+d.configurable+':'+('value' in d)); class K{ get m(){ return 1 } } var e=Object.getOwnPropertyDescriptor(K.prototype,'m'); log(typeof e.get+':'+e.set+':'+e.enumerable+':'+e.configurable)""" "function:function:true:true:false,function:undefined:false:true"
    c "plain-accessor" "getter-throws-propagates" """var o={get bad(){ throw new Error('boom') }}; try{ o.bad }catch(e){ log(e.message) } try{ var {bad}=o }catch(e){ log('d:'+e.message) } try{ Object.values(o) }catch(e){ log('v:'+e.message) }""" "boom,d:boom,v:boom"
    c "plain-accessor" "in-and-hasown-with-accessors" """var o={get a(){ return undefined }}; Object.defineProperty(o,'b',{get(){ return 1 }}); log('a' in o); log('b' in o); log(o.hasOwnProperty('a')); log(Object.keys(o).join('|')); log(o.a===undefined)""" "true,true,true,a,true"
    c "plain-accessor" "static-and-instance-same-name" """class T{ static get id(){ return 's' } get id(){ return 'i' } } log(T.id+new T().id); class U extends T{ static get id(){ return super.id+'u' } get id(){ return super.id+'u' } } log(U.id+new U().id)""" "si,suiu"
    // baseline: error: Expected TComma but got TLBracket at line 2, column 25 near TLBracket
    x "plain-accessor" "computed-accessor-names" """var k='dyn'; var o={get [k](){ return 1 }, set [k+'2'](v){ this.w=v }}; log(o.dyn); o.dyn2=5; log(o.w); class Q{ get [k](){ return 'q' } static get [k](){ return 'sq' } } log(new Q().dyn+Q.dyn)""" "1,5,qsq"
    c "plain-accessor" "read-after-delete-at-warm-site" """function rd(x){ return x.k } var p={k:1,j:2}; rd(p); rd(p); delete p.k; log(rd(p)); log(rd(p)); p.k=5; log(rd(p)); var proto={k:'inh'}; var q=Object.create(proto); q.k=1; q.j=2; rd(q); rd(q); delete q.k; log(rd(q)); log(rd(q)); q.k=9; log(rd(q)); log(rd(q))""" "undefined,undefined,5,inh,inh,9,9"
    c "plain-accessor" "method-call-after-delete-at-warm-site" """function cc(x){ try{ return x.f() }catch(e){ return 'TypeError:'+(e instanceof TypeError) } } var n={f:function(){return 'f'},g:1}; cc(n); cc(n); delete n.f; log(cc(n)); log(cc(n)); n.f=function(){ return 'again' }; log(cc(n))""" "TypeError:true,TypeError:true,again"
    c "plain-accessor" "getter-after-delete-of-backing-field" """var o={get g(){ return this.k }}; o.k=1; log(o.g); o.j=2; log(o.g); delete o.k; log(o.g); o.k=3; log(o.g)""" "1,1,undefined,3"
    // baseline: got 'B,true,false,undefined,true', expected 'B,true,false,TypeError:true,true'
    c "plain-accessor" "static-method-this-and-inheritance" """class A{ static make(){ return new this() } static who(){ return this.name } who(){ return 'i' } } class B extends A{} log(B.who()); log(B.make() instanceof B); log(A.make() instanceof B); var f=A.who; try{ log(f()) }catch(e){ log('TypeError:'+(e instanceof TypeError)) } log(Object.getPrototypeOf(B)===A)""" "B,true,false,TypeError:true,true"
    c "plain-accessor" "static-member-reassigned" """class C{ static m(){ return 1 } } var old=C.m; C.m=function(){ return 2 }; log(C.m()+':'+old()); var D=C; log(D.m()); class E{ static m(){ return 'E' } } var shadow=function(E){ return E.m() }; log(shadow({m:function(){ return 'arg' }}))""" "2:1,2,arg"

    // ---- plain-enumerable (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-enumerable" "for-in-over-array-no-inherited-keys" """var s=[]; for(var k in [7,8]) s.push(k); for(var k in 'ab') s.push(k); for(var k in {}) s.push('obj:'+k); for(var k in function(){}) s.push('fn:'+k); log(s.join('|'))""" "0|1|0|1"
    c "plain-enumerable" "builtin-prototype-methods-not-enumerable" """var names=['Object','Function','Array','String','Number','Boolean','RegExp','Date','Promise','Map','Set']; var bad=[]; names.forEach(function(n){ var p=globalThis[n].prototype; for(var k in p){ bad.push(n+'.prototype.'+k) } Object.keys(p).forEach(function(k){ bad.push(n+'#'+k) }) }); log(bad.length+':'+bad.join(' '))""" "0:"
    c "plain-enumerable" "builtin-constructor-statics-not-enumerable" """var names=['Object','Array','String','Number','Symbol','Promise','Math','JSON','Reflect']; var bad=[]; names.forEach(function(n){ Object.keys(globalThis[n]).forEach(function(k){ bad.push(n+'.'+k) }) }); log(bad.length+':'+bad.join(' '))""" "0:"
    c "plain-enumerable" "builtin-constant-attributes" """var d=Object.getOwnPropertyDescriptor(Number,'MAX_SAFE_INTEGER'); log([d.writable,d.enumerable,d.configurable].join()); var e=Object.getOwnPropertyDescriptor(Math,'PI'); log([e.writable,e.enumerable,e.configurable].join()); var f=Object.getOwnPropertyDescriptor(Array.prototype,'constructor'); log([f.writable,f.enumerable,f.configurable].join()); var g=Object.getOwnPropertyDescriptor(Symbol,'iterator'); log([g.writable,g.enumerable,g.configurable].join())""" "false,false,false,false,false,false,true,false,true,false,false,false"
    c "plain-enumerable" "math-constant-not-writable" """var before=Math.PI; Math.PI=3; Number.MAX_VALUE=1; log(Math.PI===before); log(Number.MAX_VALUE>1e300); log(Object.keys(Math).length)""" "true,true,0"
    c "plain-enumerable" "regexp-prototype-accessors" """var d=Object.getOwnPropertyDescriptor(RegExp.prototype,'source'); log(typeof d.get+':'+d.enumerable+':'+d.configurable); var r=/a+b/gi; log(r.source+':'+r.flags); log(Object.keys(r).length); var s=[]; for(var k in r) s.push(k); log(s.length)""" "function:false:true,a+b:gi,0,0"
    c "plain-enumerable" "class-members-not-enumerable" """class A{ constructor(){ this.x=1 } m(){} get g(){ return 1 } set g(v){} static s(){} static get t(){ return 1 } ['c'+1](){} } var s=[]; for(var k in new A()) s.push(k); log(s.join('|')); log(Object.keys(A.prototype).length+':'+Object.keys(A).length); var d=Object.getOwnPropertyDescriptor(A.prototype,'m'); log([d.writable,d.enumerable,d.configurable].join()); log(Object.getOwnPropertyNames(A.prototype).sort().join('|'))""" "x,0:0,true,false,true,c1|constructor|g|m"
    c "plain-enumerable" "function-own-keys" """function f(a,b){} f.x=1; log(Object.keys(f).join('|')); f.prototype.y=2; log(Object.keys(f).join('|')); log(Object.keys(f.prototype).join('|')); var s=[]; for(var k in new f()) s.push(k); log(s.join('|')); log(Object.keys(()=>1).length)""" "x,x,y,y,0"
    // baseline: error: Uncaught JavaScript exception in builtin-access len=520: 0xB0 detail=value=[object Object] name=TypeError message=Cannot read properties of ...
    c "plain-enumerable" "property-is-enumerable" """var o={a:1}; Object.defineProperty(o,'h',{value:1}); log(o.propertyIsEnumerable('a')+':'+o.propertyIsEnumerable('h')+':'+o.propertyIsEnumerable('zz')); log([1].propertyIsEnumerable(0)+':'+[1].propertyIsEnumerable('length')); log(Array.prototype.propertyIsEnumerable('push'))""" "true:false:false,true:false,false"
    // baseline: got '3,3,true:true,{"name":"Error","message":"boom","stack":"Error: boom"}', expected '0,0,true:false,{}'
    c "plain-enumerable" "error-instance-keys" """var e=new Error('boom'); log(Object.keys(e).length); var s=[]; for(var k in e) s.push(k); log(s.length); log(e.hasOwnProperty('message')+':'+e.hasOwnProperty('name')); log(JSON.stringify(e))""" "0,0,true:false,{}"
    c "plain-enumerable" "map-and-set-instance-keys" """var m=new Map([[1,2]]); var t=new Set([1]); log(Object.keys(m).length+':'+Object.keys(t).length); log(m.hasOwnProperty('size')); log(JSON.stringify(m)+JSON.stringify(t)); log(m.size+':'+t.size)""" "0:0,false,{}{},1:1"
    // baseline: got '4,4', expected '0,0'
    x "plain-enumerable" "generator-prototype-keys" """function* g(){} var p=Object.getPrototypeOf(g).prototype; log(Object.keys(p).length); var s=[]; for(var k in g()) s.push(k); log(s.length)""" "0,0"
    c "plain-enumerable" "define-property-defaults-false" """var o={}; Object.defineProperty(o,'a',{value:1}); var d=Object.getOwnPropertyDescriptor(o,'a'); log([d.writable,d.enumerable,d.configurable].join()); o.a=2; log(o.a); log(delete o.a); log(Object.keys(o).length); Object.defineProperty(o,'b',{get(){ return 1 }}); var e=Object.getOwnPropertyDescriptor(o,'b'); log([e.enumerable,e.configurable,typeof e.set].join())""" "false,false,false,1,false,0,false,false,undefined"
    // baseline: got '0|1,,', expected '0|1,0|1,0|1'
    x "plain-enumerable" "arguments-and-string-object-keys" """function f(){ return Object.keys(arguments).join('|') } log(f('a','b')); log(Object.keys(new String('ab')).join('|')); var s=[]; for(var k in new String('xy')) s.push(k); log(s.join('|'))""" "0|1,0|1,0|1"

    // ---- plain-coercion (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-coercion" "array-to-string-concat" """log([1,2]+''); log('a'+[3,[4,5]]); log([]+'|'); log([null,undefined,1]+''); log(String([1,[2,3]])); log(`${[1,2]}`)""" "1,2,a3,4,5,|,,,1,1,2,3,1,2"
    c "plain-coercion" "array-with-custom-join-and-tostring" """var a=[1,2]; a.join=function(){ return 'J' }; log(a+''); var b=[1,2]; b.toString=function(){ return 'T' }; log(b+''); log(String(b)); log(`${b}`); var c=[5]; log(c*2); log([]+[]); log([1]==1); log([1,2]=='1,2')""" "J,T,T,T,10,,true,true"
    c "plain-coercion" "object-valueof-in-arithmetic" """var o={valueOf(){ return 7 }}; log(o+1); log(o*2); log(o-1); log(o/7); log(-o); log(+o); log(o>6); log(o<=7); log(o==7); log(o+'s'); log(`${o}`); log(String(o))""" "8,14,6,1,-7,7,true,true,true,7s,[object Object],[object Object]"
    c "plain-coercion" "object-tostring-in-string-contexts" """var o={toString(){ return 'TS' }}; log(o+''); log(`${o}`); log(String(o)); log('x'.concat(o)); log([o,o].join('-')); log(o+1); log(o=='TS'); log('ab'.indexOf({toString(){ return 'b' }})); log(Number({toString(){ return '42' }}))""" "TS,TS,TS,xTS,TS-TS,TS1,true,1,42"
    c "plain-coercion" "valueof-preferred-over-tostring-for-number" """var o={valueOf(){ return 3 }, toString(){ return 'str' }}; log(o+1); log(o+''); log(`${o}`); log(String(o)); log(o*1); log(Number(o)); log(o<4); log([o]+'')""" "4,3,str,str,3,3,true,str"
    c "plain-coercion" "symbol-toprimitive-hints" """var seen=[]; var o={[Symbol.toPrimitive](h){ seen.push(h); return h==='number'?5:h==='string'?'S':'D' }}; log(o+1); log(o*2); log(`${o}`); log(String(o)); log(o+''); log(o==5); log(o<6); log(Number(o)); log(seen.join('|'))""" "D1,10,S,S,D,false,true,5,default|number|string|string|default|default|number|number"
    c "plain-coercion" "valueof-returning-object-falls-back" """var o={valueOf(){ return {} }, toString(){ return '9' }}; log(o*2); log(o+1); var p={valueOf(){ return {} }, toString(){ return {} }}; try{ p+1; log('no') }catch(e){ log(e instanceof TypeError) } try{ String(p); log('no') }catch(e){ log(e instanceof TypeError) }""" "18,91,true,true"
    // Was an expected failure (`Math.min()` / `Math.max()` gave 0): the Math closures captured
    // the raw int64 bits of the infinities, and an environment slot holds a 32-bit JS value.
    // The QuoteLang raw-capture rule rejected those captures; the constants are functions now.
    c "plain-coercion" "math-functions-coerce-objects" """var a={valueOf(){ return 1 }}, b={valueOf(){ return 5 }}; log(Math.max(a,b)); log(Math.min(a,b)); log(Math.abs({valueOf(){ return -3 }})); log(Math.floor({valueOf(){ return 2.7 }})); log(Math.pow(b,2)); log(Math.max('3',[4],true)); log(Math.min()); log(Math.max()); log(Math.round('2.5')); log(Math.sqrt([16]))""" "5,1,3,2,25,4,Infinity,-Infinity,3,4"
    c "plain-coercion" "relational-and-equality-with-objects" """var d={valueOf(){ return 2 }}; log(d<3); log(3>d); log(d>=2); log(d==2); log(d!=2); log(d===2); log([2]>1); log('b'>{toString(){ return 'a' }}); log(null==0); log(undefined==null); log('1'==1); log(true==1); log([0]==false); log(({})=='[object Object]')""" "true,true,true,true,false,false,true,true,false,true,true,true,true,true"
    c "plain-coercion" "string-methods-coerce-arguments" """var o={toString(){ return 'b' }}; log('abc'.indexOf(o)); log('abc'.includes(o)); log('abc'.startsWith({toString(){ return 'a' }})); log('a-b'.split({toString(){ return '-' }}).length); log('abc'.replace(o,'X')); log('x'.concat(1,null,undefined,[2,3],o)); log('abc'.charAt({valueOf(){ return 1 }})); log('abc'.slice('1')); log('5'.padStart({valueOf(){ return 3 }},o)); log('ab'.repeat('2'))""" "1,true,true,2,aXc,x1nullundefined2,3b,b,bc,bb5,abab"
    c "plain-coercion" "number-and-parse-coerce" """log(Number([5])); log(Number([])); log(Number([1,2])); log(Number({})); log(Number(null)); log(Number(undefined)); log(Number('  12  ')); log(Number('0x10')); log(Number(true)); log(parseInt({toString(){ return '42px' }})); log(parseFloat([3.5])); log(isNaN({valueOf(){ return NaN }})); log(Number(new Date(5)))""" "5,0,NaN,NaN,0,NaN,12,16,1,42,3.5,true,5"
    c "plain-coercion" "date-prefers-string-in-addition" """var d=new Date(0); log(typeof (d+1)); log(typeof (d-1)); log(d-0); log(typeof `${d}`); log(d==d.toString()); log(+d)""" "string,number,0,string,true,0"
    // baseline: got 'null|undefined|true|1.5|1,2|[object Object],||||[object Object],nullundefined,-1--2,@@s1049512', expected 'null|undefined|true|1.5|1,2|[object Object],||||[object Object],nullundefined,-1--2,Symbol(d)'
    c "plain-coercion" "template-and-join-with-null-undefined" """log(`${null}|${undefined}|${true}|${1.50}|${[1,[2]]}|${{}}`); log([null,undefined,[],[[]],{}].join('|')); log(String(null)+String(undefined)); log([,1,,2].join('-')); log(String(Symbol('d')))""" "null|undefined|true|1.5|1,2|[object Object],||||[object Object],nullundefined,-1--2,Symbol(d)"
    c "plain-coercion" "increment-and-compound-on-objects" """var o={valueOf(){ return 4 }}; var x=o; x++; log(x); var y=o; y+=1; log(y); var z=o; z*=2; log(z); var s={toString(){ return 'q' }}; var t=s; t+='!'; log(t); var u='5'; u++; log(u); var w=[2]; w-=1; log(w)""" "5,5,8,q!,6,1"
    c "plain-coercion" "array-index-and-property-key-coercion" """var o={}; var k={toString(){ return 'key' }}; o[k]=1; log(Object.keys(o).join()); log(o['key']); var a=[10,20,30]; log(a['1']); log(a[{toString(){ return '2' }}]); log(a[[0]]); var m={}; m[[1,2]]=3; log(Object.keys(m).join('|')); m[null]=1; m[undefined]=2; m[1.5]=3; m[true]=4; log(Object.keys(m).join('|'))""" "key,1,20,30,10,1,2,1,2|null|undefined|1.5|true"
    c "plain-coercion" "unary-minus-negative-zero" """var z = 0; var one = 1; var d = 0.0 * 1; var s = '0'; var nd = 2.5; log(Object.is(-0, 0)); log(Object.is(-z, 0)); log(1/-z); log(1/-(0)); log(1/-d); log(1/-s); log(Object.is(-(z), -0)); log(-one); log(-nd); log(-(-z) === 0 && 1/-(-z)); log(-'abc'); log(-(-268435456)); log(-268435456 - 1); var m = -268435456; log(-m); log(1/(z * -1)); log(1/(-z * 1)); var o = {}; o[-z] = 'a'; log(Object.keys(o).join('|')); var acc = []; for (var i = -2; i <= 2; i++) acc.push(1/(-i)); log(acc.join('|')); var a1 = 3, b1 = 0; log((a1 - -b1) + ':' + (1/(a1 * -b1)) + ':' + [-a1, -b1].map(function(v){ return 1/v }).join('|')); var sum = 0; for (var j = 0; j < 1000; j++) sum += -j; log(sum + ':' + (-sum) + ':' + Object.is(-(sum * 0), -0));""" "false,false,-Infinity,-Infinity,-Infinity,-Infinity,true,-1,-2.5,Infinity,NaN,268435456,-268435457,268435456,-Infinity,-Infinity,0,0.5|1|-Infinity|-1|-0.5,3:-Infinity:-0.3333333333333333|-Infinity,-499500:499500:false"
    c "plain-coercion" "negative-zero-in-operators-collections-and-builtins" """var m = new Map([[-0, 'a']]); log(m.get(0) + ':' + m.has(-0) + ':' + Object.is([...m.keys()][0], 0)); var s = new Set([-0]); log(s.has(0) + ':' + s.size); s.add(0); log(s.size); log([0].includes(-0) + ':' + [-0].indexOf(0) + ':' + [NaN].includes(NaN) + ':' + (-0 === 0) + ':' + (-0 == 0) + ':' + (0 < -0)); var arr = ['x', 'y']; log(arr[-0] + ':' + arr[-(0)]); var o = {}; o[-0] = 1; log(Object.keys(o).join()); switch (-0) { case 0: log('case0'); break; default: log('def') } log(String(-0) + ':' + (-0).toString() + ':' + JSON.stringify(-0) + ':' + JSON.stringify([-0]) + ':' + `${-0}` + ':' + (-0 + '') + ':' + Math.sign(-0) + ':' + (1 / Math.round(-0.4))); log(Object.is(-1.5, -1.5) + ':' + Object.is(-1.5 * 1, -3 / 2) + ':' + Object.is(0 * -1, -0) + ':' + Object.is(-4 % 2, -0) + ':' + Object.is(0 / -5, -0) + ':' + Object.is(4 % 2, 0) + ':' + (-4 % 3) + ':' + (7 % -2) + ':' + (0 / 5) + ':' + Object.is(0 / 5, 0)); var t = 0; for (var i = 0; i < 10; i++) t += (i % 2) * -1 + (i * 0); log(t + ':' + (-0 | 0) + ':' + (~~-0) + ':' + Object.is(-0 + 0, 0) + ':' + Object.is(-0 - 0, -0) + ':' + Object.is(-0 * 1, -0) + ':' + (-0).toFixed(1)); log([-0.4,-0.5,-0.7,-0.2,0.4,0.5,0.7,-1.5,-2.5,2.5].map(function(x){ return Object.is(Math.round(x),-0)?'-0':Math.round(x) }).join('|'))""" "a:true:true,true:1,1,true:0:true:true:true:false,x:x,0,case0,0:0:0:[0]:0:0:0:-Infinity,true:true:true:true:true:true:-1:1:0:true,-5:0:0:true:true:true:0.0,-0|-0|-1|-0|0|1|1|-1|-2|3"
    c "plain-coercion" "unary-minus-converts-objects" """var n=0; var o={valueOf(){ n++; return 3 }}; log(-o); var p={valueOf(){ return 0 }}; log(1/-p); log(1/-{toString(){ return '0' }}); log(-[5]); log(1/-[]); log(n)""" "-3,-Infinity,-Infinity,-5,-Infinity,1"
    c "plain-coercion" "object-keys-go-through-to-property-key" """var o = {}; var a = [1,'b',true]; o[a] = 5; log(Object.keys(o).join('|')); log(o['1,b,true']); log(o[[1,'b',true]]); log(Object.keys({[[1,'b',true]]: 1}).join('|')); var k = {toString(){ return 'kk' }}; o[k] = 7; log(o.kk); log(k in o); log(o[k]); var sym = Symbol('q'); var ks = {[Symbol.toPrimitive](){ return sym }}; o[ks] = 9; log(o[sym]); log(Object.keys(o).join('|')); class C { [a]() { return "m" } static [k]() { return 3 } } log(new C()["1,b,true"]()); log(C.kk()); var p = {}; p[{}] = 1; log(Object.keys(p).join('|')); p[function f(){}] = 2; log(Object.keys(p).length); var order = []; var q = {}; q[{toString(){ order.push('k'); return 'z' }}] = (order.push('v'), 1); log(order.join('')); var arr = [10,20,30]; log(arr[{valueOf(){return 9}, toString(){return '1'}}]); log(arr[[2]]); var r = {x: 1}; log(r[['x']]); r[['x']] += 4; log(r.x);""" "1,b,true,5,5,1,b,true,7,true,7,9,1,b,true|kk,m,3,[object Object],2,vk,20,30,1,5"
    c "plain-coercion" "delete-with-object-key" """var o = {kk: 1}; var k = {toString(){ return 'kk' }}; log(delete o[k]); log('kk' in o); var a = [1, 2]; o[a] = 3; log(Object.keys(o).join('|')); delete o[[1, 2]]; log(Object.keys(o).length)""" "true,false,1,2,0"
    c "plain-coercion" "define-property-with-object-keys" """var o = {}; Object.defineProperty(o, [7, 'x'], {value: 1, enumerable: true}); log(Object.keys(o).join('|')); Object.defineProperty(o, {toString(){ return 'g' }}, {get: function(){ return 'got' }}); log(o.g + ':' + Object.keys(o).length)""" "7,x,got:1"
    c "plain-coercion" "boolean-contexts-do-not-call-valueof" """var n=0; var o={valueOf(){ n++; return 0 }, toString(){ n++; return '' }}; log(!!o); log(o?'t':'f'); log(o&&1); log(n); log(!!'0'); log(!!NaN); log(!![]); log([]==false); log(![]==false)""" "true,t,1,0,true,false,true,true,true"
    c "plain-coercion" "bitwise-and-unary-coercion" """var o={valueOf(){ return 6 }}; log(o&3); log(o|1); log(o^6); log(~o); log(o<<1); log(o>>1); log(o>>>1); log('8'>>1); log([4]|0); log(~~'3.7'); log(+[]); log(+{}); log(-'5'); log(+'')""" "2,7,0,-7,12,3,3,4,4,3,0,NaN,-5,0"
    c "plain-coercion" "tostring-radix-and-number-methods" """log((255).toString(16)); log((0.5).toString(2)); log((-7).toString(2)); log((1e21).toString()); log((1.005).toFixed(2)); log((0).toFixed(1)); log(String(-0)); log(String(1e-7)); log(String(123456789012345680000)); log(String(0.1+0.2)); log((25).toString(36))""" "ff,0.1,-111,1e+21,1.00,0.0,0,1e-7,123456789012345680000,0.30000000000000004,p"

    // ---- number-format (expectations from Node): Number -> String in every form - shortest
    // round-trip digits and the Number::toString layout, toString(radix), toFixed, toPrecision,
    // toExponential, numbers as property keys, JSON, join, template literals ----
    c "number-format" "num-shortest-roundtrip" """log(0.1+0.2); log(1/3); log(0.1); log(1.1); log(123.456); log(5e-324); log(1.7976931348623157e308); log(4.35); log(0.000001); log(0.0000001); log(123456789012345680000); log(1e21); log(1e-7); log(-1e-7); log(2**53); log(2**53+2); log(1.5e300); log(100); log(-0); log(0.5); log(1e100)""" "0.30000000000000004,0.3333333333333333,0.1,1.1,123.456,5e-324,1.7976931348623157e+308,4.35,0.000001,1e-7,123456789012345680000,1e+21,1e-7,-1e-7,9007199254740992,9007199254740994,1.5e+300,100,0,0.5,1e+100"
    c "number-format" "num-string-edge" """log(String(1e21)+'|'+String(1e20)+'|'+String(123e-20)+'|'+String(-123456.789)+'|'+(0.000001234)+'|'+(1.0)+'|'+(1e6)+'|'+(25e-8)+'|'+String(NaN)+'|'+String(-Infinity)); log([1.5,2.25,1e21].join()); log(`${0.1*3}`); log(JSON.stringify([0.1+0.2,1e21,NaN,-0])); log((1e21+1).toString()); log(9007199254740993); log(0.30000000000000004===Number('0.30000000000000004'))""" "1e+21|100000000000000000000|1.23e-18|-123456.789|0.000001234|1|1000000|2.5e-7|NaN|-Infinity,1.5,2.25,1e+21,0.30000000000000004,[0.30000000000000004,1e+21,null,0],1e+21,9007199254740992,true"
    c "number-format" "num-tostring-radix" """log((255).toString(16)); log((0.5).toString(2)); log((-7).toString(2)); log((0.1).toString(3)); log((255.5).toString(16)); log((-0.75).toString(2)); log((1e21).toString(36)); log((25).toString(36)); log((3.14159).toString(8)); log((NaN).toString(2)+':'+(Infinity).toString(16)+':'+(-0).toString(2)); try{ (1).toString(1); log('no') }catch(e){ log(e instanceof RangeError) } try{ (1).toString(37); log('no') }catch(e){ log(e instanceof RangeError) } log((2**31).toString(2)); log((0.000001).toString(16)); log((1e-7).toString(2).length)""" "ff,0.1,-111,0.0022002200220022002200220022002201,ff.8,-0.11,5v1j4f4ds7c000,p,3.11037476006703156,NaN:Infinity:0,true,true,10000000000000000000000000000000,0.000010c6f7a0b5ed8d,75"
    c "number-format" "num-tofixed" """log((1.005).toFixed(2)); log((0).toFixed(1)); log((1.45).toFixed(1)); log((8.345).toFixed(2)); log((1e21).toFixed(2)); log((-1.5).toFixed(0)); log((2.5).toFixed(0)); log((0.000001).toFixed(7)); log((123.456).toFixed(10)); log((-0.0001).toFixed(2)); log((1.23e-10).toFixed(2)); log((1234.5678).toFixed()); log(NaN.toFixed(2)); log((1e20).toFixed(2)); log((0.5).toFixed(0)+':'+(1.5).toFixed(0)); try{ (1).toFixed(101); log('no') }catch(e){ log(e instanceof RangeError) } log((5e-324).toFixed(3)); log((1).toFixed(20))""" "1.00,0.0,1.4,8.35,1e+21,-2,3,0.0000010,123.4560000000,-0.00,0.00,1235,NaN,100000000000000000000.00,1:2,true,0.000,1.00000000000000000000"
    c "number-format" "num-toprecision" """log((123.456).toPrecision(4)); log((0.000123).toPrecision(2)); log((123456).toPrecision(2)); log((1.005).toPrecision(3)); log((0).toPrecision(3)); log((1e21).toPrecision(3)); log((123.456).toPrecision()); log((-1.5).toPrecision(1)); log((99.99).toPrecision(3)); log((1.25).toPrecision(2)); log(NaN.toPrecision(2)); log((1e-7).toPrecision(1)); log((123456789).toPrecision(9)); log((0.00001).toPrecision(1)); try{ (1).toPrecision(0); log('no') }catch(e){ log(e instanceof RangeError) } log((15).toPrecision(1)); log((1).toPrecision(21))""" "123.5,0.00012,1.2e+5,1.00,0.00,1.00e+21,123.456,-2,100,1.3,NaN,1e-7,123456789,0.00001,true,2e+1,1.00000000000000000000"
    c "number-format" "num-toexponential" """log((123456).toExponential(2)); log((0.00015).toExponential(1)); log((1).toExponential()); log((123.456).toExponential()); log((0).toExponential(2)); log((-1.5e-7).toExponential(3)); log((1.005).toExponential(2)); log((255).toExponential(0)); log(NaN.toExponential(1)); log(Infinity.toExponential()); log((1e21).toExponential(1)); log((5e-324).toExponential()); try{ (1).toExponential(101); log('no') }catch(e){ log(e instanceof RangeError) } log((9.99).toExponential(1))""" "1.23e+5,1.5e-4,1e+0,1.23456e+2,0.00e+0,-1.500e-7,1.00e+0,3e+2,NaN,Infinity,1.0e+21,5e-324,true,1.0e+1"
    c "number-format" "num-property-key-nonint" """var o={}; o[1.5]='a'; o[0.1+0.2]='b'; o[1e21]='c'; o[-0]='z'; log(Object.keys(o).join('|')); log(o['1.5']+o[1.5]); log(o[1]); var a=[1,2]; a[1.5]=9; log(a.length+':'+a[1]+':'+a['1.5']); log(1.5 in o); log(2**32 in o)""" "0|1.5|0.30000000000000004|1e+21,aa,undefined,2:2:9,true,false"
    c "number-format" "num-parse-detect" """log(Number('+0x1')); log(Number('-0x1')); log(Number('0x1f')); log(1/parseFloat('-0')); log(1/Number('-0')); log(parseFloat('-0.0e5')===0); log(parseFloat('0.30000000000000004')===0.30000000000000004); log(parseFloat('1e21')); log(parseFloat('-.5'))""" "NaN,NaN,31,-Infinity,-Infinity,true,true,1e+21,-0.5"
    c "number-format" "num-wide-string" """log([1e-6,1.5e-6,1e-7,1.2e-7,123456789.125,0.1+0.7,1e15+0.5,2**-1074,2**1023,-(2**53),2**64,2**70,1e16,1e17+2,4.9e-324,2.2250738585072014e-308,0.001,0.0001,1234.5,-0.5,-0.125,0.375,100.75,3e-5,7e22,1.23e25].join(' ')); log(''+1.5+(2.25)+'x'+0.1); log(String([0.5,[1.25]])); log((1.5).toLocaleString===undefined); log(-1e21+''); log(1e300*10); log(''+(-1e-7))""" "0.000001 0.0000015 1e-7 1.2e-7 123456789.125 0.7999999999999999 1000000000000000.5 5e-324 8.98846567431158e+307 -9007199254740992 18446744073709552000 1.1805916207174113e+21 10000000000000000 100000000000000000 5e-324 2.2250738585072014e-308 0.001 0.0001 1234.5 -0.5 -0.125 0.375 100.75 0.00003 7e+22 1.23e+25,1.52.25x0.1,0.5,1.25,false,-1e+21,1e+301,-1e-7"
    c "number-format" "num-wide-radix" """log([(0.1).toString(2),(1/3).toString(3),(123.456).toString(36),(-255.255).toString(16),(1e21).toString(2),(2**53).toString(36),(0.5).toString(36),(1e-10).toString(36),(1.7976931348623157e308).toString(36).length,(5e-324).toString(2).length,(4294967296.5).toString(16),(-0.1).toString(7),(1e300).toString(7).length,(0.999999).toString(5),(35.99999999999999).toString(36)].join(' ')); log((7).toString(undefined)+(7.5).toString(10)); try{ (1.5).toString(0) }catch(e){ log(e.name) } try{ (1.5).toString(Infinity) }catch(e){ log(e.name) } log((10).toString(2.9)); log((-1e21).toString(16))""" "0.0001100110011001100110011001100110011001100110011001101 0.1 3f.gez4w97ry -ff.4147ae147ae 1101100011010111001001101011011100010111011110101000000000000000000000 2gosa7pa2gw 0.i 0.0000007u3zudtyhc3 199 1076 100000000.8 -0.04620462046204620463 355 0.4444444430104122023314 z.zzzzzzzzz,77.5,RangeError,RangeError,1010,-3635c9adc5dea00000"
    c "number-format" "num-wide-fixed" """log([(0.5).toFixed(),(1.5).toFixed(),(2.5).toFixed(),(-2.5).toFixed(),(1.255).toFixed(2),(10.235).toFixed(2),(1e-10).toFixed(10),(123.456).toFixed(0),(0.1).toFixed(20),(1e20).toFixed(0),(999999999999999900000).toFixed(1),(-1e21).toFixed(1),(0.045).toFixed(2),(1.45).toFixed(30),(5).toFixed(2),(-5).toFixed(3),(0).toFixed(),(-0).toFixed(2),(-0.4).toFixed(0),(0.000001).toFixed(100).length,(Infinity).toFixed(1),(-Infinity).toFixed(),(1.005).toFixed(15),(1.005).toFixed(16),(2**53).toFixed(2)].join(' ')); try{ (1).toFixed(-1) }catch(e){ log(e.name) } try{ NaN.toFixed(101) }catch(e){ log(e.name) } log((1.5).toFixed(0.9)); log((1.5).toFixed('1')); log((1).toFixed(100).length)""" "1 2 3 -3 1.25 10.23 0.0000000001 123 0.10000000000000000555 100000000000000000000 999999999999999868928.0 -1e+21 0.04 1.449999999999999955591079014994 5.00 -5.000 0 0.00 -0 102 Infinity -Infinity 1.005000000000000 1.0049999999999999 9007199254740992.00,RangeError,RangeError,2,1.5,102"
    c "number-format" "num-wide-precision" """log([(1e21).toPrecision(21),(1e21).toPrecision(22),(0.000001).toPrecision(1),(0.0000001).toPrecision(1),(1.45).toPrecision(2),(1.55).toPrecision(2),(2.5).toPrecision(1),(-0).toPrecision(1),(0).toPrecision(1),(123456).toPrecision(6),(123456).toPrecision(5),(999.9).toPrecision(3),(9.5).toPrecision(1),(0.1).toPrecision(20),(5e-324).toPrecision(3),(1.7976931348623157e308).toPrecision(5),(-1234.5).toPrecision(2),(Infinity).toPrecision(3),(-Infinity).toPrecision(200),(1).toPrecision(100).length,(0.00012345).toPrecision(3),(1e100).toPrecision(1),(100).toPrecision(2),(100).toPrecision(3),(42).toPrecision(undefined)].join(' ')); try{ (1).toPrecision(101) }catch(e){ log(e.name) } try{ NaN.toPrecision(0); log('ok') }catch(e){ log(e.name) } log((1.5).toPrecision('3')); log(Number.prototype.toPrecision.length+':'+Number.prototype.toExponential.length+':'+Number.prototype.toPrecision.name)""" "1.00000000000000000000e+21 1000000000000000000000 0.000001 1e-7 1.4 1.6 3 0 0 123456 1.2346e+5 1.00e+3 1e+1 0.10000000000000000555 4.94e-324 1.7977e+308 -1.2e+3 Infinity -Infinity 101 0.000123 1e+100 1.0e+2 100 42,RangeError,ok,1.50,1:1:toPrecision"
    c "number-format" "num-wide-exponential" """log([(0).toExponential(),(-0).toExponential(1),(1.5).toExponential(0),(2.5).toExponential(0),(25).toExponential(0),(1.45).toExponential(1),(123456789).toExponential(),(0.1).toExponential(20),(5e-324).toExponential(3),(1.7976931348623157e308).toExponential(),(1.7976931348623157e308).toExponential(2),(-123.456).toExponential(1),(9.9999).toExponential(2),(99999).toExponential(3),(1e21).toExponential(),(1e-7).toExponential(),(0.000001).toExponential(100).length,(-Infinity).toExponential(500),(1).toExponential(undefined),(12345).toExponential(4),(3).toExponential(2)].join(' ')); try{ (1).toExponential(-1) }catch(e){ log(e.name) } try{ NaN.toExponential(101); log('ok') }catch(e){ log(e.name) } log((1.5).toExponential('2'))""" "0e+0 0.0e+0 2e+0 3e+0 3e+1 1.4e+0 1.23456789e+8 1.00000000000000005551e-1 4.941e-324 1.7976931348623157e+308 1.80e+308 -1.2e+2 1.00e+1 1.000e+5 1e+21 1e-7 105 -Infinity 1e+0 1.2345e+4 3.00e+0,RangeError,ok,1.50e+0"
    c "number-format" "num-wide-keys" """var o={}; o[2.5]=1; o[-1.5]=2; o[1e-7]=3; o[NaN]=4; o[Infinity]=5; o[-Infinity]=6; o[2**53]=7; o[1e20]=8; o[0.5]=9; o[3]=10; o[-1]=11; o[4294967295]=12; o[4294967294]=13; log(Object.keys(o).join('|')); log(o['2.5']+':'+o['1e-7']+':'+o.NaN+':'+o['Infinity']+':'+o['-Infinity']+':'+o['9007199254740992']+':'+o['100000000000000000000']+':'+o[0.5]+':'+o[1e20]+':'+o[2**53]); var a=[5,6,7]; a[0.5]='h'; a[-1]='n'; a[2.0]='two'; log(a.length+':'+a.join('')+':'+a[0.5]+':'+a['-1']+':'+a[0]+':'+a[1.0]); log((0.5 in a)+':'+(1.5 in a)+':'+(1 in a)+':'+(2.5 in o)+':'+(-1.5 in o)+':'+(NaN in o)); delete o[2.5]; log(o[2.5]+':'+o.hasOwnProperty(-1.5)+':'+o.hasOwnProperty(2.5)); var s='abc'; log(s[1.5]+':'+s[1]); var d=Object.getOwnPropertyDescriptor(o,-1.5); log(d&&d.value); Object.defineProperty(o,7.25,{value:'dp',enumerable:true}); log(o['7.25']); var m={[1.5]:'c',[0.1+0.2]:'d',1.25:'lit',1e21:'big'}; log(Object.keys(m).join('|'))""" "3|4294967294|2.5|-1.5|1e-7|NaN|Infinity|-Infinity|9007199254740992|100000000000000000000|0.5|-1|4294967295,1:3:4:5:6:7:8:9:8:7,3:56two:h:n:5:6,true:false:true:true:true:true,undefined:true:false,undefined:b,2,dp,1.5|0.30000000000000004|1.25|1e+21"
    c "number-format" "num-wide-surfaces" """log(JSON.stringify({a:1.5,b:-0,c:1e21,d:[0.1,NaN,Infinity,-Infinity,1e-7],e:5e-324,f:123456789012345680000})); log(JSON.stringify(0.1+0.2)+JSON.stringify(NaN)+JSON.stringify(-Infinity)); log([0.1,[0.2,1e21],-0,NaN].toString()); log(`${1e21}${1e-7}${-0}${0.1+0.2}`); log('a'.concat(1.5,0.1+0.2)); log(String(1.5).length+':'+(0.1+0.2+'').length); log([3,1.5,2.25,10].sort().join()); log(Number(0.1+0.2).toString()+":"+Number(1e21).toString()); log((0.1+0.2).toString().split('').reverse().join('')); log(parseFloat((0.1+0.2).toFixed(10))); log(1.5+'px '+0.25*3+'em')""" "{\"a\":1.5,\"b\":0,\"c\":1e+21,\"d\":[0.1,null,null,null,1e-7],\"e\":5e-324,\"f\":123456789012345680000},0.30000000000000004nullnull,0.1,0.2,1e+21,0,NaN,1e+211e-700.30000000000000004,a1.50.30000000000000004,3:19,1.5,10,2.25,3,0.30000000000000004:1e+21,40000000000000003.0,0.3,1.5px 0.75em"
    c "number-format" "num-precision-below-power-of-ten" """log((1e-7).toPrecision(17)); log((1e24).toPrecision(17)); log((0.000001).toPrecision(17)); log((1e23).toPrecision(17)); log((1e23).toExponential(16)); log((0.3).toPrecision(17)); log((9.995).toPrecision(3)); log((0.99999).toPrecision(2)); log((9.5e-7).toFixed(6)); log((1e23).toFixed(2)); log((999.9995).toFixed(3))""" "9.9999999999999995e-8,9.9999999999999998e+23,9.9999999999999995e-7,9.9999999999999992e+22,9.9999999999999992e+22,0.29999999999999999,9.99,1.0,0.000001,1e+23,1000.000"
    c "number-format" "num-key-forms" """var o={}; o[-1]='m'; o[-2.5]='f'; log(Object.keys(o).join('|')); log(o.hasOwnProperty(-1)+':'+o.hasOwnProperty(-2.5)+':'+o.hasOwnProperty(1)+':'+({1:2}).hasOwnProperty(1)+':'+[1,2].hasOwnProperty(0)+':'+[1,2].hasOwnProperty(2)); log(JSON.stringify(Object.getOwnPropertyDescriptor(o,-1))); log((-1 in o)+':'+(-2.5 in o)+':'+(1 in o)); var a=[1]; a[-1]=5; log(a.length+':'+a[-1]+':'+Object.keys(a)); var s='abc'; log(s[1.5]+':'+s[1]+':'+s[-1]); var k={1e21:'big',0.5:'half',1.0:'one'}; log(Object.keys(k).join('|'))""" "-1|-2.5,true:true:false:true:true:false,{\"value\":\"m\",\"writable\":true,\"enumerable\":true,\"configurable\":true},true:true:false,1:5:0,-1,undefined:b:undefined,1|1e+21|0.5"

    // ---- plain-nullish (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-nullish" "computed-write-on-undefined-throws" """var u=undefined; var k='x'; try{ u[k]=1; log('no') }catch(e){ log(e instanceof TypeError) } try{ null[k]=1; log('no') }catch(e){ log(e instanceof TypeError) } try{ u[0]=1; log('no') }catch(e){ log(e instanceof TypeError) }""" "true,true,true"
    c "plain-nullish" "computed-write-on-nullish-evaluation-order" """var o=[]; function key(){ o.push('k'); return 'p' } function val(){ o.push('v'); return 1 } var u=null; try{ u[key()]=val() }catch(e){ o.push('T:'+(e instanceof TypeError)) } log(o.join('|'))""" "k|v|T:true"
    // baseline: got 'true,true,no,no', expected 'true,true,true,true'
    c "plain-nullish" "compound-and-update-on-nullish-throw" """var u=undefined; var k='n'; try{ u[k]+=1; log('no') }catch(e){ log(e instanceof TypeError) } try{ u[k]++; log('no') }catch(e){ log(e instanceof TypeError) } try{ u.x=1; log('no') }catch(e){ log(e instanceof TypeError) } try{ delete u[k]; log('no') }catch(e){ log(e instanceof TypeError) }""" "true,true,true,true"
    // baseline: got 'true,true,true,no', expected 'true,true,true,true'
    c "plain-nullish" "computed-read-and-call-on-nullish-throw" """var u=undefined; var k='f'; try{ u[k]; log('no') }catch(e){ log(e instanceof TypeError) } try{ u[k](); log('no') }catch(e){ log(e instanceof TypeError) } var o={}; try{ o[k](); log('no') }catch(e){ log(e instanceof TypeError) } try{ o.a.b=1; log('no') }catch(e){ log(e instanceof TypeError) }""" "true,true,true,true"
    c "plain-nullish" "writes-on-primitives-are-ignored" """var s='abc'; var k='x'; s[k]=1; log(s[k]); var n=5; n[k]=2; log(n[k]); var b=true; b.y=3; log(b.y); s[0]='z'; log(s)""" "undefined,undefined,undefined,abc"
    c "plain-nullish" "optional-chaining-does-not-throw" """var u=undefined; var k='a'; log(u?.[k]); log(u?.a?.b); log(u?.[k]?.()); var o={a:null}; log(o.a?.[k]); log(o?.a?.b?.c)""" "undefined,undefined,undefined,undefined,undefined"
    c "plain-nullish" "nullish-named-write-order" """var u; var seq=[]; function v(){ seq.push('rhs'); return 1 } function tr(f){ try{ f(); return 'no' }catch(e){ return (e instanceof TypeError) } } log(tr(function(){ u.x=v() })); log(seq.join()); log(tr(function(){ null.x=v() })); log(seq.join()); log(tr(function(){ u.x+=v() })); log(seq.join()); var nn=null; log(tr(function(){ nn.x++ })); log(tr(function(){ --nn.x })); log(tr(function(){ delete u.x })); log(tr(function(){ delete nn['k'] })); log(tr(function(){ u.a.b=1 })); log(tr(function(){ nn.x??=1 })); log(tr(function(){ u.x||=v() })); log(seq.join())""" "true,rhs,true,rhs,rhs,true,rhs,rhs,true,true,true,true,true,true,true,rhs,rhs"
    c "plain-nullish" "nullish-computed-write-order" """var u; var seq=[]; function k(){ seq.push('key'); return 'p' } function v(){ seq.push('rhs'); return 1 } function tr(f){ try{ f(); return 'no' }catch(e){ return (e instanceof TypeError) } } log(tr(function(){ u[k()]=v() })); log(seq.join()); seq=[]; log(tr(function(){ u[k()]+=v() })); log(seq.join()); seq=[]; log(tr(function(){ u[k()]++ })); log(seq.join()); seq=[]; log(tr(function(){ delete u[k()] })); log(seq.join()); seq=[]; log(tr(function(){ u.m(v()) })); log(seq.join())""" "true,key,rhs,true,key,true,key,true,key,true,"
    // observed: 'true,key,rhs' - `u[k](args)` evaluates the arguments before the callee read throws
    x "plain-nullish" "computed-call-on-nullish-before-arguments" """var u; var seq=[]; function k(){ seq.push('key'); return 'p' } function v(){ seq.push('rhs'); return 1 } try{ u[k()](v()) }catch(e){ log(e instanceof TypeError) } log(seq.join())""" "true,key"
    c "plain-params" "destructured-catch-with-defaults-and-rest" """try{ throw {a:1} }catch({a,b=5,...r}){ log(a+':'+b+':'+Object.keys(r).length) } function f(){ try{ throw {v:'in'} }catch({v}){ return v } } log(f()); var v='outer'; try{ throw {v:'x'} }catch({v}){ } log(v)""" "1:5:0,in,outer"
    c "plain-params" "rest-and-default-parameter-combinations" """function f(a,b=a+1,...r){ return a+':'+b+':'+r.join('') } log(f(1)); log(f(1,5,6,7)); log(f(1,undefined,9)); var g=(a=1,{b}={b:2},[c]=[3])=>a+b+c; log(g()); log(g(4,{b:5},[6]))""" "1:2:,1:5:67,1:2:9,6,15"

    // ---- plain-array-symbol (expectations from Node; added with the plain-JS baseline fixes) ----
    c "plain-array-symbol" "symbol-keyed-write-does-not-touch-elements" """var a=[1,2,3]; var s=Symbol('s'); a[s]='sym'; a[Symbol.toStringTag]='T'; log(a.join('|')); log(a[s]); log(a.length); log(Object.keys(a).join('|')); log(Object.getOwnPropertySymbols(a).length)""" "1|2|3,sym,3,0|1|2,2"
    c "plain-array-symbol" "own-iterator-assigned-on-array-instance" """var a=[1,2,3]; a[Symbol.iterator]=function*(){ yield 'x'; yield 'y' }; var o=[]; for(var v of a) o.push(v); log(o.join('+')); log([...a].join('+')); var [p,q,r]=a; log(p+':'+q+':'+r); log(a.join('+')); log(Array.from(a).join('+'))""" "x+y,x+y,x:y:undefined,1+2+3,x+y"
    c "plain-array-symbol" "own-iterator-defined-on-array-instance" """var a=[1,2,3]; Object.defineProperty(a,Symbol.iterator,{value:function*(){ yield 'x'; yield 'y' }}); var o=[]; for(var v of a) o.push(v); log(o.join('+')); log([...a].join('+')); log(a.join('+')); log(a.length); log(typeof a[Symbol.iterator])""" "x+y,x+y,1+2+3,3,function"
    c "plain-array-symbol" "array-expando-and-define-property" """var a=[1,2]; a.tag='t'; Object.defineProperty(a,'hidden',{value:5,enumerable:false}); Object.defineProperty(a,'vis',{value:6,enumerable:true}); log(a.tag+':'+a.hidden+':'+a.vis); log(Object.keys(a).join('|')); log(a.join('|')); log(a.length); log(JSON.stringify(a))""" "t:5:6,0|1|tag|vis,1|2,2,[1,2]"
    c "plain-array-symbol" "define-property-index-on-array" """var a=[1,2,3]; Object.defineProperty(a,1,{value:'B'}); Object.defineProperty(a,'0',{value:'A',writable:true,enumerable:true,configurable:true}); log(a.join('|')); log(a.length); Object.defineProperty(a,5,{value:'F',enumerable:true,writable:true,configurable:true}); log(a.length+':'+a[5])""" "A|B|3,3,6:F"
    c "plain-array-symbol" "string-index-write-is-ignored" """var s='abc'; s[0]='z'; s[5]='q'; var k=1; s[k]='y'; log(s); log(s.length); log(s[0]+s[1]); var n=5; n[0]=1; log(n); log(typeof n[0])""" "abc,3,ab,5,undefined"
    // baseline: got 'false,true,false,undefined,false,true,false,true', expected 'true,true,false,undefined,true,true,false,true'
    c "plain-array-symbol" "delete-and-in-with-symbol-keys" """var s=Symbol('s'); var o={[s]:1,a:2}; log(s in o); log(delete o[s]); log(s in o); log(o[s]); var a=[1]; a[s]=1; log(s in a); log(0 in a); log(1 in a); log('length' in a)""" "true,true,false,undefined,true,true,false,true"
    c "plain-array-symbol" "symbol-keyed-property-survives-collection" """var s=Symbol('u'); var o={}; o[s]=1; var junk=[]; for(var i=0;i<20000;i++) junk.push({i:i}); gc(); gc(); log(o[s]+':'+Object.getOwnPropertySymbols(o).length+':'+(Object.getOwnPropertySymbols(o)[0]===s)); log(typeof Object.getOwnPropertyDescriptor(Array,Symbol.species)); log(Array[Symbol.species]===Array); var w=Symbol.for('reg'); o[w]=2; gc(); log(o[Symbol.for('reg')]+':'+Symbol.keyFor(w))""" "1:1:true,object,true,2:reg"
    c "plain-array-symbol" "symbol-in-and-delete" """var s=Symbol('s'); var o={}; o[s]=1; log(s in o); log(delete o[s]); log(s in o); log(o[s]); log(Symbol.iterator in []); log(Symbol('q') in o); var p=Object.create({[s]:2}); log(s in p); log(delete p[s]); log(p[s])""" "true,true,false,undefined,true,false,true,true,2"
    c "plain-array-symbol" "symbol-ownkeys-order" """var s1=Symbol('a'),s2=Symbol('b'); var o={}; o[s1]=1; o.z=1; o[2]=1; o[s2]=1; o.a=1; o[1]=1; var k=Reflect.ownKeys(o); log(k.length); log(k.map(function(x){ return typeof x==='symbol'?x.description:x }).join('|')); var g=Object.getOwnPropertySymbols(o); log(g.length+':'+(g[0]===s1)+':'+(g[1]===s2)); log(Object.keys(o).join('|')); log(Object.getOwnPropertyNames(o).join('|')); log(JSON.stringify(o))""" "6,1|2|z|a|a|b,2:true:true,1|2|z|a,1|2|z|a,{\"1\":1,\"2\":1,\"z\":1,\"a\":1}"
    c "plain-array-symbol" "symbol-tostring-and-description" """log(Symbol.iterator.toString()); log(Symbol('x').toString()); log(String(Symbol('y'))); log(Symbol.for('k').toString()); log(Symbol().toString()); log(Symbol.iterator.description); log(Symbol.species.toString()); log(Object(Symbol('w')).toString()); log(Object.prototype.toString.call(Symbol()))""" "Symbol(Symbol.iterator),Symbol(x),Symbol(y),Symbol(k),Symbol(),Symbol.iterator,Symbol(Symbol.species),Symbol(w),[object Symbol]"
    c "plain-array-symbol" "symbol-to-string-coercion-throws" """function t(f){ try{ f(); return 'no' }catch(e){ return e instanceof TypeError } } var s=Symbol('x'); log(t(function(){ return ''+s })); log(t(function(){ return s+'' })); log(t(function(){ return `${s}` })); log(t(function(){ return +s })); log(t(function(){ return parseFloat(s) })); log(t(function(){ return parseFloat(Object(Symbol.iterator)) })); log(t(function(){ return [s].join() })); log(t(function(){ return s*2 })); log(t(function(){ return 'a'.concat(s) })); log(t(function(){ return new Error(s) })); log(t(function(){ return Number(s) })); log(t(function(){ return parseInt(s) }))""" "true,true,true,true,true,true,true,true,true,true,true,true"
    c "plain-array-symbol" "symbol-for-registry" """var a=Symbol.for('app'); var b=Symbol.for('app'); log(a===b); log(Symbol.keyFor(a)); log(Symbol.keyFor(Symbol('app'))); var o={}; o[a]=5; gc(); log(o[Symbol.for('app')]); log(Symbol.keyFor(Symbol.iterator)); log(Symbol.for('app').description); log(a===Symbol('app'))""" "true,app,undefined,5,undefined,app,false"
    // observed: a parse error for `get [expr](){}` (computed accessor names), and no name is given to a function defined under a symbol key
    x "plain-array-symbol" "symbol-keyed-function-names" """var s=Symbol('desc'); var e=Symbol(); var o={ [s]: function(){}, [e]: function(){}, m(){} }; log(o[s].name); log('<'+o[e].name+'>'); class C { [s](){} static [s](){} } log(C.prototype[s].name+':'+C[s].name); var o2={ [s]: ()=>1, get [s](){ return 1 } }; log(Object.getOwnPropertyDescriptor(o2,s).get.name); var o3={ [Symbol.iterator]: function(){} }; log(o3[Symbol.iterator].name)""" "[desc],<>,[desc]:[desc],get [desc],[Symbol.iterator]"
    c "plain-array-symbol" "symbol-keys-many-after-collection" """var syms=[]; var o={}; for(var i=0;i<40;i++){ var s=Symbol('k'+i); syms.push(s); o[s]=i } gc(); var junk=[]; for(var j=0;j<5000;j++) junk.push([j]); gc(); var sum=0; for(var i=0;i<40;i++) sum+=o[syms[i]]; log(sum); var g=Object.getOwnPropertySymbols(o); log(g.length+':'+(g[39]===syms[39])+':'+g[7].description)""" "780,40:true:k7"
    c "plain-array-symbol" "symbol-own-property-queries" """var s=Symbol('p'); var o={}; Object.defineProperty(o,s,{value:3,enumerable:false,configurable:true}); log(o.hasOwnProperty(s)); log(Object.getOwnPropertyDescriptor(o,s).value+':'+Object.getOwnPropertyDescriptor(o,s).enumerable); var t={a:1}; t[s]=7; log(t.hasOwnProperty(s)+':'+t.hasOwnProperty(Symbol('p'))+':'+Object.prototype.propertyIsEnumerable.call(t,s)); for(var k in t) log(k); log(Reflect.has(o,s)+':'+Reflect.has(o,Symbol.iterator)); var a=[1]; a[s]='arr'; log(a[s]+':'+a.length+':'+Object.keys(a).join()); log([].hasOwnProperty(Symbol.iterator)+':'+Array.prototype.hasOwnProperty(Symbol.iterator))""" "true,3:false,true:false:true,a,true:false,arr:1:0,false:true"
    // observed: 'undefined:0,undefined,true:false' - Object.assign and object spread copy string keys only
    x "plain-array-symbol" "symbol-keys-copied-by-assign-and-spread" """var s=Symbol('p'); var t=Object.assign({},{[s]:7,a:1}); log(t[s]+':'+Object.getOwnPropertySymbols(t).length); var c={...t}; log(c[s]); var o={}; o[s]=1; log(Reflect.deleteProperty(o,s)+':'+Reflect.has(o,s))""" "7:1,7,true:false"
    c "plain-array-symbol" "symbol-json-stringify" """var s=Symbol('x'); log(JSON.stringify([s])); log(JSON.stringify({a:s,b:1})); var o={}; o[s]=1; log(JSON.stringify(o)); log(JSON.stringify(s)); log(JSON.stringify({k:[s,1]}))""" "[null],{\"b\":1},{},undefined,{\"k\":[null,1]}"
    // observed: 'undefined,[null]' - JSON.stringify treats a Symbol wrapper object as a symbol
    x "plain-array-symbol" "symbol-wrapper-json-stringify" """log(JSON.stringify(Object(Symbol('x')))); log(JSON.stringify([Object(Symbol.iterator)]))""" "{},[{}]"

    // ---- plain-reported (expectations from Node; added with the plain-JS baseline fixes) ----
    // baseline: got '', expected '2:a,qz'
    c "plain-reported" "arguments-in-async-arrow-is-enclosing" """function outer(){ var f=async()=>arguments.length+':'+arguments[0]; return f() } outer('a','b').then(function(v){ log(v) }); function o2(){ return (async(x)=>arguments[0]+x)('z') } o2('q').then(function(v){ log(v) })""" "2:a,qz"
    c "plain-reported" "arguments-in-sync-arrow-is-enclosing" """function outer(){ var f=()=>arguments.length+':'+arguments[1]; return f('x') } log(outer('a','b','c')); function o3(){ return [1,2].map(x=>x+arguments[0]).join() } log(o3(10))""" "3:b,11,12"
    c "plain-reported" "async-method-with-keyword-name" """var o={ async delete(){ return 'd' }, async get(){ return 'g' }, async set(v){ return 's'+v }, async new(){ return 'n' }, async static(){ return 'st' } }; Promise.all([o.delete(),o.get(),o.set(1),o.new(),o.static()]).then(function(r){ log(r.join('|')) })""" "d|g|s1|n|st"
    c "plain-reported" "keyword-named-methods-and-properties" """var o={ delete(){ return 'd' }, get(){ return 'g' }, set(v){ return 's' }, new:1, class:2, async:3, static(){ return 4 }, get get(){ return 5 } }; log(o.delete()+o.set()+o.new+o.class+o.async+o.static()+o.get)""" "ds12345"
    // baseline: error: Uncaught JavaScript exception in builtin-access len=518: 0x10DBB0 detail=value=Error: getter boom name=Error message=getter boom missingGlob...
    c "plain-reported" "then-getter-that-throws-rejects" """var t={ get then(){ throw new Error('getter boom') } }; Promise.resolve(t).then(function(){ log('resolved') }, function(e){ log('rejected:'+e.message) }); new Promise(function(res){ res(t) }).then(function(){ log('resolved2') }, function(e){ log('rejected2:'+e.message) })""" "rejected:getter boom,rejected2:getter boom"
    c "plain-reported" "then-getter-called-once-per-resolution" """var n=0; var t={ get then(){ n++; return function(res){ res('v'+n) } } }; Promise.resolve(t).then(function(v){ log(v+':'+n) })""" "v1:1"
    c "plain-reported" "array-from-closes-iterator-when-mapper-throws" """var closed=0; var it={ [Symbol.iterator](){ return { next(){ return {value:1,done:false} }, return(){ closed++; return {} } } } }; try{ Array.from(it,function(){ throw new Error('map') }) }catch(e){ log(e.message+':'+closed) }""" "map:1"
    c "plain-reported" "map-and-set-constructors-use-iteration-protocol" """var closed=0; var it={ [Symbol.iterator](){ var i=0; return { next(){ i++; return i>2?{done:true}:{value:i===1?[1,2]:'bad',done:false} }, return(){ closed++; return {} } } } }; try{ new Map(it); log('no') }catch(e){ log((e instanceof TypeError)+':'+closed) } var s=new Set({ [Symbol.iterator](){ var i=0; return { next(){ return i<3?{value:i++,done:false}:{done:true} } } } }); log(s.size)""" "true:1,3"
    // baseline: got 'created|default|body', expected 'default|created|body'
    c "plain-reported" "generator-parameter-defaults-run-at-call" """var order=[]; function d(){ order.push('default'); return 1 } function* g(a=d()){ order.push('body'); yield a } var it=g(); order.push('created'); it.next(); log(order.join('|'))""" "default|created|body"
    c "plain-reported" "for-of-over-null-and-undefined-throws" """try{ for(var x of null){} log('no') }catch(e){ log(e instanceof TypeError) } try{ for(var y of undefined){} log('no') }catch(e){ log(e instanceof TypeError) } try{ [...null]; log('no') }catch(e){ log(e instanceof TypeError) }""" "true,true,true"
    c "plain-reported" "for-of-over-non-iterable-object-throws" """try{ for(var x of {length:2,0:'a',1:'b'}){} log('no') }catch(e){ log(e instanceof TypeError) } try{ for(var y of 5){} log('no') }catch(e){ log(e instanceof TypeError) } try{ var [a]={}; log('no') }catch(e){ log(e instanceof TypeError) }""" "true,true,true"
    c "plain-reported" "function-length-with-defaults-and-rest" """function a(x,y){} function b(x,y=1,z){} function c(...r){} function d(x,...r){} log([a.length,b.length,c.length,d.length].join()); log((()=>1).length+':'+((p,q,r)=>1).length); class K{ constructor(a,b){} m(a){} static s(a,b,c){} } log(K.length+':'+K.prototype.m.length+':'+K.s.length); log((function(a,b){}).bind(null,1).length); log(typeof Object.getOwnPropertyDescriptor(a,'length'))""" "2,1,0,1,0:3,2:1:3,1,object"
    c "plain-reported" "arguments-in-nested-async-arrows" """function f(){ var g=async()=>{ var h=()=>arguments.length; return h()+':'+arguments[1] }; return g() } f(1,2,3).then(function(v){ log(v) }); function k(){ return (async function(){ return arguments.length })(9) } k(1,2).then(function(v){ log(v) }); var top=async(...r)=>r.length; top(1,2,3,4).then(function(v){ log(v) })""" "3:2,1,4"
    c "plain-reported" "generator-and-async-parameter-binding-at-call" """function* g({a}=null){ yield a } try{ g(); log('no throw') }catch(e){ log(e instanceof TypeError) } function* h(x=(function(){ throw new Error('dflt') })()){ } try{ var it=h(); log('created') }catch(e){ log(e.message) } async function af(x=(function(){ throw new Error('adflt') })()){ } var p=af(); log(p instanceof Promise); p.catch(function(e){ log(e.message) }); var n=0; function* c(a=n++,[b]=[n++]){ yield a+':'+b } var i1=c(); log(n); log(i1.next().value); var o={ *m(x=n++){ yield x } }; var i2=o.m(); log(n)""" "true,dflt,true,2,0:1,3,adflt"
    c "plain-reported" "math-min-max-edge-cases" """log(Math.min()); log(Math.max()); log(Math.min(1,NaN)); log(Math.max(NaN,1)); log(Object.is(Math.min(0,-0),-0)); log(Object.is(Math.max(-0,0),0)); log(Math.max('3',2)); log(Math.min('a',1)); log(Math.max(1,{valueOf(){ return 5 }})); log(Math.min(null,1)); log(Math.max(undefined,1)); log(Math.max(1,2,3,4,5)); log(Math.min.length+':'+Math.max.length); var c=[]; Math.max({valueOf(){ c.push('a'); return NaN }},{valueOf(){ c.push('b'); return 1 }}); log(c.join()); log(Math.max.apply(null,[1,5,3])); log(Math.min(...[4,2,8])); log(Object.is(Math.max(-0,-0),-0)); log(Math.max(true,false)); log(Math.min([])); log(Math.max([2])); log(Math.min(1.5,2.5)+':'+Math.max(-Infinity,Infinity)+':'+Math.min(-Infinity,Infinity)); log(Object.is(Math.min(-0),-0)); log(Math.min(3))""" "Infinity,-Infinity,NaN,NaN,true,true,3,NaN,5,0,NaN,5,2:2,a,b,5,2,true,1,0,2,1.5:Infinity:-Infinity,true,3"
    // observed: an anonymous class expression is named after the parser's temporary ('classExprTmp1'); no NamedEvaluation for classes
    c "plain-reported" "class-expression-names" """var A=class{}; log(A.name); var B=class Inner{ static n(){ return Inner.name } }; log(B.name+':'+B.n()); var o={ C: class{} , D: class Named{} }; log(o.C.name+':'+o.D.name); let E=class{ static name(){ return 'own' } }; log(typeof E.name); var arr=[class{}]; log('<'+arr[0].name+'>'); function f(k=class{}){ return k.name } log(f())""" "A,Inner:Inner,C:Named,function,<>,k"
    c "plain-reported" "then-getter-throws-async-and-await" """var t={ get then(){ throw new Error('boom') } }; (async function(){ return t })().then(function(){ log('res') }, function(e){ log('rej:'+e.message) }); (async function(){ try{ await t; log('awaited') }catch(e){ log('caught:'+e.message) } })(); Promise.reject(1).catch(function(){ return t }).then(function(){ log('r3') }, function(e){ log('rej3:'+e.message) })""" "rej:boom,caught:boom,rej3:boom"
    // observed: 'all' - Promise.all does not resolve its elements through `then`, so a thenable element (and its throwing getter) is taken as a plain value
    x "plain-reported" "promise-all-throwing-then-getter" """var t={ get then(){ throw new Error('boom') } }; Promise.all([t]).then(function(){ log('all') }, function(e){ log('allrej:'+e.message) })""" "allrej:boom"
    c "plain-reported" "function-prototype-tostring-requires-function" """function tr(f){ try{ return f() }catch(e){ return 'TypeError:'+(e instanceof TypeError) } } log(tr(function(){ return Function.prototype.toString.call({}) })); log(tr(function(){ return Function.prototype.toString.call(1) })); log(tr(function(){ return Function.prototype.toString.call(undefined) })); log(typeof Function.prototype.toString.call(function(){})); log(typeof String(class A{})); log((function(){ return 1 })+'')""" "TypeError:true,TypeError:true,TypeError:true,string,string,function(){ return 1 }"
    c "plain-reported" "class-methods-are-strict" """class A{ static who(){ return this } inst(){ return this } get g(){ return this } } var f=A.who; log(f()===undefined); var i=new A().inst; log(i()===undefined); var g=Object.getOwnPropertyDescriptor(A.prototype,'g').get; log(g()===undefined); log(A.who()===A); function plain(){ return this } log(plain()===globalThis); class B{ m(a=1){ return this===undefined?'u':typeof this } } var m=new B().m; log(m()+':'+new B().m())""" "true,true,true,true,true,u:object"
    c "plain-reported" "async-arrow-this-in-class-method" """class C{ constructor(){ this.v=7 } m(){ var f=async()=>this.v; return f() } } new C().m().then(function(v){ log(v) }); var o={ v:3, m(){ return (async()=>this.v+arguments.length)() } }; o.m(1,2).then(function(v){ log(v) })""" "7,5"
    c "plain-reported" "parameter-defaults-left-to-right" """var n=0; function f(a=n++,[b]=[n++],{c}={c:n++},d=n++){ return a+':'+b+':'+c+':'+d } log(f()); log(f(9,undefined,undefined,8)); var g=(a=n++,[b]=[n++])=>a+':'+b; log(g())""" "0:1:2:3,9:4:5:8,6:7"

    // ---- iterators-builtin (expectations from Node): the iterator protocol of the built-in
    // collections - Array / Map / Set / String / RegExp-string iterators and %IteratorPrototype%,
    // live Map / Set iteration, constructors and Array.from / Object.fromEntries through the
    // protocol with iterator closing, and the array-iteration pristine check. ----
    c "iterators-builtin" "arr-keys-iter" """var it=[7,8].keys(); log(typeof it.next); var r=it.next(); log(r.value+':'+r.done); log(it[Symbol.iterator]()===it); log(Object.prototype.toString.call(it)); log(Array.isArray(it))""" "function,0:false,true,[object Array Iterator],false"
    c "iterators-builtin" "arr-values-iter" """var it=['a','b'].values(); log(all(it)); log(it.next().done); log(Object.getPrototypeOf(it)===Object.getPrototypeOf([][Symbol.iterator]()))""" "a+b,true,true"
    c "iterators-builtin" "arr-entries-iter" """var it=['a','b'].entries(); var r=it.next(); log(Array.isArray(r.value)+':'+r.value.join('=')); log(all(it)); log([...['x','y'].entries()].join('|'))""" "true:0=a,1,b,0,x|1,y"
    c "iterators-builtin" "arr-iter-proto-chain" """var aip=Object.getPrototypeOf([].values()); var ip=Object.getPrototypeOf(aip); log(aip.hasOwnProperty('next')); log(aip[Symbol.toStringTag]); log(typeof ip[Symbol.iterator]); log(ip[Symbol.iterator].call(5)); log(Object.getPrototypeOf(ip)===Object.prototype); log(aip.hasOwnProperty(Symbol.iterator)); function* g(){} log(Object.getPrototypeOf(Object.getPrototypeOf(Object.getPrototypeOf(g())))===ip)""" "true,Array Iterator,function,5,true,false,true"
    c "iterators-builtin" "arr-iter-live-mutation" """var a=[1,2,3]; var o=[]; for(var x of a.values()){ o.push(x); if(x===1) a.push(9); if(o.length>10) break } log(o.join()); var b=[1,2,3]; var it=b.keys(); it.next(); b.length=1; log(it.next().done); b.push(5,6,7); log(it.next().done)""" "1,2,3,9,true,true"
    c "iterators-builtin" "arr-values-is-symbol-iterator" """log(Array.prototype.values===Array.prototype[Symbol.iterator]); log(Array.prototype[Symbol.iterator].name); log(Array.prototype.keys.name+':'+Array.prototype.entries.name)""" "true,values,keys:entries"
    c "iterators-builtin" "arr-iter-holes" """var a=[1,,3]; log([...a.values()].join('|')); log([...a.keys()].join('|')); log([...a.entries()].join('|'))""" "1||3,0|1|2,0,1|1,|2,3"
    c "iterators-builtin" "arr-iter-arraylike" """var o={length:2,0:'p',1:'q'}; log([...Array.prototype.values.call(o)].join()); log([...Array.prototype.entries.call(o)].join('|')); try{ Array.prototype.values.call(null); log('no') }catch(e){ log(e instanceof TypeError) }""" "p,q,0,p|1,q,true"
    c "iterators-builtin" "arr-iter-next-bad-this" """var n=[].values().next; try{ n.call({}); log('no') }catch(e){ log(e instanceof TypeError) }""" "true"
    c "iterators-builtin" "forof-arr-values" """var s=0; for(var x of [1,2,3].values()) s+=x; log(s); var o=[]; for(var [i,v] of ['a','b'].entries()) o.push(i+v); log(o.join()); log(Array.from([5,6].keys()).join())""" "6,0a,1b,0,1"
    c "iterators-builtin" "forof-patched-array-iterator" """var orig=Array.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=function(){ var i=0; return { next(){ return i++<1?{value:'patched',done:false}:{done:true} } } }; var o=[]; for(var x of [1,2,3]) o.push(x); log(o.join()); log([...[1,2]].join()); Array.prototype[Symbol.iterator]=orig; o=[]; for(var x of [1,2,3]) o.push(x); log(o.join())""" "patched,patched,1,2,3"
    c "iterators-builtin" "forof-patched-aip-next" """var aip=Object.getPrototypeOf([][Symbol.iterator]()); var orig=aip.next; var calls=0; aip.next=function(){ calls++; return orig.call(this) }; var o=[]; for(var x of [1,2]) o.push(x); log(o.join()+':'+calls); aip.next=orig; calls=0; for(var x of [1,2]) o.push(x); log(calls)""" "1,2:3,0"
    c "iterators-builtin" "forof-defineproperty-aip-next" """var aip=Object.getPrototypeOf([][Symbol.iterator]()); var orig=aip.next; var calls=0; Object.defineProperty(aip,'next',{value:function(){ calls++; return orig.call(this) },writable:true,configurable:true}); for(var x of [1,2]){} log(calls); Object.defineProperty(aip,'next',{value:orig,writable:true,configurable:true}); calls=0; for(var x of [1,2]){} log(calls)""" "3,0"
    c "iterators-builtin" "forof-defineproperty-array-iterator-getter" """var orig=Array.prototype[Symbol.iterator]; var gets=0; Object.defineProperty(Array.prototype,Symbol.iterator,{get(){ gets++; return orig },configurable:true}); var s=0; for(var x of [1,2]) s+=x; log(s+':'+gets); Object.defineProperty(Array.prototype,Symbol.iterator,{value:orig,writable:true,configurable:true}); gets=0; for(var x of [1,2]) s+=x; log(s+':'+gets)""" "3:1,6:0"
    c "iterators-builtin" "forof-delete-array-iterator" """var orig=Array.prototype[Symbol.iterator]; delete Array.prototype[Symbol.iterator]; try{ for(var x of [1]){} log('no') }catch(e){ log(e instanceof TypeError) } Array.prototype[Symbol.iterator]=orig; var s=0; for(var x of [1,2]) s+=x; log(s)""" "true,3"
    c "iterators-builtin" "forof-instance-iterator" """var a=[1,2,3]; a[Symbol.iterator]=function*(){ yield 'own' }; var o=[]; for(var x of a) o.push(x); log(o.join()); log([...a].join()); var b=[1,2]; b.foo=1; o=[]; for(var x of b) o.push(x); log(o.join())""" "own,own,1,2"
    c "iterators-builtin" "forof-patch-same-site-twice" """var aip=Object.getPrototypeOf([][Symbol.iterator]()); var orig=aip.next; var calls=0; function setNext(f){ aip.next=f } var w=function(){ calls++; return orig.call(this) }; setNext(w); for(var x of [1,2]){} var c1=calls; setNext(orig); calls=0; for(var x of [1,2]){} var c2=calls; setNext(w); calls=0; for(var x of [1,2]){} log(c1+':'+c2+':'+calls); setNext(orig)""" "3:0:3"
    c "iterators-builtin" "map-iter" """var m=new Map([[1,'a'],[2,'b']]); var it=m.entries(); log(it[Symbol.iterator]()===it); log(Object.prototype.toString.call(it)); log(Object.getPrototypeOf(it)===Object.getPrototypeOf(m.keys())); log(it.hasOwnProperty('next')); log(Map.prototype[Symbol.iterator]===Map.prototype.entries); log([...m.keys()].join()+'|'+[...m.values()].join()+'|'+[...m].join(';')); log(Object.getPrototypeOf(Object.getPrototypeOf(it))===Object.getPrototypeOf(Object.getPrototypeOf([].values())))""" "true,[object Map Iterator],true,false,true,1,2|a,b|1,a;2,b,true"
    c "iterators-builtin" "map-iter-live" """var m=new Map([[1,1],[2,2],[3,3]]); var o=[]; for(var [k] of m){ o.push(k); if(k===1){ m.delete(2); m.set(4,4) } } log(o.join()); var m2=new Map([[1,1],[2,2],[3,3]]); o=[]; for(var [k] of m2){ o.push(k); if(k===2){ m2.delete(1) } } log(o.join()); var m3=new Map([[1,1]]); var it=m3.keys(); it.next(); log(it.next().done); m3.set(2,2); log(it.next().done)""" "1,3,4,1,2,3,true,true"
    c "iterators-builtin" "map-foreach-live" """var m=new Map([[1,1],[2,2]]); var o=[]; m.forEach(function(v,k,mm){ o.push(k); if(k===1){ m.set(3,3) } if(o.length>10) throw 1 }); log(o.join()); var s=new Set([1,2,3]); o=[]; s.forEach(function(v){ o.push(v); if(v===1){ s.delete(2); s.add(9) } }); log(o.join())""" "1,2,3,1,3,9"
    c "iterators-builtin" "set-iter" """var s=new Set(['a','b']); var it=s.values(); log(Object.prototype.toString.call(it)); log(it[Symbol.iterator]()===it); log(Set.prototype.keys===Set.prototype.values); log(Set.prototype[Symbol.iterator]===Set.prototype.values); log([...s.entries()].join('|')); log(it.hasOwnProperty('next'))""" "[object Set Iterator],true,true,true,a,a|b,b,false"
    c "iterators-builtin" "set-iter-live" """var s=new Set([1,2,3]); var o=[]; for(var v of s){ o.push(v); if(v===1){ s.delete(1); s.add(1) } if(o.length>6) break } log(o.join())""" "1,2,3,1,1,1,1"
    c "iterators-builtin" "map-size-accessor" """var d=Object.getOwnPropertyDescriptor(Map.prototype,'size'); log(typeof d.get+':'+d.get.name); var m=new Map([[1,2]]); log(m.hasOwnProperty('size')+':'+m.size); log(Object.keys(m).length); var d2=Object.getOwnPropertyDescriptor(Set.prototype,'size'); log(typeof d2.get); log(new Set([1,2]).size)""" "function:get size,false:1,0,function,2"
    c "iterators-builtin" "map-ctor-protocol" """var closed=0; var it={ [Symbol.iterator](){ var i=0; return { next(){ i++; return i>2?{done:true}:{value:i===1?[1,2]:'bad',done:false} }, return(){ closed++; return {} } } } }; try{ new Map(it); log('no') }catch(e){ log(e instanceof TypeError) } log(closed); var adds=[]; var orig=Map.prototype.set; Map.prototype.set=function(k,v){ adds.push(k); return orig.call(this,k,v) }; new Map([[1,2],[3,4]]); Map.prototype.set=orig; log(adds.join())""" "true,1,1,3"
    c "iterators-builtin" "set-ctor-protocol" """var closed=0; var it={ [Symbol.iterator](){ return { next(){ return {value:1,done:false} }, return(){ closed++; return {} } } } }; var orig=Set.prototype.add; Set.prototype.add=function(v){ throw new Error('add boom') }; try{ new Set(it); log('no') }catch(e){ log(e.message) } Set.prototype.add=orig; log(closed); log(new Set('aab').size); log([...new Set([3,3,4].values())].join())""" "add boom,1,2,3,4"
    c "iterators-builtin" "array-from-close" """var closed=0; var it={ [Symbol.iterator](){ return { next(){ return {value:1,done:false} }, return(){ closed++; return {} } } } }; try{ Array.from(it,function(){ throw new Error('m') }); log('no') }catch(e){ log(e.message) } log(closed)""" "m,1"
    c "iterators-builtin" "string-iter" """var s='a\u{1F600}b'; var it=s[Symbol.iterator](); log(Object.prototype.toString.call(it)); log(it[Symbol.iterator]()===it); var o=[]; for(var c of s) o.push(c.length); log(o.join()); log([...s].length); log(Array.from(s).length); log(typeof String.prototype[Symbol.iterator]); var [x,y]=s; log(y.length); log([...'\uD83D'].length+':'+[...'\uDE00\uD83D'].length)""" "[object String Iterator],true,1,2,1,3,3,function,2,1:2"
    c "iterators-builtin" "string-iter-patched" """var orig=String.prototype[Symbol.iterator]; String.prototype[Symbol.iterator]=function*(){ yield 'P' }; var o=[]; for(var c of 'abc') o.push(c); log(o.join()); log([...'xy'].join()); String.prototype[Symbol.iterator]=orig; log([...'xy'].join())""" "P,P,x,y"
    c "iterators-builtin" "arguments-iter" """function f(){ var o=[]; for(var x of arguments) o.push(x); return o.join()+':'+[...arguments].length+':'+typeof arguments[Symbol.iterator]+':'+(arguments[Symbol.iterator]===Array.prototype.values) } log(f(1,2,3))""" "1,2,3:3:function:true"
    c "iterators-builtin" "typedarray-iter" """var t=new Uint8Array([1,2,3]); log([...t].join()); log([...t.keys()].join()); log([...t.entries()].join('|')); var it=t.values(); log(Object.prototype.toString.call(it)); log(typeof t[Symbol.iterator]); var s=0; for(var x of t) s+=x; log(s)""" "1,2,3,0,1,2,0,1|1,2|2,3,[object Array Iterator],function,6"
    c "iterators-builtin" "matchall-iter" """var it='a1b2'.matchAll(/\d/g); log(Object.prototype.toString.call(it)); log(it[Symbol.iterator]()===it); var o=[]; for(var m of it) o.push(m[0]+'@'+m.index); log(o.join()); log(typeof RegExp.prototype[Symbol.matchAll]); try{ 'a'.matchAll(/a/); log('no') }catch(e){ log(e instanceof TypeError) } log([...'xax'.matchAll('a')].length)""" "[object RegExp String Iterator],true,1@1,2@3,function,true,1"
    c "iterators-builtin" "object-entries-arrays" """log(Array.isArray(Object.entries({a:1}))+':'+Array.isArray(Object.keys({a:1}))+':'+Array.isArray(Object.values({a:1}))); log(Object.fromEntries(new Map([['a',1]]).entries()).a); log(Object.fromEntries([['k','v']].values()).k)""" "true:true:true,1,v"
    // baseline: Iterator helpers (%IteratorPrototype%.map / toArray, global Iterator) are not implemented
    x "iterators-builtin" "iter-helpers-present" """var ip=Object.getPrototypeOf(Object.getPrototypeOf([].values())); log(typeof ip.map+':'+typeof ip.toArray+':'+typeof globalThis.Iterator)""" "function:function:function"
    c "iterators-builtin" "destructure-from-iter" """var [a,b]=[1,2,3].values(); log(a+':'+b); var [k,...r]=new Set([1,2,3]); log(k+':'+r.join()); var m=new Map([['x',1]]); var [[kk,vv]]=m; log(kk+vv)""" "1:2,1:2,3,x1"
    c "iterators-builtin" "pristine-subclass-own-iterator" """class A extends Array{ *[Symbol.iterator](){ yield 'sub' } } var a=new A(); var o=[]; for(var x of a) o.push(x); log(o.join()); log([...a].join()); var [p]=a; log(p); log(Array.from(a).join()); class B extends Array{} var b=new B(); o=[]; for(var x of b) o.push(x); log(o.length); B.prototype[Symbol.iterator]=function*(){ yield 'late' }; for(var x of b) o.push(x); log(o.join()); o=[]; for(var x of [1,2]) o.push(x); log(o.join())""" "sub,sub,sub,sub,0,late,1,2"
    c "iterators-builtin" "pristine-unrelated-proto-methods" """var s=0; for(var x of [1,2]) s+=x; Array.prototype.zzA=function(){ return 1 }; for(var x of [1,2]) s+=x; Array.prototype.zzB=2; for(var x of [3]) s+=x; delete Array.prototype.zzA; for(var x of [4]) s+=x; delete Array.prototype.zzB; log(s); var orig=Array.prototype[Symbol.iterator]; Array.prototype.zzC=1; Array.prototype[Symbol.iterator]=function*(){ yield 'q' }; var o=[]; for(var x of [1,2]) o.push(x); Array.prototype[Symbol.iterator]=orig; delete Array.prototype.zzC; for(var x of [5]) o.push(x); log(o.join())""" "13,q,5"
    c "iterators-builtin" "pristine-array-iterator-same-site-three-times" """var orig=Array.prototype[Symbol.iterator]; function setIt(f){ Array.prototype[Symbol.iterator]=f } function run(){ var o=[]; for(var x of [1,2]) o.push(x); return o.join('') } var w=function(){ var i=0; return { next(){ return i++<1?{value:'w',done:false}:{value:undefined,done:true} } } }; var r=[]; setIt(w); r.push(run()); setIt(orig); r.push(run()); setIt(w); r.push(run()); setIt(orig); r.push(run()); log(r.join())""" "w,12,w,12"
    c "iterators-builtin" "pristine-define-property-value-and-restore" """var orig=Array.prototype[Symbol.iterator]; var n=0; Object.defineProperty(Array.prototype,Symbol.iterator,{value:function(){ n++; return orig.call(this) },writable:true,configurable:true}); var s=0; for(var x of [1,2]) s+=x; var [a]=[5]; var b=[...[6]]; log(s+':'+n); Object.defineProperty(Array.prototype,Symbol.iterator,{value:orig,writable:true,configurable:true}); n=0; for(var x of [1,2]) s+=x; log(s+':'+n)""" "3:3,6:0"
    c "iterators-builtin" "pristine-next-getter-counts" """var aip=Object.getPrototypeOf([][Symbol.iterator]()); var orig=aip.next; var gets=0; Object.defineProperty(aip,'next',{get(){ gets++; return orig },configurable:true}); var s=0; for(var x of [1,2,3]) s+=x; log(s+':'+gets); var t=[...[1,2]]; log(t.length+':'+gets); Object.defineProperty(aip,'next',{value:orig,writable:true,configurable:true}); gets=0; for(var x of [1]) s+=x; log(s+':'+gets)""" "6:1,2:2,7:0"
    c "iterators-builtin" "pristine-delete-next-then-restore" """var aip=Object.getPrototypeOf([][Symbol.iterator]()); var orig=aip.next; delete aip.next; try{ for(var x of [1]){} log('no') }catch(e){ log(e instanceof TypeError) } aip.next=orig; var s=0; for(var x of [1,2]) s+=x; log(s); aip.extra=1; for(var x of [3]) s+=x; delete aip.extra; for(var x of [4]) s+=x; log(s)""" "true,3,10"
    c "iterators-builtin" "pristine-spread-destructure-from-observe-patch" """var orig=Array.prototype[Symbol.iterator]; var n=0; Array.prototype[Symbol.iterator]=function(){ n++; return orig.call(this) }; var a=[1,2,3]; var b=[...a]; var [x,y]=a; var c=Array.from(a); var s=new Set(a); var m=new Map([[1,2]]); function f(){ return arguments.length } f(...a); Array.prototype[Symbol.iterator]=orig; log(n); log(b.length+':'+x+y+':'+c.length+':'+s.size+':'+m.size); n=0; var d=[...a]; var [q]=a; log(n)""" "6,3:12:3:3:1,0"
    c "iterators-builtin" "pristine-large-array" """var a=[]; for(var i=0;i<70000;i++) a.push(1); var s=0; for(var x of a) s+=x; log(s); var orig=Array.prototype[Symbol.iterator]; var n=0; Array.prototype[Symbol.iterator]=function(){ n++; return orig.call(this) }; s=0; for(var x of a) s+=x; Array.prototype[Symbol.iterator]=orig; log(s+':'+n); a.tag=1; s=0; for(var x of a) s+=x; log(s)""" "70000,70000:1,70000"
    c "iterators-builtin" "pristine-object-prototype-iterator-after-delete" """var orig=Array.prototype[Symbol.iterator]; delete Array.prototype[Symbol.iterator]; Object.prototype[Symbol.iterator]=function*(){ yield 'obj' }; var o=[]; for(var x of [1,2]) o.push(x); delete Object.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=orig; for(var x of [3]) o.push(x); log(o.join())""" "obj,3"
    c "iterators-builtin" "arr-iter-descriptors" """var aip=Object.getPrototypeOf([].values()); var ip=Object.getPrototypeOf(aip); var d=Object.getOwnPropertyDescriptor(aip,'next'); log([d.writable,d.enumerable,d.configurable].join()); var t=Object.getOwnPropertyDescriptor(aip,Symbol.toStringTag); log([t.value,t.writable,t.enumerable,t.configurable].join()); var i=Object.getOwnPropertyDescriptor(ip,Symbol.iterator); log([typeof i.value,i.writable,i.enumerable,i.configurable].join()); log(ip[Symbol.iterator].name); var v=Object.getOwnPropertyDescriptor(Array.prototype,'values'); log([v.writable,v.enumerable,v.configurable].join()); log(Object.keys([1].values().next()).join())""" "true,false,true,Array Iterator,false,false,true,function,true,false,true,[Symbol.iterator],true,false,true,value,done"
    c "iterators-builtin" "arr-iter-exhausted-stays-done" """var a=[1]; var it=a.values(); it.next(); log(it.next().done); a.push(2,3); var r=it.next(); log(r.done+':'+r.value); var e=[].entries(); log(e.next().done); var k=[5,6].keys(); k.next(); k.next(); log(JSON.stringify(k.next()))""" "true,true:undefined,true,{\"done\":true}"
    c "iterators-builtin" "arr-iter-wrong-kind-receiver" """var an=[].keys().next; try{ an.call(new Map().keys()); log('no') }catch(e){ log(e instanceof TypeError) } try{ an.call(5); log('no') }catch(e){ log(e instanceof TypeError) } try{ an.call(undefined); log('no') }catch(e){ log(e instanceof TypeError) } var mn=new Map().keys().next; try{ mn.call([].keys()); log('no') }catch(e){ log(e instanceof TypeError) } try{ mn.call(new Set().values()); log('no') }catch(e){ log(e instanceof TypeError) } var sn=new Set().values().next; try{ sn.call({}); log('no') }catch(e){ log(e instanceof TypeError) } log(JSON.stringify(an.call([9].values())))""" "true,true,true,true,true,true,{\"value\":9,\"done\":false}"
    c "iterators-builtin" "arr-iter-string-and-arguments-receivers" """log([...Array.prototype.values.call('ab')].join()); log([...Array.prototype.entries.call('xy')].join('|')); function f(){ return [...Array.prototype.keys.call(arguments)].join()+':'+[...arguments.length?Array.prototype.entries.call(arguments):[]].join('|') } log(f('p','q')); try{ Array.prototype.keys.call(undefined); log('no') }catch(e){ log(e instanceof TypeError) }""" "a,b,0,x|1,y,0,1:0,p|1,q,true"
    c "iterators-builtin" "arr-entries-forof-destructure-break" """var o=[]; for(var [i,v] of ['a','b','c'].entries()){ if(i===2) break; o.push(i+v) } log(o.join()); o=[]; for(var k of ['x','y'].keys()) o.push(k); log(o.join()); var it=[1,2,3].values(); for(var x of it){ if(x===1) break } log(it.next().value); function* g(){ yield* [1,2].entries(); yield* new Map([[3,4]]) } log([...g()].join('|'))""" "0a,1b,0,1,2,0,1|1,2|3,4"
    c "iterators-builtin" "typedarray-iter-kinds" """var t=new Float64Array([15,25]); log(Object.prototype.toString.call(t.keys())+Object.prototype.toString.call(t.entries())); log(Object.getPrototypeOf(t.values())===Object.getPrototypeOf([].values())); var o=[]; for(var [i,v] of t.entries()) o.push(i+':'+v); log(o.join()); log(Array.from(t.keys()).join()); var bytes=new Uint8Array(3); var it=bytes.values(); it.next(); log(JSON.stringify(it.next())); log(new Set(new Uint8Array([1,1,2])).size)""" "[object Array Iterator][object Array Iterator],true,0:15,1:25,0,1,{\"value\":0,\"done\":false},2"
    c "iterators-builtin" "map-iter-compaction" """var m=new Map(); for(var i=0;i<20;i++) m.set('k'+i,i); var o=[]; for(var [k,v] of m){ o.push(v); if(v===10){ for(var j=0;j<10;j++) m.delete('k'+j); m.set('n',99) } } log(o.join()); log(m.size+':'+m.get('k15')+':'+m.has('k3')+':'+m.get('n')); log([...m.keys()].join())""" "0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,99,11:15:false:99,k10,k11,k12,k13,k14,k15,k16,k17,k18,k19,n"
    c "iterators-builtin" "map-iter-two-iterators-across-compaction" """var m=new Map(); for(var i=0;i<24;i++) m.set(i,i); var a=m.keys(), b=m.values(); for(var i=0;i<4;i++) a.next(); for(var i=0;i<18;i++) b.next(); for(var i=0;i<16;i++) m.delete(i); log(a.next().value+':'+b.next().value); m.set(100,100); for(var i=16;i<22;i++) m.delete(i); var r=[]; var s=a.next(); while(!s.done){ r.push(s.value); s=a.next() } log(r.join()); r=[]; s=b.next(); while(!s.done){ r.push(s.value); s=b.next() } log(r.join()); log(m.size)""" "16:18,22,23,100,22,23,100,3"
    c "iterators-builtin" "map-iter-clear-during" """var m=new Map([[1,1],[2,2],[3,3]]); var o=[]; for(var [k] of m){ o.push(k); if(k===2){ m.clear(); m.set(7,7); m.set(8,8) } if(o.length>9) break } log(o.join()); var s=new Set([1,2,3]); var it=s.values(); it.next(); s.clear(); log(it.next().done); s.add(5); log(it.next().done); var s2=new Set([1,2]); var i2=s2.values(); i2.next(); s2.clear(); s2.add(9); log(i2.next().value)""" "1,2,7,8,true,true,9"
    c "iterators-builtin" "map-foreach-mutation" """var m=new Map([[1,'a'],[2,'b'],[3,'c']]); var o=[]; m.forEach(function(v,k,mm){ o.push(k+v+(mm===m)+(this===o)); if(k===1) m.delete(3); if(k===2) m.clear() },o); log(o.join()); var s=new Set(); for(var i=0;i<20;i++) s.add(i); o=[]; s.forEach(function(v,v2){ o.push(v); if(v===5){ for(var j=0;j<18;j++) s.delete(j) } }); log(o.join()); try{ m.forEach(5); log('no') }catch(e){ log(e instanceof TypeError) } try{ new Set().forEach(); log('no') }catch(e){ log(e instanceof TypeError) }""" "1atruetrue,2btruetrue,0,1,2,3,4,5,18,19,true,true"
    c "iterators-builtin" "map-storage-after-many-deletes" """var m=new Map(); for(var i=0;i<40;i++) m.set('s'+i,i); for(var i=0;i<40;i+=2) m.delete('s'+i); log(m.size+':'+m.get('s1')+':'+m.get('s2')+':'+m.has('s39')); for(var i=0;i<10;i++) m.set('s'+i,-i); log(m.size+':'+m.get('s2')+':'+m.get('s3')); log([...m.keys()].slice(0,6).join()); var ks=[]; for(var i=0;i<30;i++) ks.push({i:i}); var w=new Map(); ks.forEach(function(k,i){ w.set(k,i) }); for(var i=0;i<25;i++) w.delete(ks[i]); log(w.size+':'+w.get(ks[27])+':'+w.has(ks[3])); w.set(ks[3],'back'); log(w.get(ks[3])+':'+[...w.values()].join())""" "20:1:undefined:true,25:-2:-3,s1,s3,s5,s7,s9,s11,5:27:false,back:25,26,27,28,29,back"
    c "iterators-builtin" "set-storage-after-many-deletes" """var s=new Set(); for(var i=0;i<30;i++) s.add('v'+i); for(var i=0;i<30;i++) if(i%3) s.delete('v'+i); log(s.size+':'+s.has('v3')+':'+s.has('v4')); log([...s].join()); s.add('v4'); s.add('v3'); log([...s].slice(-2).join()+':'+s.size); log(s.delete('nope')+':'+s.delete('v0')+':'+s.size); var n=new Set([NaN,0]); log(n.has(NaN)+':'+n.has(-0)+':'+n.size); n.delete(NaN); log(n.has(NaN)+':'+n.size)""" "10:true:false,v0,v3,v6,v9,v12,v15,v18,v21,v24,v27,v27,v4:11,false:true:10,true:true:2,false:1"
    c "iterators-builtin" "map-size-descriptor" """var d=Object.getOwnPropertyDescriptor(Map.prototype,'size'); log([typeof d.get,typeof d.set,d.enumerable,d.configurable].join()); var m=new Map(); m.size=5; log(m.size); m.set(1,1); m.set(2,2); m.delete(1); log(m.size); log(Object.getOwnPropertyNames(m).length+':'+JSON.stringify(m)+':'+JSON.stringify(new Set([1]))); log(Object.prototype.toString.call(m)+Object.prototype.toString.call(new Set())); log(Object.getOwnPropertyDescriptor(Set.prototype,'size').get.name)""" "function,undefined,false,true,0,1,0:{}:{},[object Map][object Set],get size"
    c "iterators-builtin" "map-iter-prototypes" """var mi=Object.getPrototypeOf(new Map().keys()), si=Object.getPrototypeOf(new Set().values()); log(mi===si); log(Object.getOwnPropertyNames(mi).join()+'|'+Object.getOwnPropertyNames(si).join()); log(mi[Symbol.toStringTag]+'|'+si[Symbol.toStringTag]); log(mi.hasOwnProperty(Symbol.iterator)+':'+si.hasOwnProperty(Symbol.iterator)); log(Object.getPrototypeOf(new Map().entries())===mi); log(Object.getPrototypeOf(new Set().entries())===si); log(Map.prototype.entries.name+':'+Set.prototype.values.name+':'+Map.prototype.keys.name+':'+mi.next.name); log(Map.prototype.keys===Map.prototype.values)""" "false,next|next,Map Iterator|Set Iterator,false:false,true,true,entries:values:keys:next,false"
    c "iterators-builtin" "map-iter-patched-next-observed" """var mi=Object.getPrototypeOf(new Map().keys()); var orig=mi.next; var n=0; mi.next=function(){ n++; return orig.call(this) }; var m=new Map([[1,2],[3,4]]); var o=[]; for(var [k,v] of m) o.push(k+v); log(o.join()+':'+n); n=0; log([...m.keys()].join()+':'+n); mi.next=orig; n=0; for(var e of m){} log(n); var si=Object.getPrototypeOf(new Set().values()); var so=si.next; si.next=function(){ n++; return so.call(this) }; log([...new Set([1,2])].join()+':'+n); si.next=so; n=0; log(Array.from(new Set([7])).join()+':'+n)""" "3,7:3,1,3:3,0,1,2:3,7:0"
    c "iterators-builtin" "map-ctor-sources" """var m=new Map([[1,'a'],[2,'b']]); var c=new Map(m); c.set(3,'c'); log(m.size+':'+c.size+':'+c.get(1)); log(new Map(m.entries()).size); function* g(){ yield ['x',1]; yield ['y',2] } log([...new Map(g())].join('|')); log(new Map(null).size+':'+new Map(undefined).size+':'+new Set(null).size); try{ new Map(5); log('no') }catch(e){ log(e instanceof TypeError) } try{ new Map([1]); log('no') }catch(e){ log(e instanceof TypeError) } try{ new Set(5); log('no') }catch(e){ log(e instanceof TypeError) } log(new Set([1,,2]).size+':'+new Set(new Set([1,2]).values()).size+':'+[...new Set('a\u{1F600}a')].length)""" "2:3:a,2,x,1|y,2,0:0:0,true,true,true,3:2:2"
    c "iterators-builtin" "map-ctor-adder-lookup" """var calls=[]; class M extends Map{ set(k,v){ calls.push('s'+k); return super.set(k,v) } } var m=new M([[1,2],[3,4]]); log(calls.join()+':'+m.size); class S extends Set{ add(v){ calls.push('a'+v); return super.add(v) } } var s=new S([5,5,6]); log(calls.join()+':'+s.size); var orig=Set.prototype.add; Set.prototype.add=5; try{ new Set([1]); log('no') }catch(e){ log(e instanceof TypeError) } log(new Set().size); Set.prototype.add=orig; var ms=Map.prototype.set; var gets=0; var orig2=function(k,v){ return this }; Object.defineProperty(Map.prototype,'set',{get(){ gets++; return orig2 },configurable:true}); new Map([[1,1],[2,2]]); Object.defineProperty(Map.prototype,'set',{value:ms,writable:true,configurable:true}); log(gets+':'+new Map([[1,1]]).size)"""  "s1,s3:2,s1,s3,a5,a5,a6:2,true,0,1:1"
    c "iterators-builtin" "weak-ctor-protocol" """var k1={}, k2={}; var closed=0; var seen=[]; var orig=WeakMap.prototype.set; WeakMap.prototype.set=function(k,v){ seen.push(v); return orig.call(this,k,v) }; var w=new WeakMap([[k1,'a'],[k2,'b']]); WeakMap.prototype.set=orig; log(seen.join()+':'+w.get(k1)+':'+w.has(k2)); var it={ [Symbol.iterator](){ return { next(){ return {value:5,done:false} }, return(){ closed++; return {} } } } }; try{ new WeakMap(it); log('no') }catch(e){ log(e instanceof TypeError) } log(closed); var oa=WeakSet.prototype.add; WeakSet.prototype.add=function(v){ throw new Error('wadd') }; var it2={ [Symbol.iterator](){ return { next(){ return {value:k1,done:false} }, return(){ closed++; return {} } } } }; try{ new WeakSet(it2); log('no') }catch(e){ log(e.message) } WeakSet.prototype.add=oa; log(closed); function* g(){ yield k1; yield k2 } var ws=new WeakSet(g()); log(ws.has(k1)+':'+ws.has(k2)+':'+ws.has({})); log(new WeakMap(new Map([[k1,1]])).get(k1))""" "a,b:a:true,true,1,wadd,2,true:true:false,1"
    c "iterators-builtin" "close-return-throws-keeps-original" """var it={ [Symbol.iterator](){ return { next(){ return {value:1,done:false} }, return(){ throw new Error('ret') } } } }; try{ for(var x of it){ throw new Error('body') } }catch(e){ log(e.message) } try{ for(var x of it){ break } log('no') }catch(e){ log(e.message) } try{ Array.from(it,function(){ throw new Error('mapper') }) }catch(e){ log(e.message) } try{ new Map(it) }catch(e){ log(e instanceof TypeError) } try{ var [a]=it; log('no') }catch(e){ log(e.message) } var it3={ [Symbol.iterator](){ var r={ next(){ return {value:1,done:false} } }; Object.defineProperty(r,'return',{ get:function(){ throw new Error('getter') } }); return r } }; try{ for(var x of it3){ throw new Error('body2') } }catch(e){ log(e.message) }""" "body,ret,mapper,true,ret,body2"
    c "iterators-builtin" "close-return-result-checked" """var it={ [Symbol.iterator](){ return { next(){ return {value:1,done:false} }, return(){ return 5 } } } }; try{ for(var x of it){ break } log('no') }catch(e){ log(e instanceof TypeError) } try{ for(var x of it){ throw new Error('body') } }catch(e){ log(e.message) } var n=0; var it2={ [Symbol.iterator](){ return { next(){ return {value:1,done:false} }, return:null } } }; for(var x of it2){ n++; break } log(n); var done={ [Symbol.iterator](){ return { next(){ return {done:true} }, return(){ n=99; return {} } } } }; for(var x of done){} var [z]=done; log(n+':'+z)""" "true,body,1,1:undefined"
    c "iterators-builtin" "string-iter-details" """var it='a\u{1F600}'[Symbol.iterator](); var r=[]; var s=it.next(); while(!s.done){ r.push(s.value.length); s=it.next() } log(r.join()); log(JSON.stringify(it.next())); var sip=Object.getPrototypeOf(it); log(Object.getOwnPropertyNames(sip).join()+':'+sip.hasOwnProperty(Symbol.iterator)+':'+String.prototype[Symbol.iterator].name); try{ sip.next.call('abc'); log('no') }catch(e){ log(e instanceof TypeError) } try{ String.prototype[Symbol.iterator].call(null); log('no') }catch(e){ log(e instanceof TypeError) } log([...String.prototype[Symbol.iterator].call(123)].join('|')); log(Array.from('a\u{1F600}b',function(c,i){ return i+':'+c.length }).join()); function f(){ return arguments.length } log(f(...'x\u{1F600}')); var d=Object.getOwnPropertyDescriptor(String.prototype,Symbol.iterator); log([d.writable,d.enumerable,d.configurable].join())""" "1,2,{\"done\":true},next:false:[Symbol.iterator],true,true,1|2|3,0:1,1:2,2:1,2,true,false,true"
    c "iterators-builtin" "string-iter-patched-next" """var sip=Object.getPrototypeOf(''[Symbol.iterator]()); var orig=sip.next; var n=0; sip.next=function(){ n++; return orig.call(this) }; var o=[]; for(var c of 'ab') o.push(c); log(o.join()+':'+n); n=0; var [p,q]='xyz'; log(p+q+':'+n); n=0; log(Array.from('ab').join()+[...'cd'].join()+':'+n); sip.next=orig; n=0; for(var c of 'ab'){} log(n); var gets=0; var so=String.prototype[Symbol.iterator]; Object.defineProperty(String.prototype,Symbol.iterator,{get(){ gets++; return so },configurable:true}); log([...'ab'].length+':'+gets); Object.defineProperty(String.prototype,Symbol.iterator,{value:so,writable:true,configurable:true}); gets=0; log([...'ab'].length+':'+gets)""" "a,b:3,xy:2,a,bc,d:6,0,2:1,2:0"
    c "iterators-builtin" "matchall-details" """var re=/(\d)(x?)/g; re.lastIndex=0; var it='1x2'.matchAll(re); log(re.lastIndex); var a=it.next().value; log(a[0]+':'+a[1]+':'+a[2]+':'+a.index+':'+a.input); var b=it.next().value; log(b[0]+':'+b[2]+':'+b.index); log(it.next().done+':'+it.next().done+':'+re.lastIndex); log([...'abc'.matchAll(/x*/g)].length); log([...'a.b'.matchAll('.')].length); log([...'aXbX'.matchAll('X')].map(function(m){ return m.index }).join()); var rip=Object.getPrototypeOf(''.matchAll(/a/g)); log(Object.getOwnPropertyNames(rip).join()+':'+rip[Symbol.toStringTag]); try{ rip.next.call({}); log('no') }catch(e){ log(e instanceof TypeError) } try{ ''.matchAll.call(null,/a/g); log('no') }catch(e){ log(e instanceof TypeError) } log(typeof Symbol.matchAll+':'+String.prototype.matchAll.name+':'+RegExp.prototype[Symbol.matchAll].name)""" "0,1x:1:x:0:1x2,2::2,true:true:0,4,3,1,3,next:RegExp String Iterator,true,true,symbol:matchAll:[Symbol.matchAll]"
    c "iterators-builtin" "matchall-custom-matcher" """var o={ [Symbol.matchAll](s){ return 'custom:'+s } }; log('abc'.matchAll(o)); var re=/b/g; re[Symbol.matchAll]=function(s){ return 'own:'+s }; log('abc'.matchAll(re)); var it=/a/[Symbol.matchAll]('aaa'); var r=it.next(); log(r.value[0]+':'+r.value.index+':'+it.next().done); log([...'x1y22'.matchAll(/\d+/g)].map(function(m){ return m[0]+'@'+m.index }).join())""" "custom:abc,own:abc,a:0:true,1@1,22@3"
    c "iterators-builtin" "from-entries-iterables" """log(JSON.stringify(Object.fromEntries([['a',1],['b',2]]))); log(JSON.stringify(Object.fromEntries(new Map([['x',1],['y',{z:2}]])))); function* g(){ yield ['p',1]; yield ['q',2] } log(JSON.stringify(Object.fromEntries(g()))); log(JSON.stringify(Object.fromEntries(new Set([['k','v']])))); var closed=0; var it={ [Symbol.iterator](){ return { next(){ return {value:7,done:false} }, return(){ closed++; return {} } } } }; try{ Object.fromEntries(it); log('no') }catch(e){ log(e instanceof TypeError) } log(closed); try{ Object.fromEntries(null); log('no') }catch(e){ log(e instanceof TypeError) } try{ Object.fromEntries({}); log('no') }catch(e){ log(e instanceof TypeError) } var s=Symbol('s'); var o=Object.fromEntries([[s,1],[1,2]]); log(o[s]+':'+o[1]+':'+Object.keys(o).join()); log(Object.keys(Object.fromEntries(Object.entries({b:1,a:2}))).join())""" "{\"a\":1,\"b\":2},{\"x\":1,\"y\":{\"z\":2}},{\"p\":1,\"q\":2},{\"k\":\"v\"},true,1,true,true,1:2:1,b,a"
    c "iterators-builtin" "not-iterable-throws" """function t(f){ try{ f(); log('no') }catch(e){ log(e instanceof TypeError) } } t(function(){ [...{}] }); t(function(){ [...5] }); t(function(){ var f=function(){}; f(...undefined) }); t(function(){ var [a]=undefined }); t(function(){ var [a]=null }); t(function(){ var [a]=5 }); t(function(){ var [a]={length:1,0:'x'} }); t(function(){ for(var x of true){} }); t(function(){ Array.from(null) }); t(function(){ new Set({}) }); t(function(){ var a; [a]=Symbol() }); t(function(){ for(var x of { [Symbol.iterator]: 5 }){} }); t(function(){ for(var x of { [Symbol.iterator](){ return 5 } }){} })""" "true,true,true,true,true,true,true,true,true,true,true,true,true"
    c "iterators-builtin" "array-from-sources" """log(Array.from({length:2,0:'a',1:'b'}).join()); log(Array.from(new Map([[1,2]]).keys()).join()+Array.from(new Set([3,4])).join()); log(Array.from([1,,3]).length+':'+(1 in Array.from([1,,3]))); log(Array.from(5).length+':'+Array.from(true).length+':'+Array.from({}).length); log(Array.from('ab',function(c,i){ return c+i+this.k },{k:'!'}).join()); function* g(){ yield 1; yield 2 } log(Array.from(g(),function(x){ return x*2 }).join()); log(Array.from([1,2].entries()).join('|')); log(Array.from({length:3},function(v,i){ return i*i }).join())""" "a,b,13,4,3:true,0:0:0,a0!,b1!,2,4,0,1|1,2,0,1,4"
    c "iterators-builtin" "generator-iterator-prototype" """function* g(){ yield 1 } var it=g(); log(it[Symbol.iterator]()===it); var gp=Object.getPrototypeOf(g).prototype; log(gp.hasOwnProperty(Symbol.iterator)+':'+gp.hasOwnProperty('next')+':'+gp[Symbol.toStringTag]); log(Object.getPrototypeOf(gp)===Object.getPrototypeOf(Object.getPrototypeOf([].values()))); log(Object.prototype.toString.call(it)); var ip=Object.getPrototypeOf(gp); ip.myHelper=function(){ return 'h' }; log([].values().myHelper()+new Map().keys().myHelper()+''[Symbol.iterator]().myHelper()+it.myHelper()+''.matchAll(/a/g).myHelper()); delete ip.myHelper""" "true,false:true:Generator,true,[object Generator],hhhhh"
    c "iterators-builtin" "iter-result-and-tostring" """log(Object.prototype.toString.call(new Map())+Object.prototype.toString.call(new Set())+Object.prototype.toString.call([].keys())+Object.prototype.toString.call(new Map().values())+Object.prototype.toString.call(new Set().entries())+Object.prototype.toString.call(''[Symbol.iterator]())); var o={ [Symbol.toStringTag]:'Mine' }; log(Object.prototype.toString.call(o)+String(o)); log(Object.prototype.toString.call({ [Symbol.toStringTag]: 5 })); function K(){} Object.defineProperty(K.prototype,Symbol.toStringTag,{ get:function(){ return 'KK' } }); log(Object.prototype.toString.call(new K())); log(Object.prototype.toString.call([])+Object.prototype.toString.call(null)+Object.prototype.toString.call(function(){}))""" "[object Map][object Set][object Array Iterator][object Map Iterator][object Set Iterator][object String Iterator],[object Mine][object Mine],[object Object],[object KK],[object Array][object Null][object Function]"
    c "iterators-builtin" "map-iter-break-and-reuse" """var m=new Map([['a',1],['b',2],['c',3]]); var it=m.entries(); for(var [k,v] of it){ if(k==='a') break } log(it.next().value.join()); var o=[]; for(var [k,v] of it) o.push(k); log(o.join()); log(it.next().done); for(var x of it) o.push('never'); log(o.length); var s=new Set(['p','q']); var si=s.entries(); var [first]=si; log(first.join()+':'+si.next().value.join()); var [h,...rest]=m.keys(); log(h+':'+rest.join()); var [[k1,v1],[k2]]=m; log(k1+v1+k2)""" "b,2,c,true,1,p,p:q,q,a:b,c,a1b"
    // baseline: Promise.all / race / allSettled read their argument as an array-like instead of iterating it (BrowserPromiseRuntime)
    x "iterators-builtin" "promise-all-iterables" """Promise.all(new Set([1,Promise.resolve(2)])).then(function(v){ log(v.join()) }); Promise.all(new Map([[1,2]]).values()).then(function(v){ log(v.join()) }); Promise.race([3,4].values()).then(function(v){ log(v) }); function* g(){ yield 5; yield Promise.resolve(6) } Promise.allSettled(g()).then(function(v){ log(v.length+v[1].status) })""" "1,2,2,3,2fulfilled"
    c "iterators-builtin" "gc-map-iter-with-deletes" """var m=new Map(); for(var i=0;i<50;i++) m.set('k'+i,{v:i}); var s=0; for(var [k,v] of m){ gc(); s+=v.v; if(v.v%3===0) m.delete(k); if(v.v===20) m.set('late',{v:1000}) } log(s+':'+m.size); var o=[]; m.forEach(function(v,k){ gc(); if(o.length<3) o.push(k) }); log(o.join())""" "2225:34,k1,k2,k4"
    c "iterators-builtin" "gc-set-iter-compaction" """var s=new Set(); for(var i=0;i<40;i++) s.add({n:i}); var it=s.values(); var t=0; var r=it.next(); while(!r.done){ gc(); t+=r.value.n; if(r.value.n===10){ var d=[...s].slice(0,10); d.forEach(function(x){ s.delete(x) }) } r=it.next() } log(t+':'+s.size); var e=s.entries(); gc(); var p=e.next().value; log(p[0].n+':'+(p[0]===p[1]))""" "780:30,10:true"
    c "iterators-builtin" "gc-array-iter-kinds" """var a=[]; for(var i=0;i<30;i++) a.push({v:i}); var it=a.entries(); var s=0; var r=it.next(); while(!r.done){ gc(); s+=r.value[0]+r.value[1].v; r=it.next() } log(s); var k=0; for(var x of a.keys()){ gc(); k+=x } var v=0; for(var y of a.values()){ gc(); v+=y.v } log(k+':'+v); var bytes=new Uint8Array([1,2,3]); var w=0; for(var [i2,z] of bytes.entries()){ gc(); w+=i2*z } log(w)""" "870,435:435,8"
    c "iterators-builtin" "gc-string-and-matchall-iter" """var str=''; for(var i=0;i<20;i++) str+='a\u{1F600}'+i; var n=0, units=0; for(var c of str){ gc(); n++; units+=c.length } log(n+':'+units); var it=str[Symbol.iterator](); gc(); log(it.next().value+it.next().value.length); var ms=[]; for(var m of str.matchAll(/\d+/g)){ gc(); ms.push(m[0]) } log(ms.length+':'+ms.slice(-2).join()); var [p,q,...rest]=str; gc(); log(p+q.length+':'+rest.length)""" "70:90,a2,20:18,19,a2:68"
    c "iterators-builtin" "gc-ctor-from-generators" """function* pairs(){ for(var i=0;i<25;i++){ gc(); yield ['k'+i,{v:i}] } } var m=new Map(pairs()); gc(); log(m.size+':'+m.get('k24').v); function* vals(){ for(var i=0;i<25;i++){ gc(); yield 'v'+(i%5) } } var s=new Set(vals()); log(s.size+':'+[...s].join()); var o=Object.fromEntries(pairs()); gc(); log(Object.keys(o).length+':'+o.k7.v); var a=Array.from(pairs(),function(p){ gc(); return p[1].v }); log(a.length+':'+a[24]); var ks=[]; for(var i=0;i<12;i++) ks.push({}); var wm=new WeakMap(ks.map(function(k,i){ gc(); return [k,i] })); gc(); log(wm.get(ks[11])+':'+new WeakSet(ks).has(ks[3]))""" "25:24,5:v0,v1,v2,v3,v4,25:7,25:24,11:true"
    c "iterators-builtin" "gc-pristine-loop-many-entries" """var a=[1,2,3]; var s=0; for(var i=0;i<300;i++){ for(var x of a){ s+=x } if(i%50===0) gc(); var b=[...a,i]; var [p,q]=b; s+=p+q } log(s); var orig=Array.prototype[Symbol.iterator]; var n=0; Array.prototype[Symbol.iterator]=function(){ n++; return orig.call(this) }; gc(); for(var j=0;j<5;j++){ for(var y of a){ s+=y } } Array.prototype[Symbol.iterator]=orig; gc(); for(var y of a){ s+=y } log(s+':'+n)""" "2700,2736:5"

    // ---- async functions ----
    c "async" "return-resolves" """async function f(){return 5} f().then(function(v){log('v'+v)})""" "v5"
    c "async" "throw-rejects" """async function f(){throw 'bad'} f().then(null,function(e){log('rej '+e)})""" "rej bad"
    c "async" "await-non-promise" """async function f(){var x=await 3; log('x='+x); return x+1} f().then(function(v){log(v)})""" "x=3,4"
    c "async" "await-resolved-promise" """async function f(){var x=await Promise.resolve('p'); log(x)} f()""" "p"
    c "async" "await-in-array-destructuring-assignment" """(async function(){ var a, o={}; [a, o.b] = await Promise.resolve().then(function(){return [5, 6];}); log('a'+a+o.b); })(); log('sync')""" "sync,a56"
    c "async" "await-in-object-destructuring-assignment" """(async function(){ let a, k; ({a, b:{r:k}} = await Promise.all([1, Promise.resolve(2)]).then(function(v){return {a:v[0], b:{r:v[1]}};})); log('a'+a+k); })(); log('sync')""" "sync,a12"
    c "sent-values" "yield-in-destructuring-assignment" """function* g(){ var a, b; [a, b] = yield 1; log(a+'-'+b); } var it=g(); it.next(); it.next([3, 4])""" "3-4"
    c "async" "await-in-destructuring-assignment-default" """async function f(){ var a, b; [a = await Promise.resolve(5), b = 2] = []; log('a'+a+b); } f(); log('sync')""" "sync,a52"
    c "async" "await-in-destructuring-assignment-computed-key-and-default" """async function f(){ var x, y; ({[await Promise.resolve('k')]: x, y = await Promise.resolve(7)} = {k: 1}); log('r'+x+y); } f(); log('sync')""" "sync,r17"
    c "async" "await-in-destructuring-assignment-member-target-and-rest" """async function f(){ var o = {}; [o[await Promise.resolve('p')], ...o[await Promise.resolve('r')]] = [1, 2, 3]; log(o.p+':'+o.r.join('')); } f().then(function(){ log('done') }); log('sync')""" "sync,1:23,done"
    c "async" "await-default-in-for-of-head-pattern" """async function f(){ var a, out = []; for ([a = await Promise.resolve(8)] of [[], [1]]) out.push(a); log(out.join(',')); } f(); log('sync')""" "sync,8,1"
    c "sent-values" "yield-in-destructuring-assignment-defaults-and-keys" """function* g(){ var a, b, c; [a = yield 'd1', {[yield 'k']: b, c: [c = yield 'd2'] = []}] = [undefined, {q: 9}]; log(a+'-'+b+'-'+c); } var it = g(); log(it.next().value); log(it.next(3).value); log(it.next('q').value); it.next(4)""" "d1,k,d2,3-9-4"
    c "sent-values" "yield-in-nested-destructuring-assignment-defaults" """function* g(){ var a, b, c; ({ a, b: [b = yield 'b'] = [], c = yield 'c' } = { a: 1 }); return a+'/'+b+'/'+c; } var it = g(); log(it.next().value); log(it.next(2).value); log(it.next(3).value)""" "b,c,1/2/3"
    c "plain-expr" "destructuring-assignment-object-evaluation-order" """var src = { get a(){ log('get a'); return undefined; }, get b(){ log('get b'); return 2; } }; var tgt = { set x(v){ log('set x '+v); }, set y(v){ log('set y '+v); } }; function k(n){ log('key '+n); return n; } function t(){ log('target'); return tgt; } function d(){ log('default'); return 1; } var r = ({ [k('a')]: t().x = d(), [k('b')]: t().y = d() } = src); log(r === src)""" "key a,target,get a,default,set x 1,key b,target,get b,set y 2,true"
    c "plain-expr" "destructuring-assignment-object-rest-excludes-keys" """var k = 'x', a, b, r, count = 0; ({ [k]: a, y: b, ...r } = { x: 1, y: 2, z: 3, w: 4 }); log(a+','+b+','+Object.keys(r).join('+')); var o2 = {}; ({ x: a, ...o2.rest } = { x: 1, q: 2 }); log(Object.keys(o2.rest).join('+'))""" "1,2,z+w,q"
    c "plain-expr" "destructuring-assignment-value-and-positions" """var a, b, c, s = [1, 2]; var v = [a, b] = s; log(v === s); log(([c] = [7], c)); var x = 0; for ([x] = [1]; x < 3; [x] = [x + 1]) log('x'+x); function f(n){ var p, q; [p, q = n > 0 ? f(n - 1) : 'z'] = [n]; return p + q; } log(f(3))""" "true,7,x1,x2,3210z"
    c "plain-expr" "destructuring-assignment-leaves-no-global-names" """var a, r; ({ a, ...r } = { a: 1, b: 2 }); [a, ...r] = [1, 2]; for ([a] of [[1]]); log(Object.getOwnPropertyNames(globalThis).filter(function(n){ return n.indexOf('%') >= 0 || n.indexOf('$bc$') >= 0 }).length)""" "0"
    c "plain-expr" "for-in-of-heads-with-assignment-patterns" """var a, b, out = []; for ([a, b] of [[1, 2], [3, 4]]) out.push(a + b); for ({ a, b = 9 } of [{ a: 5 }]) out.push(a + b); for ([a] in { pq: 1 }) out.push(a); var o = {}; for (o.k in { p: 1, q: 2 }) out.push(o.k); for (o['v'] of [5]) out.push(o.v); log(out.join(','))""" "3,7,14,p,p,q,5"
    x "plain-expr" "destructuring-object-rest-reads-named-getter-once" """var count = 0, a, r; ({ a, ...r } = { get a(){ count++; return 1; }, b: 2 }); var { a: a2, ...r2 } = { get a(){ count++; return 1; }, c: 3 }; log(count+':'+Object.keys(r).join('')+Object.keys(r2).join(''))""" "2:bc"
    x "iter-protocol" "destructuring-assignment-steps-iterator-per-element" """var it = { [Symbol.iterator](){ var i = 0; return { next(){ log('next '+i); return i < 2 ? { value: i++ === 0 ? undefined : 5, done: false } : { done: true, value: undefined }; }, return(){ log('return'); return {}; } }; } }; var o = { set p(v){ log('set p '+v); } }; function t(){ log('target'); return o; } function d(){ log('default'); return 1; } var a, b; [t().p = d(), b] = it; log('b '+b)""" "target,next 0,default,set p 1,next 1,return,b 5"
    c "async" "await-rejected-caught" """async function f(){try{await Promise.reject('no')}catch(e){log('caught '+e)}} f()""" "caught no"
    c "async" "sequential-awaits" """async function f(){var a=await 1; var b=await (a+1); var c=await (b+1); log(a+'+'+b+'+'+c)} f()""" "1+2+3"
    c "async" "await-in-finally" """async function f(){try{await 1; log('try')}finally{await 2; log('fin')} return 'r'} f().then(log)""" "try,fin,r"
    c "async" "await-in-catch" """async function f(){try{throw 'e'}catch(x){var y=await 'in-catch'; log(x+':'+y)}} f()""" "e:in-catch"
    c "async" "await-in-call-args" """function g(a,b,c){return a+'/'+b+'/'+c} async function f(){log(g('a', await 'B', 'c'))} f()""" "a/B/c"
    c "async" "await-in-binary-operands" """async function f(){var r=(await 1)+(await 2)*(await 3); log(r)} f()""" "7"
    c "async" "await-in-for-loop" """async function f(){var s=0; for(var i=0;i<3;i++){ s+=await i } log(s)} f()""" "3"
    c "async" "await-in-condition" """async function f(x){ if(await x){ log('yes') } else { log('no') } } f(0)""" "no"
    c "async" "await-thenable" """async function f(){var v=await {then(res){res('thenable')}}; log(v)} f()""" "thenable"
    c "async" "await-rejecting-thenable" """async function f(){try{ await {then(res,rej){rej('tr')}} }catch(e){log('caught '+e)}} f()""" "caught tr"
    c "async" "async-arrow-block" """var f=async (x)=>{ var y=await x; return y*2 }; f(4).then(log)""" "8"
    c "async" "async-arrow-expression" """var f=async x=>x+1; f(1).then(log)""" "2"
    c "async" "async-object-method" """var o={async m(x){ var y=await x; return this.k+y }, k:'K'}; o.m('v').then(log)""" "Kv"
    c "async" "async-class-method" """class A{ constructor(){this.n=1} async m(){ await 0; return this.n } } new A().m().then(log)""" "1"
    c "async" "this-preserved" """var o={n:'obj', f:async function(){ var before=this.n; await 1; return before+this.n }}; o.f().then(log)""" "objobj"
    c "async" "arguments-preserved" """async function f(a,b){ await 1; return a+b+arguments.length } f(1,2,3).then(log)""" "6"
    c "async" "params-and-locals-preserved" """async function f(a){ var x=a*2; var o={k:x}; await 1; x+=1; await 2; return [a,x,o.k].join('+') } f(5).then(log)""" "5+11+10"
    c "async" "closure-captures-across-await" """async function f(){ var fs=[]; for(var i=0;i<3;i++){ await 0; fs.push(function(){return i}) } log(fs.map(function(g){return g()}).join('+')) } f()""" "3+3+3"
    c "async" "return-await" """async function f(){ return await Promise.resolve('ra') } f().then(log)""" "ra"
    c "async" "nested-async-calls" """async function inner(){ await 1; return 'in' } async function outer(){ var v=await inner(); return v+'-out' } outer().then(log)""" "in-out"
    c "async" "await-promise-all" """async function f(){ var r=await Promise.all([1,Promise.resolve(2),(async function(){await 0;return 3})()]); log(r.join('+')) } f()""" "1+2+3"
    c "async" "rest-parameters" """async function f(...r){ await 1; return r.length } f(1,2,3).then(log)""" "3"
    c "async" "default-parameters" """async function f(a,b=a+1){ await 0; return a+b } f(1).then(log)""" "3"
    c "async" "await-in-template" """async function f(){ log(`v=${await 'T'}`) } f()""" "v=T"
    c "async" "return-in-try-await-in-finally" """async function f(){ try{ return 'tr' }finally{ await 1; log('fin') } } f().then(log)""" "fin,tr"
    c "async" "await-in-object-literal" """async function f(){ var o={a:await 1,b:await 2}; log(o.a+o.b) } f()""" "3"
    c "async" "for-of-with-await" """async function f(){ var s=[]; for(var v of [1,2,3]){ s.push(await v*2) } log(s.join('+')) } f()""" "2+4+6"
    c "async" "rejection-from-awaited-propagates" """async function f(){ await Promise.reject('boom'); log('unreachable') } f().catch(function(e){log('rej '+e)})""" "rej boom"
    c "async" "return-in-try-sync-finally" """async function f(){ try{ return 'tr' }finally{ log('fin') } } f().then(log)""" "fin,tr"
    c "async" "return-in-nested-block-sync-finally" """async function f(x){ try{ if(x){ return 'tr' } }finally{ log('fin') } return 'no' } f(1).then(log)""" "fin,tr"
    c "async" "catch-and-rethrow-after-await" """async function f(){ try{ await 1; throw 'a' }catch(e){ await 2; throw e+'b' } } f().catch(log)""" "ab"

    // ---- microtask ordering ----
    c "ordering" "two-async-interleave" """async function a(){ log('a1'); await 0; log('a2'); await 0; log('a3') } async function b(){ log('b1'); await 0; log('b2'); await 0; log('b3') } a(); b(); log('sync')""" "a1,b1,sync,a2,b2,a3,b3"
    c "ordering" "await-resolved-still-yields" """async function f(){ log('f1'); await Promise.resolve(); log('f2') } f(); log('after')""" "f1,after,f2"
    c "ordering" "await-vs-then-order" """async function f(){ await 0; log('await') } f(); Promise.resolve().then(function(){ log('then1') }).then(function(){log('then2')})""" "await,then1,then2"
    c "ordering" "await-promise-vs-reaction" """var p=Promise.resolve(); async function f(){ await p; log('A') } f(); p.then(function(){log('B')})""" "A,B"
    c "ordering" "async-return-promise-extra-ticks" """async function f(){ return Promise.resolve('x') } f().then(function(){log('f')}); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,2,f,3"
    c "ordering" "await-non-promise-one-tick" """async function f(){ await 1; log('f') } f(); Promise.resolve().then(function(){log('t')})""" "f,t"
    c "ordering" "sync-prefix-runs-eagerly" """async function f(){ log('s1'); await 0; log('s2') } log('before'); f(); log('after')""" "before,s1,after,s2"
    c "ordering" "rejected-async-vs-then" """async function f(){ throw 'x' } f().catch(function(e){log('c')}); Promise.resolve().then(function(){log('t')})""" "c,t"
    c "ordering" "await-thenable-takes-extra-tick" """async function f(){ await {then(r){r(1)}}; log('thenable') } f(); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,thenable,2,3"
    c "ordering" "three-asyncs-round-robin" """async function w(n){ for(var i=0;i<2;i++){ log(n+i); await 0 } } w('a'); w('b'); w('c')""" "a0,b0,c0,a1,b1,c1"

    // ---- shadowed / interfered globals ----
    c "shadowed" "local-Promise-binding" """function main(){ var Promise={}; async function f(){ var x=await 5; log('x='+x); return x } f().then(function(v){log('then '+v)}) } main()""" "x=5,then 5"
    c "shadowed" "global-Promise-replaced-after-define" """async function f(){ await 1; log('a'); return 'ret' } var Orig=Promise; globalThis.Promise=function(){ log('FAKE') }; var p=f(); globalThis.Promise=Orig; p.then(log)""" "a,ret"
    c "shadowed" "Promise-resolve-patched" """var oldResolve=Promise.resolve; Promise.resolve=function(){ log('hijack'); return oldResolve.apply(this,arguments) }; async function f(){ await 1; log('ok') } f()""" "ok"
    c "shadowed" "Promise-prototype-then-patched" """var origThen=Promise.prototype.then; Promise.prototype.then=function(){ log('then-hijack'); return origThen.apply(this,arguments) }; async function f(){ await 1; log('ok') } f()""" "ok"
    c "shadowed" "generator-unaffected-by-array-iterator" """function* g(){ yield 1; yield 2 } var saved=Array.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=function(){ log('arr-iter'); return saved.call(this) }; log(all(g()))""" "1+2"
    c "shadowed" "yield-star-array-uses-patched-iterator" """var saved=Array.prototype[Symbol.iterator]; Array.prototype[Symbol.iterator]=function(){ log('arr-iter'); var i=0, self=this; return {next(){return i<self.length?{value:self[i++]*10,done:false}:{value:undefined,done:true}}}}; function* g(){ yield* [1,2] } log(all(g()))""" "arr-iter,10+20"
    c "shadowed" "generator-next-patched-direct-call" """var GP=Object.getPrototypeOf(function*(){}).prototype; var orig=GP.next; GP.next=function(v){ log('patched'); return orig.call(this,v) }; function* g(){yield 1} var it=g(); it.next()""" "patched"
    c "shadowed" "for-of-uses-patched-next" """var GP=Object.getPrototypeOf(function*(){}).prototype; var orig=GP.next; GP.next=function(v){ log('patched'); return orig.call(this,v) }; function* g(){yield 1} for(var v of g()){ log('v'+v) }""" "patched,v1,patched"












    // ---- stage S4: await on activations (expectations from Node) ----
    c "mixed" "await-in-for-of-over-generator" """function* g(){ yield 1; yield 2; yield 3 } async function f(){ var s=[]; for(var v of g()){ s.push(await v*10) } return s.join('+') } f().then(log)""" "10+20+30"
    c "mixed" "for-of-generator-break-closes-after-await" """function* g(){ try{ yield 1; yield 2; yield 3 }finally{ log('closed') } } async function f(){ for(var v of g()){ await 0; if(v==2) break } log('done') } f()""" "closed,done"
    c "mixed" "generator-driven-inside-async" """function* gen(){ var x = yield 1; yield x*2 } async function f(){ var it=gen(); var a=it.next().value; var b=await Promise.resolve(5); var c=it.next(b).value; return a+':'+c } f().then(log); function* g2(){ yield* [1,2] } log(all(g2()))""" "1+2,1:10"
    c "mixed" "coroutine-runner-over-generator-of-promises" """function* tasks(){ var a = yield Promise.resolve(1); var b = yield new Promise(function(r){ r(a+1) }); return a+b } async function run(it){ var s=it.next(); while(!s.done){ s=it.next(await s.value) } return s.value } run(tasks()).then(log)""" "3"
    c "mixed" "yield-star-and-await-interleaved" """function* inner(){ yield 'i1'; yield 'i2' } function* outer(){ yield* inner(); yield 'o' } async function f(){ var o=[]; for(var v of outer()){ o.push(v); await null } return o.join('+') } f().then(log); log(all(outer()))""" "i1+i2+o,i1+i2+o"
    c "mixed" "async-function-inside-generator-body" """function* g(){ var f=async function(x){ await 0; return x*2 }; yield f(1); yield f(2) } var it=g(); Promise.all([it.next().value, it.next().value]).then(function(r){ log(r.join('+')) })""" "2+4"
    c "async" "nested-try-catch-finally-return-throw" """async function f(n){ try{ try{ await 0; if(n==1) return 'r1'; if(n==2) throw 't2'; await 0 }catch(e){ log('c '+e); await 0; if(n==2) return 'rc' }finally{ log('if'+n); await 0 } return 'tail' }finally{ log('of'+n) } } f(0).then(log).then(function(){ return f(1) }).then(log).then(function(){ return f(2) }).then(log)""" "if0,of0,tail,if1,of1,r1,c t2,if2,of2,rc"
    c "async" "throw-through-finally-with-await-rejects" """async function f(){ try{ try{ await 0; throw 'x' }finally{ await 0; log('fin1') } }finally{ log('fin2') } } f().catch(function(e){ log('rej '+e) })""" "fin1,fin2,rej x"
    c "async" "finally-return-overrides-throw-after-await" """async function f(){ try{ await 0; throw 'x' }finally{ await 0; return 'fr' } } f().then(log)""" "fr"
    c "async" "await-in-nested-finally-during-return" """async function f(){ try{ try{ return 'v' }finally{ await 0; log('f1') } }finally{ await 0; log('f2') } } f().then(log)""" "f1,f2,v"
    c "async" "finally-with-await-break-continue-in-loop" """async function f(){ var o=[]; for(var i=0;i<4;i++){ try{ if(i==1) continue; if(i==3) break; o.push('b'+await i) }finally{ o.push('f'+await i) } } log(o.join(',')) } f()""" "b0,f0,f1,b2,f2,f3"
    c "async" "let-loop-closures-across-await" """async function f(){ var fs=[]; for(let i=0;i<3;i++){ await 0; fs.push(function(){ return i }) } var gs=[]; for(const v of ['a','b']){ await 0; gs.push(()=>v) } log(fs.map(function(g){return g()}).join('+')+'|'+gs.map(g=>g()).join('+')) } f()""" "0+1+2|a+b"
    c "async" "deep-async-recursion" """async function d(n){ if(n==0) return 0; return 1 + await d(n-1) } d(100).then(log)""" "100"
    c "async" "many-locals-live-across-await" """async function f(){ var a=1,b=2,c=3,d=4,e=5,g=6,h=7,k=8,l=9,m=10,n=11,o=12,p='s',q=[1,2],r={z:3}; var x=await (a+b); a+=x; var y=await (c+d+e); q.push(y); r.z+=x; await 0; return [a,b,c,d,e,g,h,k,l,m,n,o,p,q.join('|'),r.z].join(',') } f().then(log)""" "4,2,3,4,5,6,7,8,9,10,11,12,s,1|2|12,6"
    c "async" "reentrant-call-from-own-continuation" """async function f(n){ await 0; if(n>0){ var inner=f(n-1); log('spawn'+n); await inner } log('end'+n); return n } f(2).then(function(v){ log('done'+v) })""" "spawn2,spawn1,end0,end1,end2,done2"
    c "async" "concurrent-activations-of-one-function" """async function f(id,p){ var x=id*10; var v=await p; return id+':'+x+':'+v } var r1,r2; var p1=new Promise(function(r){r1=r}), p2=new Promise(function(r){r2=r}); f(1,p1).then(log); f(2,p2).then(log); r2('second'); r1('first')""" "2:20:second,1:10:first"
    c "async" "unhandled-rejection-does-not-stop-others" """if(typeof process!=='undefined') process.on('unhandledRejection', function(){}); async function f(){ await 0; throw 'u' } f(); async function g(){ await 0; await 0; await 0; await 0; log('g still runs') } g()""" "g still runs"
    c "async" "late-catch-on-rejected-async" """async function f(){ await 0; throw 'u' } var p=f(); Promise.resolve().then(function(){}).then(function(){}).then(function(){}).then(function(){ p.catch(function(e){ log('late '+e) }) })""" "late u"
    c "async" "method-this-across-await" """class A{ constructor(){ this.n=1 } async inc(){ this.n+=await 1; await 0; return this.n } } var a=new A(); a.inc().then(function(v){ log(v); return a.inc() }).then(log); var o={k:'K', async m(){ var f=async()=>{ await 0; return this.k }; return (await f())+this.k }}; o.m().then(log)""" "2,KK,3"
    c "async" "static-async-method" """class A{ static async s(x){ return (await x)+'s' } } A.s('q').then(log)""" "qs"
    c "async" "async-arrow-lexical-this-nested" """function Outer(){ this.v='ov'; var self=this; this.run=async()=>{ await 0; var inner=async()=>{ await 0; return this.v }; return (await inner())+(self===this) } } new Outer().run().then(log)""" "ovtrue"
    c "async" "rest-and-default-params-across-await" """async function f(a, b=a+1, ...rest){ await 0; var s=a+b; for(var v of rest){ s+=await v } return s+':'+rest.length } f(1).then(log); f(1,2,3,4).then(log)""" "3:0,10:2"
    c "async" "arguments-in-nested-arrow-across-await" """async function f(){ await 0; var g=()=>arguments.length; await 0; return g()+':'+arguments[1] } f('a','b','c').then(log)""" "3:b"
    c "async" "throw-before-first-await-rejects-not-throws" """async function f(){ throw new Error('early') } try{ var p=f(); log('no-throw'); p.catch(function(e){ log('rej '+e.message) }) }catch(e){ log('threw') }""" "no-throw,rej early"
    c "async" "default-param-throw-rejects" """async function f(a=(function(){ throw 'dflt' })()){ return 1 } try{ f().catch(function(e){ log('rej '+e) }); log('sync-ok') }catch(e){ log('threw '+e) }""" "sync-ok,rej dflt"
    c "async" "sync-throw-inside-callers-try-stays-a-rejection" """async function inner(){ throw 'in' } async function outer(){ try{ await inner() }catch(e){ log('c '+e) } try{ inner().catch(function(e){ log('r '+e) }); log('no sync throw') }catch(e){ log('bad') } await 0; log('end') } outer()""" "c in,no sync throw,r in,end"
    c "async" "await-as-callee-and-arguments" """async function f(){ var r=(await function(x,y){return x+y})(await 3, await 4); log(r) } f()""" "7"
    c "async" "await-in-compound-and-computed-assignment" """async function f(){ var o={n:1}; o.n += await 5; var k=await 'z'; o[k]=(await 21)*2; log(o.n+':'+o.z) } f()""" "6:42"
    c "async" "await-in-switch-while-labeled" """async function f(){ var o=[]; outer: for(var i=0;i<3;i++){ var j=0; while(j<3){ switch(await j){ case 1: if(i==1) continue outer; o.push('one'+i); break; case 2: if(i==2) break outer; default: o.push('d'+i+j) } j++ } } log(o.join(',')) } f()""" "d00,one0,d02,d10,d20,one2"
    c "async" "result-is-intrinsic-promise" """async function f(){ return 1 } var p=f(); log(p instanceof Promise); log(Object.getPrototypeOf(p)===Promise.prototype); log(typeof p.then)""" "true,true,function"
    c "async" "return-pending-promise-adopts" """var res; var inner=new Promise(function(r){res=r}); async function f(){ return inner } f().then(log); Promise.resolve().then(function(){ res('late') })""" "late"
    c "async" "return-thenable-adopts" """async function f(){ return { then(r){ log('then-called'); r('tv') } } } f().then(log); log('sync')""" "sync,then-called,tv"
    c "async" "thenable-getter-read-once" """var n=0; var t={ get then(){ n++; return function(r){ r('g') } } }; async function f(){ var v=await t; log(v+n) } f()""" "g1"
    c "async" "thenable-first-settle-wins" """async function f(){ var v=await { then(res,rej){ res('one'); res('two'); rej('three') } }; log(v) } f()""" "one"
    c "async" "thenable-then-throws" """async function f(){ try{ await { then(){ throw 'tt' } } }catch(e){ log('caught '+e) } var v=await { then(r){ r('ok'); throw 'ignored' } }; log(v) } f()""" "caught tt,ok"
    c "async" "thenable-resolving-with-thenable" """async function f(){ var v=await { then(r){ r({ then(r2){ r2('nested') } }) } }; log(v) } f()""" "nested"
    c "async" "await-function-with-then-property" """function t(){} t.then=function(r){ r('fn-thenable') }; async function f(){ log(await t) } f()""" "fn-thenable"
    c "async" "await-object-with-non-callable-then" """async function f(){ var o={then:5}; var v=await o; log(v===o) } f()""" "true"
    c "async-gc" "gc-pressure-between-suspend-and-resume" """var pending=[]; var out=[]; async function f(id){ var keep={id:id}, arr=[]; for(var i=0;i<4;i++){ arr.push({i:i}); var got=await new Promise(function(r){ pending.push(function(){ r({tag:i}) }) }); arr.push(got) } return keep.id+':'+arr.length+':'+arr[7].tag } f(1).then(function(v){out.push(v)}); f(2).then(function(v){out.push(v)}); function pump(n){ if(n==0){ log(out.join(',')); return } gc(); var junk=[]; for(var j=0;j<3000;j++) junk.push({j:j,s:'x'+j}); var p=pending; pending=[]; for(var k=0;k<p.length;k++) p[k](); gc(); Promise.resolve().then(function(){}).then(function(){}).then(function(){ pump(n-1) }) } pump(6)""" "1:8:3,2:8:3"
    c "async-gc" "collect-with-operands-on-eval-stack-across-await" """function mk(i){ return {n:i} } function sum(a,b,c){ return a.n+b.n+c.n } async function f(){ var t=0; for(var i=0;i<4;i++){ t+=sum(mk(i), await mk(100), (gc(), mk(i*2))) } return t } f().then(log); gc()""" "418"
    c "async-gc" "fifty-suspended-async-functions" """var rs=[]; var res=[]; async function f(id){ var o={id:id}; var s=0; for(var round=0;round<3;round++){ s+=await new Promise(function(r){ rs.push(r) }) } return o.id+':'+s } for(var i=0;i<50;i++) f(i).then(function(v){ res.push(v) }); function later(fn){ var p=Promise.resolve(); for(var t=0;t<6;t++) p=p.then(function(){}); p.then(fn) } function round(n){ gc(); var junk=[]; for(var j=0;j<2000;j++) junk.push({j:j}); var cur=rs; rs=[]; for(var k=0;k<cur.length;k++) cur[k](n*k); gc(); later(function(){ if(n<3) round(n+1); else { var o=[]; for(var q=0;q<res.length;q+=7) o.push(res[q]); log(res.length+'|'+o.join(',')) } }) } round(1)""" "50|0:0,7:42,14:84,21:126,28:168,35:210,42:252,49:294"
    c "async-gc" "only-the-reaction-keeps-the-frame-alive" """var go; (function(){ async function f(){ var big=[]; for(var i=0;i<100;i++) big.push('s'+i); await new Promise(function(r){ go=r }); log(big.length+':'+big[99]) } f() })(); gc(); var junk=[]; for(var j=0;j<5000;j++) junk.push({j:j}); gc(); go(); gc()""" "100:s99"
    c "async-gc" "catch-after-callee-collects-then-await" """function boom(o){ gc(); var j=[]; for(var i=0;i<500;i++) j.push({i:i}); gc(); throw 'boom'+o.v } async function f(){ var o={v:1}; var a=['a']; for(var i=0;i<3;i++){ try{ boom(o) }catch(e){ a.push(e); o.v++; await a.length; gc() } } return a.join('+')+':'+o.v } f().then(log)""" "a+boom1+boom2+boom3:4"
    c "ordering" "await-vs-then-chain-mixed" """async function a(){ log('a0'); await null; log('a1'); await new Promise(function(r){ r() }); log('a2'); return 'ar' } a().then(function(){ log('a-then') }); Promise.resolve().then(function(){log('p1')}).then(function(){log('p2')}).then(function(){log('p3')}).then(function(){log('p4')})""" "a0,a1,p1,a2,p2,a-then,p3,p4"
    c "ordering" "then-returning-promise-vs-awaits" """Promise.resolve().then(function(){ return Promise.resolve('x') }).then(function(){ log('chained') }); async function f(){ await 0; log('f1'); await 0; log('f2'); await 0; log('f3'); await 0; log('f4') } f()""" "f1,f2,f3,chained,f4"
    c "ordering" "executor-resolve-with-promise-vs-awaits" """new Promise(function(r){ r(Promise.resolve()) }).then(function(){ log('np') }); async function f(){ await 0; log('f1'); await 0; log('f2'); await 0; log('f3') } f()""" "f1,f2,np,f3"
    c "ordering" "async-return-rejected-promise-extra-ticks" """async function f(){ return Promise.reject('rr') } f().catch(function(e){ log('c '+e) }); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')}).then(function(){log('4')})""" "1,2,c rr,3,4"
    c "ordering" "return-await-saves-ticks" """async function f(){ return await Promise.resolve('x') } f().then(function(){log('f')}); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,f,2,3"
    c "ordering" "nested-async-call-chain-order" """async function inner(){ log('i1'); await 0; log('i2') } async function outer(){ log('o1'); await inner(); log('o2') } outer().then(function(){ log('done') }); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')}).then(function(){log('4')})""" "o1,i1,i2,1,o2,2,done,3,4"
    c "ordering" "await-pending-promise-resolved-later" """var res; var p=new Promise(function(r){ res=r }); async function f(){ log('w'); var v=await p; log('got '+v) } f(); p.then(function(){ log('then-after') }); Promise.resolve().then(function(){ log('t1'); res('v') }).then(function(){ log('t2') })""" "w,t1,got v,then-after,t2"
    c "ordering" "queueMicrotask-vs-await" """async function f(){ await 0; log('a1'); await 0; log('a2') } queueMicrotask(function(){ log('q1'); queueMicrotask(function(){ log('q2') }) }); f(); queueMicrotask(function(){ log('q3') })""" "q1,a1,q3,q2,a2"
    c "shadowed" "Promise-constructor-property-patched-await" """var p=Promise.resolve('v'); p.constructor=function(){}; async function f(){ log(await p) } f(); Promise.resolve().then(function(){log('1')}).then(function(){log('2')}).then(function(){log('3')})""" "1,2,v,3"
    c "shadowed" "local-Promise-shadow-with-thenable" """function main(){ var Promise=null; async function f(){ var x=await {then(r){ r(5) }}; return x } var p=f(); log(typeof p.then); p.then(function(v){ log('then '+v) }) } main()""" "function,then 5"
    c "shadowed" "global-Promise-deleted-during-run" """async function f(){ await 1; log('a'); await 2; return 'ret' } var Orig=Promise; var p=f(); delete globalThis.Promise; p.then(function(v){ log(v); globalThis.Promise=Orig })""" "a,ret"
    c "async" "runtime-typeerror-rejects-before-and-after-await" """async function g(){ var u; return u.x } async function f(){ await 0; var u=null; return u.x } g().catch(function(e){ log('g '+(e instanceof TypeError)) }); f().catch(function(e){ log('f '+(e instanceof TypeError)) }); async function h(){ await 0; return missingName } h().catch(function(e){ log('h '+(e instanceof ReferenceError)) })""" "g true,f true,h true"
    c "async" "class-method-async-arrow-this" """class A{ constructor(){ this.v=7 } m(){ var f=async()=>{ await 0; return this.v }; return f() } async n(){ var xs=[1,2]; var out=[]; for(var x of xs){ out.push(await (async()=>this.v+x)()) } return out.join('+') } } var a=new A(); a.m().then(log); a.n().then(log)""" "7,8+9"
    c "async" "async-arrow-rest-and-default-params" """var f=async (a,b=2,...r)=>{ await 0; return a+b+r.length }; f(1).then(log); f(1,5,9,9).then(log)""" "3,8"
    c "async" "async-callbacks-in-array-map" """Promise.all([1,2,3].map(async function(x,i){ await i; return x*2 })).then(function(r){ log(r.join('+')) })""" "2+4+6"
    c "async" "inner-async-closure-shares-outer-locals" """async function outer(){ var n=0; async function inc(){ await 0; n++; return n } await inc(); await inc(); var p=inc(); n+=10; log(await p); log(n) } outer()""" "13,13"
    c "async" "call-apply-bind-this-across-await" """async function f(x){ await 0; return this.t+x } f.call({t:'a'},1).then(log); f.apply({t:'b'},[2]).then(log); f.bind({t:'c'})(3).then(log)""" "a1,b2,c3"
    c "async" "sloppy-and-strict-this-across-await" """async function f(){ await 0; return this===globalThis } f().then(log); async function g(){ 'use strict'; await 0; return this===undefined } g().then(log)""" "true,true"
    c "async" "for-of-array-mutated-across-await" """async function f(){ var a=[1,2]; var o=[]; for(var v of a){ o.push(v); if(v==1) a.push(3); await 0 } log(o.join('+')) } f()""" "1+2+3"
    c "async" "for-in-with-await" """async function f(){ var o=[]; for(var k in {a:1,b:2,c:3}){ o.push(k+await k.length) } log(o.join('+')) } f()""" "a1+b1+c1"
    c "async" "many-sequential-awaits" """async function f(){ var s=0; for(var i=0;i<120;i++){ s+=await i } log(s) } f()""" "7140"
    c "async" "await-in-try-inside-while-with-continue" """async function f(){ var i=0, o=[]; while(i<5){ i++; try{ if(i%2) throw 'odd'+i; o.push(await i) }catch(e){ o.push(await e); continue }finally{ o.push('f') } o.push('t') } log(o.join(',')) } f()""" "odd1,f,2,f,t,odd3,f,4,f,t,odd5,f"
    c "async" "async-getter-and-computed-method" """var key='dyn'; var o={ v:3, async [key](){ await 0; return this.v }, get p(){ return (async()=>{ await 0; return this.v*2 })() } }; o.dyn().then(log); o.p.then(log)""" "3,6"
    c "async" "await-in-conditional-and-logical" """async function f(a){ var x = a ? await 'yes' : await 'no'; var y = (await 0) || (await 'or'); var z = (await 1) && (await 'and'); var w = (await null) ?? (await 'nc'); return [x,y,z,w].join(',') } f(1).then(log); f(0).then(log)""" "yes,or,and,nc,no,or,and,nc"
    c "async" "then-callbacks-and-awaits-share-one-queue" """var o=[]; async function a(){ o.push('a1'); await 0; o.push('a2'); await 0; o.push('a3') } var p=Promise.resolve(); p.then(function(){ o.push('t1') }); a(); p.then(function(){ o.push('t2') }).then(function(){ o.push('t3') }).then(function(){ o.push('t4'); log(o.join(',')) })""" "a1,t1,a2,t2,a3,t3,t4"
    c "ordering" "promise-all-of-async-results-order" """async function w(n,t){ for(var i=0;i<t;i++) await 0; log('w'+n); return n } Promise.all([w(1,3),w(2,1),w(3,2)]).then(function(r){ log(r.join('+')) })""" "w2,w3,w1,1+2+3"
    c "ordering" "race-between-async-functions" """async function w(n,t){ for(var i=0;i<t;i++) await 0; return n } Promise.race([w('slow',3),w('fast',1)]).then(log)""" "fast"
    c "mixed" "generator-yielding-async-results-consumed-with-await" """async function sq(x){ await 0; return x*x } function* g(){ for(var i=1;i<=3;i++) yield sq(i) } async function f(){ var o=[]; for(var p of g()) o.push(await p); log(o.join('+')) } f()""" "1+4+9"
    c "mixed" "generator-return-injected-while-async-awaits" """function* g(){ try{ yield 1; yield 2 }finally{ log('gen-fin') } } async function f(){ var it=g(); log(it.next().value); await 0; var r=it.return('R'); log(r.value+':'+r.done); await 0; log(it.next().done) } f()""" "1,gen-fin,R:true,true"
    c "async-gc" "deep-recursion-with-gc-at-the-bottom" """async function d(n){ var keep={n:n}; if(n==0){ gc(); var j=[]; for(var i=0;i<2000;i++) j.push({i:i}); gc(); return 0 } var r=await d(n-1); return r+keep.n } d(60).then(log)""" "1830"
    c "async-gc" "this-receiver-moves-while-suspended" """function mk(){ return { n:1, async bump(){ var before=this.n; await new Promise(function(r){ go.push(r) }); this.n=before+1; gc(); return this.n+':'+(this===held[0]) } } } var go=[], held=[mk()]; var p=held[0].bump(); gc(); var junk=[]; for(var j=0;j<3000;j++) junk.push({j:j}); gc(); go[0](); p.then(function(v){ log(v+':'+held[0].n) })""" "2:true:2"
    // ---- end of stage S4 cases ----

    // ---- async generators and for await ----
    x "async-gen" "basic-next" """async function* g(){ yield 1; yield 2 } var it=g(); it.next().then(function(r){ log(r.value+':'+r.done) })""" "1:false"
    x "async-gen" "for-await-async-generator" """async function* g(){ yield 'a'; await 0; yield 'b' } (async function(){ var o=[]; for await (var x of g()) o.push(x); log(o.join('+')) })()""" "a+b"
    x "async-gen" "for-await-array-of-promises" """(async function(){ var o=[]; for await (var x of [Promise.resolve(1),2,Promise.resolve(3)]) o.push(x); log(o.join('+')) })()""" "1+2+3"
    x "async-gen" "ag-return-value" """async function* g(){ yield 1; return 'R' } var it=g(); it.next().then(function(){ return it.next() }).then(function(r){ log(r.value+':'+r.done) })""" "R:true"
    x "async-gen" "await-then-yield" """async function* g(){ var x=await Promise.resolve(7); yield x*2 } g().next().then(function(r){log(r.value)})""" "14"
    x "async-gen" "for-await-break-closes" """async function* g(){ try{ yield 1; yield 2 }finally{ log('closed') } } (async function(){ for await (var x of g()){ log(x); break } log('end') })()""" "1,closed,end"
    x "async-gen" "ag-object-method" """var o={async *g(){ yield 1 }}; o.g().next().then(function(r){log(r.value)})""" "1"
    x "async-gen" "yield-star-async" """async function* i(){yield 1;yield 2} async function* o(){ yield* i(); yield 3 } (async function(){ var a=[]; for await(var x of o()) a.push(x); log(a.join('+'))})()""" "1+2+3"

    // ---- engine-correctness regressions (expectations from Node) ----
    // A value a QuoteLang runtime read from a runtime-context slot into a local (the
    // iteration protocol's done sentinel) has to stay a GC root across next().
    c "gc-roots" "spread-gc-inside-next" """function* g(){ yield 1; gc(); yield 2; gc() } log([...g()].join('+'))""" "1+2"
    c "gc-roots" "destructure-rest-gc-inside-next" """function* g(){ yield 1; gc(); yield 2; gc() } var [a,...r]=g(); log(a+'|'+r.join('+'))""" "1|2"
    c "gc-roots" "array-from-gc-inside-next" """function* g(){ yield 1; gc(); yield 2; gc() } log(Array.from(g(),function(v){ gc(); return v*10 }).join('+'))""" "10+20"
    // An exception leaving a function called through the protected-call trampoline
    // (a promise reaction, an executor) unwinds to the trampoline; nothing after the
    // throw runs, in the thrower or in its callers.
    c "protected-call" "throw-does-not-resume-thrower" """Promise.resolve().then(function(){ log('a'); throw 'x'; log('after-throw') }).catch(function(e){ log('rej '+e) })""" "a,rej x"
    c "protected-call" "throw-in-nested-callee" """function a(){ log('a'); throw 'x'; log('after-throw') } Promise.resolve().then(function(){ a(); log('after-call') }).then(function(){ log('fulfilled') }, function(e){ log('rej '+e) })""" "a,rej x"
    c "protected-call" "finally-runs-then-unwinds" """function a(){ try{ throw 'x' }finally{ log('fin') } log('after-try') } Promise.resolve().then(function(){ a(); log('after-call') }).catch(function(e){ log('rej '+e) })""" "fin,rej x"
    c "protected-call" "executor-throw" """new Promise(function(res,rej){ log('e'); throw 'x'; log('after-throw') }).catch(function(e){ log('rej '+e) })""" "e,rej x"
    c "protected-call" "generator-throws-in-reaction" """function* g(){ yield 1; throw 'boom' } Promise.resolve().then(function(){ var it=g(); it.next(); it.next(); log('after') }).catch(function(e){ log('rej '+e); })""" "rej boom"
    c "protected-call" "gc-then-throw-in-reaction" """function a(o){ gc(); throw o.m; } var k={m:'x'}; Promise.resolve().then(function(){ var keep={v:'kept'}; try{ a(k) }catch(e){ gc(); log(e+':'+keep.v) } a(k); log('after-call') }).catch(function(e){ gc(); log('rej '+e+':'+k.m) })""" "x:kept,rej x:x"

    // ---- argument rooting (the callee owns rooting of what it was passed; expectations from Node) ----
    // The baseline call words and the array-literal word bump-allocate inline. With
    // no room left in the nursery they used to pass `undefined` for the argument
    // array (the callee ran with no arguments) or produce `undefined` for the
    // literal, instead of collecting.
    c "gc-stress" "call-arguments-when-nursery-is-full" """function f(a,b){ return a+b } var bad=0; for(var k=0;k<2000;k++){ if(f(k,1)!==k+1) bad++ } log(bad)""" "0"
    c "gc-stress" "method-arguments-and-array-literals-when-nursery-is-full" """function mk(i){ return {v:i} } var o={m:function(a,b,c){ return arguments.length }}; var bad=0; for(var k=0;k<600;k++){ var lit=[mk(1),mk(2),mk(3)]; if(!lit||lit.length!==3||lit[2].v!==3) bad++; if(o.m(lit,k,k)!==3) bad++ } log(bad)""" "0"
    // What the caller pushed - `this`, the arguments - is not a GC root of the
    // caller. A callee that reads it after a collection must have made it a root of
    // its own frame; two collections with allocation in between reuse the old address.
    c "gc-roots" "this-across-two-collections" """function fill(n){ var a=[]; for(var i=0;i<n;i++) a[i]={i:i}; return a } var o={v:41}; o.m=function(){ gc(); fill(50); gc(); fill(50); return this.v+1 }; log(o.m())""" "42"
    // The first operand of a binary operator (after its own conversion) is held while the second
    // one's valueOf runs and collects: js_add_slow_runtime and the other coercing operators.
    c "gc-roots" "operators-hold-first-operand-across-valueof-collection" """var junk; function churn(){ gc(); junk = []; for (var i = 0; i < 400; i++) junk.push('j' + i + 'x' + i); } var n = 3; var o = {valueOf(){ churn(); return n }}; var s = 'ab'.repeat(n); var d = n * 0.5; var e = {valueOf(){ return 'ef'.repeat(n) }}; var f = {valueOf(){ return d * 3 }}; log(s + o); log(e + o); log(d + o); log(f + o); log(d - o); log(f - o); log(d * o); log(d / o); log(d % o); log(d ** o); log((d * 3) | o); log((d * 3) & o); log((d * 3) ^ o); log((d * 5) << o); log((d * 5) >> o); log((d * 5) >>> o); log(s < o); log(d < o); log(f <= o); log(d > o); log(f >= o); log(e < o); log(s == o); log(('' + n) == o); log(d == o); log(f != o); var cnt = 0; for (var k = 0; k < 50; k++) { if ((s + o) !== 'ababab3') cnt++; if ((d - o) !== -1.5) cnt++; } log(cnt);""" "ababab3,efefef3,4.5,7.5,-1.5,1.5,4.5,0.5,1.5,3.375,7,0,7,56,0,0,false,true,false,false,true,false,false,true,false,true,0"
    c "gc-roots" "constructor-this-across-two-collections" """function fill(n){ var a=[]; for(var i=0;i<n;i++) a[i]={i:i}; return a } function K(){ gc(); fill(50); gc(); fill(50); this.z=7 } log(new K().z)""" "7"
    c "gc-roots" "rest-index-read-across-two-collections" """function fill(n){ var a=[]; for(var i=0;i<n;i++) a[i]={i:i}; return a } function fr(x,...r){ gc(); fill(50); gc(); fill(50); return r[0].n+r[1].n+r.length+r[2] } log(fr(1,{n:'a'},{n:'b'}))""" "ab2undefined"
    // A raw integer captured by a runtime closure sat in a traced environment slot:
    // element index 32 of Promise.all looked like the heap reference 32 and was
    // rewritten by the collection (the element landed at index 2320).
    c "gc-roots" "promise-all-forty-pending-with-gc" """var rs=[]; var ps=[]; for(var i=0;i<40;i++) ps.push(new Promise(function(r){ rs.push(r) })); Promise.all(ps).then(function(v){ log('len='+v.length+' v32='+v[32]+' v39='+v[39]) }); gc(); for(var k=0;k<40;k++) rs[k](k)""" "len=40 v32=32 v39=39"
    c "gc-roots" "promise-all-settled-forty-pending-with-gc" """var rs=[]; var ps=[]; for(var i=0;i<40;i++) ps.push(new Promise(function(r){ rs.push(r) })); Promise.allSettled(ps).then(function(v){ log('len='+v.length+' v32='+v[32].value+' '+v[39].status) }); gc(); for(var k=0;k<40;k++) rs[k](k)""" "len=40 v32=32 fulfilled"

    // ---- found by JS_GC_STRESS (a collection every 4 KB, from-space poisoned; expectations from Node) ----
    // An array larger than the interval: every push reaches a collecting `allocPtr()` in
    // method_arr_push with the array's address in a local, and after the relocating
    // Arr.create the code set the allocation pointer to "the end of the new array",
    // which a collection had moved into the middle of the copied objects.
    c "gc-stress" "array-push-past-the-stress-interval" """var a=[]; for(var i=0;i<9000;i++) a.push(i); log(a.length+':'+a[0]+':'+a[8999])""" "9000:0:8999"
    // A raw 32-bit integer (the array length) was a GC root of method_arr_push because
    // it came from a W32 load; a length that equalled an object's heap offset was
    // "forwarded" and the copy loop ran off the heap.
    c "gc-stress" "push-fresh-objects-onto-a-global-array" """var junk=[]; for(var i=0;i<3000;i=i+1){ junk.push({v:i}) } var bad=0; for(var k=0;k<junk.length;k++){ if(junk[k].v!==k) bad++ } log(junk.length+':'+bad)""" "3000:0"
    c "gc-stress" "map-with-string-keys-then-pushes" """var m=new Map(); for(var i=0;i<40;i=i+1){ m.set('s'+i,i) } gc(); var junk=[]; for(var i=0;i<4096;i=i+1) junk.push({v:i}); log(junk.length+':'+m.get('s39')+':'+m.size)""" "4096:39:40"
    // The string literal ")" was held as a raw address across the to_string and
    // concat calls and turned into a reference only afterwards.
    // Own storage instead of the process-wide tables: a RegExp's expandos (its expando
    // slot), the index tables of a Map / Set with 8 keys or more (the table's dyn map), a
    // dyn map that grows across collections (a checked allocation in objDictInsert), and
    // a symbol as a key (its id, not its address: the collector moves the symbol).
    c "gc-stress" "regexp-expandos-across-collections" """var res=[]; for(var i=0;i<200;i++){ var r=new RegExp('a'+i); r.tag={i:i}; r.name2='n'+i; res.push(r) } var bad=0; for(var k=0;k<200;k++){ if(res[k].tag.i!==k||res[k].name2!=='n'+k) bad++ } var a=new RegExp('zz'); var b=new RegExp('zz'); a.p=1; res[0].lastIndex=3; log(bad+':'+(b.p===undefined)+':'+res[0].lastIndex+':'+res[3].test('a3'))""" "0:true:3:true"
    c "gc-stress" "map-and-set-index-tables-across-collections" """var m=new Map(); var s=new Set(); var ks=[]; for(var i=0;i<300;i++){ var o={i:i}; ks.push(o); m.set('s'+i,i); m.set(o,i); s.add('t'+i); s.add(o) } var bad=0; for(var j=0;j<300;j++){ if(m.get('s'+j)!==j||m.get(ks[j])!==j||!s.has('t'+j)||!s.has(ks[j])) bad++ } m.delete('s5'); log(bad+':'+m.size+':'+s.size+':'+m.has('s5')+':'+m.has('__proto__'))""" "0:599:600:false:false"
    c "gc-stress" "object-dictionary-grows-across-collections" """var o={}; for(var i=0;i<2000;i++){ o['k'+i]={v:i} } var bad=0; for(var j=0;j<2000;j++){ if(o['k'+j].v!==j) bad++ } var ks=Object.keys(o); log(bad+':'+ks.length+':'+ks[0]+':'+ks[1999])""" "0:2000:k0:k1999"
    c "gc-stress" "symbol-keys-across-collections" """var o={}; var ss=[]; for(var i=0;i<300;i++){ var y=Symbol('s'+i); ss.push(y); o[y]=i } var g=[]; for(var k=0;k<3000;k++){ g=['k'+k] } var c=0; for(var j=0;j<300;j++){ if(o[ss[j]]===j) c++ } log(c+':'+Object.getOwnPropertySymbols(o).length+':'+Object.keys(o).length)""" "300:300:0"
    c "gc-stress" "symbol-tostring-literal-across-a-call" """var s=[]; for(var i=0;i<600;i++){ s.push(Symbol('d'+i).toString()) } var bad=0; for(var k=0;k<600;k++){ if(s[k]!=='Symbol(d'+k+')') bad++ } log(s[0]+s[599]+':'+bad)""" "Symbol(d0)Symbol(d599):0"
    // The generic computed get / set / delete words called obj_get_by_val / obj_set_by_val
    // with no root frame.
    c "gc-stress" "computed-keys-get-set-delete" """var o={}; var keys=[]; for(var i=0;i<600;i++){ var k='k'+i; o[k]={i:i}; keys.push(k) } var bad=0; for(var j=0;j<600;j++){ if(o[keys[j]].i!==j) bad++ } for(var d=0;d<600;d+=2){ delete o[keys[d]] } var left=0; for(var n in o) left++; log(bad+':'+left)""" "0:300"
    // `**`, `>>>`, unary minus, `%` and number constants allocate heap numbers; their
    // builtin words ran with no root frame while earlier elements of the array literal
    // sat on the eval stack.
    c "gc-stress" "operators-with-values-on-the-eval-stack" """var bad=0; for(var i=0;i<3000;i++){ var t=[{v:i}, 2**0.5, (i*1.5)>>>0, -i*1.5, 1.25, i%3.5]; if(t[0].v!==i||t.length!==6||t[4]!==1.25) bad++ } log(bad)""" "0"
    c "gc-stress" "typed-array-storage-across-collections" """function churn(n){ var l=null; for(var i=0;i<n;i++){ l={i:i,pad:[i]} } return l } var u8=new Uint8Array(66000); var u32=new Uint32Array(8000); var w=[{v:1},{v:2}]; var h={y:null}; var bad=0; for(var r=0;r<3;r++){ for(var i=0;i<u8.length;i++) u8[i]=(i*8+r)&0xF8; for(var i=0;i<u32.length;i++) u32[i]=(i*8+0x40000+r*8)>>>0; h.y={v:r}; churn(4000); for(var i=0;i<u8.length;i++) if(u8[i]!==((i*8+r)&0xF8)) bad++; for(var i=0;i<u32.length;i++) if(u32[i]!==((i*8+0x40000+r*8)>>>0)) bad++; if(h.y.v!==r||w[0].v!==1||w[1].v!==2) bad++ } log(bad)""" "0"
    c "gc-stress" "string-index-concat-split-on-the-eval-stack" """var bad=0; var acc=[]; for(var i=0;i<2000;i++){ var s='abc'+i; var t=[{v:i}, s[1], s.concat('x', i), s.split('b')]; if(t[0].v!==i||t[1]!=='b'||t[2]!=='abc'+i+'x'+i||t[3].length!==2) bad++; acc.push(t[3]) } log(bad+':'+acc.length+':'+acc[1999][1])""" "0:2000:c1999"

    // ---- shadowed intrinsics: language constructs must not be observable through, or
    // breakable by, page-visible bindings (a local `var Object`, a patched
    // `Object.defineProperty`, `Function.prototype.call`, `Reflect.apply`, ...). Every
    // case restores what it patches. Expectations from Node. ----
    // BEGIN shadowed-intrinsics (generated: scratchpad/desugar/gen.py)
    c "shadowed-intrinsics" "class-members-local-object-null" """(function(){ var Object=null; class A{ m(){return 1} static s(){return 2} get g(){return 3} set g(v){this._g=v} } var a=new A(); a.g=9; log(a.m()+':'+A.s()+':'+a.g+':'+a._g) })()""" "1:2:3:9"
    c "shadowed-intrinsics" "class-members-defineproperty-throws" """var d=Object.defineProperty, n=0; Object.defineProperty=function(){ n++; throw new Error('patched') }; var out; try{ class A{ m(){return 1} get g(){return 2} static s(){return 3} static get sg(){return 4} ['k'+1](){return 5} } var a=new A(); out=a.m()+':'+a.g+':'+A.s()+':'+A.sg+':'+a.k1() }catch(e){ out='threw '+e.message } finally{ Object.defineProperty=d } log(out+':'+n)""" "1:2:3:4:5:0"
    c "shadowed-intrinsics" "class-members-object-parameter" """function mk(Object){ class A{ m(){return 'm'} static s(){return 's'} } return A } var A=mk(42); log(new A().m()+A.s())""" "ms"
    c "shadowed-intrinsics" "class-members-descriptor-pollution" """Object.prototype.get=function(){return 'polluted'}; Object.prototype.value='pv'; var out; try{ class A{ m(){return 1} get g(){return 2} } var a=new A(); out=a.m()+':'+a.g }catch(e){ out='threw '+(e instanceof TypeError) } finally{ delete Object.prototype.get; delete Object.prototype.value } log(out)""" "1:2"
    c "shadowed-intrinsics" "class-method-attributes-and-names" """class A{ m(){} static s(){} get g(){return 1} } var dm=Object.getOwnPropertyDescriptor(A.prototype,'m'), dg=Object.getOwnPropertyDescriptor(A.prototype,'g'); log([dm.writable,dm.enumerable,dm.configurable,dg.enumerable,dg.configurable,typeof dg.set].join('|')); log(A.prototype.m.name+':'+A.s.name+':'+dg.get.name); log(Object.keys(A.prototype).length+':'+Object.keys(A).length)""" "true|false|true|false|true|undefined,m:s:get g,0:0"
    c "shadowed-intrinsics" "class-extends-setprototypeof-patched" """var s=Object.setPrototypeOf, n=0; Object.setPrototypeOf=function(o){ n++; return o }; var out; try{ class A{ m(){return 'a'} static s(){return 'sa'} } class B extends A{} var b=new B(); out=(b instanceof A)+':'+b.m()+':'+B.s()+':'+(Object.getPrototypeOf(B)===A) }catch(e){ out='threw '+e.message } finally{ Object.setPrototypeOf=s } log(out+':'+n)""" "true:a:sa:true:0"
    c "shadowed-intrinsics" "class-extends-local-object" """(function(Object){ class A{ m(){return 'a'} } class B extends A{ n(){return 'b'} } var b=new B(); log(b.m()+b.n()+(b instanceof A)) })(undefined)""" "abtrue"
    c "shadowed-intrinsics" "super-call-function-call-patched" """var c=Function.prototype.call, n=0; Function.prototype.call=function(){ n++; return undefined }; var out; try{ class A{ constructor(x){ this.x=x } } class B extends A{ constructor(x){ super(x); this.y=1 } } var b=new B(7); out=b.x+':'+b.y }catch(e){ out='threw '+e.message } finally{ Function.prototype.call=c } log(out+':'+n)""" "7:1:0"
    c "shadowed-intrinsics" "super-call-parent-has-static-call" """class A{ constructor(x){ this.x=x } static call(){ return 'static-call' } static apply(){ return 'static-apply' } } class B extends A{ constructor(x){ super(x) } } class C extends A{ constructor(){ super(...arguments) } } log(new B(3).x+':'+new C(4).x)""" "3:4"
    c "shadowed-intrinsics" "super-method-function-call-patched" """var c=Function.prototype.call, n=0; Function.prototype.call=function(){ n++; return 'patched' }; var out; try{ class A{ m(a){ return 'A.m('+a+','+this.k+')' } static s(a){ return 'A.s('+a+')' } } class B extends A{ constructor(){ super(); this.k='k' } m(a){ return 'B>'+super.m(a) } static s(a){ return 'B>'+super.s(a) } } out=new B().m(1)+':'+B.s(2) }catch(e){ out='threw '+e.message } finally{ Function.prototype.call=c } log(out+':'+n)""" "B>A.m(1,k):B>A.s(2):0"
    c "shadowed-intrinsics" "super-spread-apply-and-concat-patched" """var ap=Function.prototype.apply, cc=Array.prototype.concat, n=0; Function.prototype.apply=function(){ n++; return 'patched' }; Array.prototype.concat=function(){ n++; return ['patched'] }; var out; try{ class A{ constructor(a,b,c){ this.s=a+b+c } m(a,b,c){ return 'm'+a+b+c+this.s } } class B extends A{ constructor(...r){ super('p',...r) } m(...r){ return super.m('q',...r) } } var b=new B('x','y'); out=b.s+':'+b.m('u','v') }catch(e){ out='threw '+e.message } finally{ Function.prototype.apply=ap; Array.prototype.concat=cc } log(out+':'+n)""" "pxy:mquvpxy:0"
    c "shadowed-intrinsics" "implicit-derived-constructor-forwards-all-arguments" """class A{ constructor(){ this.n=arguments.length; this.last=arguments[arguments.length-1] } } class B extends A{} class C extends B{} var b=new B(1,2,3,4,5,6,7,8,9,10), c=new C(), d=new C(1,2,3,4,5,6,7,8,9,10,11); log(b.n+':'+b.last+':'+c.n+':'+d.n+':'+d.last)""" "10:10:0:11:11"
    c "shadowed-intrinsics" "class-heritage-evaluated-once" """var n=0; function P(){ this.p=1 } P.prototype.m=function(){ return 'pm' }; function mk(){ n++; return P } class B extends mk(){ constructor(){ super() } m(){ return super.m() } } var b=new B(); b.m(); new B().m(); log(n+':'+b.p+':'+b.m())""" "1:1:pm"
    c "shadowed-intrinsics" "class-heritage-rebound-after-definition" """var A=class{ constructor(){ this.who='A' } m(){ return 'Am' } }; class B extends A{ constructor(){ super() } m(){ return super.m() } } A=class{ constructor(){ this.who='other' } m(){ return 'otherm' } }; var b=new B(); log(b.who+':'+b.m())""" "A:Am"
    c "shadowed-intrinsics" "class-constructor-without-new-throws" """class A{ constructor(){ this.x=1 } } try{ A(); log('no throw') }catch(e){ log(e instanceof TypeError) } try{ A.call({}); log('no throw') }catch(e){ log(e instanceof TypeError) }""" "true,true"
    c "shadowed-intrinsics" "derived-constructor-without-super-throws" """class A{} class B extends A{ constructor(){ } } try{ new B(); log('no throw') }catch(e){ log(e instanceof ReferenceError) }""" "true"
    c "shadowed-intrinsics" "class-extends-non-constructor-throws" """try{ class B extends 5{} log('no throw') }catch(e){ log(e instanceof TypeError) } try{ var u; class C extends u{} log('no throw') }catch(e){ log(e instanceof TypeError) } class D extends null{} log(Object.getPrototypeOf(D.prototype)===null)""" "true,true,true"
    c "shadowed-intrinsics" "call-spread-reflect-parameter" """function f(a,b,c){ return a+b+c } (function(Reflect){ log(f(...[1,2,3])) })(null)""" "6"
    c "shadowed-intrinsics" "call-spread-reflect-apply-patched" """function f(a,b,c){ return a+'-'+b+'-'+c+'-'+(this===undefined||this===globalThis) } var o={k:'K', m:function(a,b){ return this.k+a+b }}; var a=Reflect.apply, n=0; Reflect.apply=function(){ n++; return 'patched' }; var out; try{ var key='m'; out=f(...[1,2,3])+':'+o.m(...['x','y'])+':'+o[key]('p',...['q']) }catch(e){ out='threw '+e.message } finally{ Reflect.apply=a } log(out+':'+n)""" "1-2-3-true:Kxy:Kpq:0"
    c "shadowed-intrinsics" "call-spread-reflect-replaced" """var R=Reflect; var out; try{ Reflect={}; out=Math.max(...[3,9,4])+':'+[1].concat(...[[2],[3]]).join('') }catch(e){ out='threw '+(e instanceof TypeError) } finally{ Reflect=R } log(out)""" "9:123"
    c "shadowed-intrinsics" "new-spread-reflect-construct-patched" """function P(a,b){ this.s=a+b } var c=Reflect.construct, n=0; Reflect.construct=function(){ n++; return {s:'patched'} }; var out; try{ var p=new P(...[1,2]); out=p.s+':'+(p instanceof P) }catch(e){ out='threw '+e.message } finally{ Reflect.construct=c } log(out+':'+n)""" "3:true:0"
    c "shadowed-intrinsics" "array-spread-with-patched-push-and-concat" """var p=Array.prototype.push, cc=Array.prototype.concat, n=0; Array.prototype.push=function(){ n++; return 0 }; Array.prototype.concat=function(){ n++; return [] }; var out; try{ var a=[1,2], b=[3]; var r=[0,...a,9,...b,7]; out=r.length+':'+r[0]+r[1]+r[2]+r[3]+r[4]+r[5] }catch(e){ out='threw '+e.message } finally{ Array.prototype.push=p; Array.prototype.concat=cc } log(out+':'+n)""" "6:012937:0"
    c "shadowed-intrinsics" "array-rest-slice-patched" """var s=Array.prototype.slice, n=0; Array.prototype.slice=function(){ n++; return ['patched'] }; var out; try{ var [a,...r]=[1,2,3]; var x,y; [x,...y]=[4,5,6]; function f([p,...q]){ return p+':'+q.join('') } out=a+':'+r.join('')+':'+x+':'+y.join('')+':'+f([7,8,9]) }catch(e){ out='threw '+e.message } finally{ Array.prototype.slice=s } log(out+':'+n)""" "1:23:4:56:7:89:0"
    c "shadowed-intrinsics" "array-rest-of-string-and-own-slice" """var [a,...r]='xyz'; var src=[1,2,3]; src.slice=function(){ return 'own' }; var [b,...t]=src; log(a+':'+Array.isArray(r)+':'+r.join('|')+':'+b+':'+Array.isArray(t)+':'+t.join('|'))""" "x:true:y|z:1:true:2|3"
    c "shadowed-intrinsics" "object-spread-object-assign-null" """var as=Object.assign; var out; try{ Object.assign=null; var o={a:1}; var r={...o, x:1, ...{y:2}}; out=JSON.stringify(r) }catch(e){ out='threw '+(e instanceof TypeError) } finally{ Object.assign=as } log(out)""" """{"a":1,"x":1,"y":2}"""
    c "shadowed-intrinsics" "object-spread-local-object" """function f(Object){ var o={a:1,b:2}; return {z:0, ...o, b:3} } log(JSON.stringify(f(function(){})))""" """{"z":0,"a":1,"b":3}"""
    x "shadowed-intrinsics" "object-spread-defines-not-sets" """var hit=0; Object.defineProperty(Object.prototype,'zz',{ set:function(v){ hit++ }, get:function(){ return 'proto' }, configurable:true }); var out; try{ var r={...{zz:1}}; out=r.zz+':'+Object.prototype.hasOwnProperty.call(r,'zz') } finally{ delete Object.prototype.zz } log(out+':'+hit)""" "1:true:0"
    c "shadowed-intrinsics" "object-rest-object-assign-patched" """var as=Object.assign, n=0; Object.assign=function(){ n++; return {patched:1} }; var out; try{ var {a,...rest}={a:1,b:2,c:3}; var p,q; ({p,...q}={p:1,r:2}); function f({k,...others}){ return k+JSON.stringify(others) } out=a+JSON.stringify(rest)+p+JSON.stringify(q)+f({k:5,l:6}) }catch(e){ out='threw '+e.message } finally{ Object.assign=as } log(out+':'+n)""" """1{"b":2,"c":3}1{"r":2}5{"l":6}:0"""
    c "shadowed-intrinsics" "object-rest-local-object" """(function(){ var Object={ assign:function(){ return 'mine' } }; var {a,...rest}={a:1,b:2}; log(a+':'+JSON.stringify(rest)) })()""" """1:{"b":2}"""
    c "shadowed-intrinsics" "object-literal-accessors-defineproperty-patched" """var d=Object.defineProperty, n=0; Object.defineProperty=function(){ n++; throw new Error('patched') }; var out; try{ var o={ _v:1, get v(){ return this._v }, set v(x){ this._v=x*2 }, w:3 }; o.v=5; out=o.v+':'+o.w+':'+Object.keys(o).join('') }catch(e){ out='threw '+e.message } finally{ Object.defineProperty=d } log(out+':'+n)""" "10:3:_vvw:0"
    c "shadowed-intrinsics" "object-literal-accessors-local-object" """(function(Object){ var o={ get a(){ return 'ga' }, b:1, ...{c:2} }; log(o.a+o.b+o.c) })(null)""" "ga12"
    c "shadowed-intrinsics" "object-literal-computed-members-after-spread" """var as=Object.assign; var out; try{ Object.assign=function(){ throw new Error('patched') }; var k='ck', s=Symbol('s'); var o={ a:1, ...{b:2}, [k]:3, [s]:4, [k+'m'](){ return 5 } }; out=o.a+':'+o.b+':'+o.ck+':'+o[s]+':'+o.ckm() }catch(e){ out='threw '+e.message } finally{ Object.assign=as } log(out)""" "1:2:3:4:5"
    c "shadowed-intrinsics" "tagged-template-object-assign-patched" """var as=Object.assign, n=0; Object.assign=function(){ n++; return ['patched'] }; var out; try{ function tag(s,a,b){ return s.join('|')+'/'+s.raw.join('|')+'/'+a+b+'/'+Array.isArray(s) } out=tag`x${1}\x41${2}z`+':'+tag`solo` }catch(e){ out='threw '+e.message } finally{ Object.assign=as } log(out+':'+n)""" """x|A|z/x|\x41|z/12/true:solo/solo/undefinedundefined/true:0"""
    c "shadowed-intrinsics" "tagged-template-local-object" """(function(Object){ function tag(s){ return s[0]+s.raw[0]+s.length } log(tag`a\x42`) })(0)""" """aBa\x421"""
    c "shadowed-intrinsics" "globalthis-as-parameter-and-local" """(function(globalThis){ log(typeof globalThis+':'+globalThis) })(5); function f(){ var globalThis={x:'local'}; return globalThis.x } log(f()); log(typeof globalThis+':'+(globalThis.Array===Array))""" "number:5,local,object:true"
    c "shadowed-intrinsics" "globalthis-let-shadow-in-block" """{ let globalThis='blk'; log(globalThis) } var g=function(){ const globalThis=7; return ()=>globalThis }; log(g()()); log(globalThis===this)""" "blk,7,true"
    c "shadowed-intrinsics" "regexp-local-function-named-regexp" """(function(){ function RegExp(p,f){ return 'mine:'+p+':'+f } log(RegExp('x')); log(RegExp('a','g')); var r=new RegExp('q'); log(typeof r) })()""" "mine:x:undefined,mine:a:g,object"
    c "shadowed-intrinsics" "regexp-global-replaced-literal-still-works" """var R=RegExp, n=0; var out; try{ RegExp=function(p){ n++; return { test:function(){ return 'patched' } } }; out=/a+/.test('caat')+':'+'x1y22'.replace(/\d+/g,'#')+':'+RegExp('a').test('a')+':'+(new RegExp('b','g')).test('b') } finally{ RegExp=R } log(out+':'+n)""" "true:x#y#:patched:patched:2"
    c "shadowed-intrinsics" "regexp-literal-uses-intrinsic-prototype" """var R=RegExp; var out; try{ RegExp=null; var re=/ab/i; out=re.test('xAB')+':'+(re instanceof R)+':'+re.source+':'+re.flags } finally{ RegExp=R } log(out)""" "true:true:ab:i"
    c "shadowed-intrinsics" "optional-call-function-call-patched" """var c=Function.prototype.call, n=0; Function.prototype.call=function(){ n++; return 'patched' }; var out; try{ var o={ k:4, m:function(a){ return this.k+a } }; var key='m'; out=o?.m(1)+':'+o.m?.(2)+':'+o?.[key](3)+':'+o[key]?.(4) }catch(e){ out='threw '+e.message } finally{ Function.prototype.call=c } log(out+':'+n)""" "5:6:7:8:0"
    c "shadowed-intrinsics" "optional-call-callee-with-own-call-property" """var f=function(a){ return 'real'+a+(this===o) }; f.call=function(){ return 'own-call' }; var o={ f:f }; log(o.f?.(1)+':'+o?.f(2)); var u; log(u?.f(1)+':'+o.nope?.(1))""" "real1true:real2true,undefined:undefined"
    x "shadowed-intrinsics" "new-target-with-patched-constructor-property" """function F(){ this.t=(new.target===F) } F.prototype.constructor=Object; var o=new F(); function G(){ return new.target===undefined } log(o.t+':'+G())""" "true:true"
    c "shadowed-intrinsics" "for-of-and-spread-with-symbol-replaced" """var S=Symbol; var out=[]; try{ Symbol={}; for(var v of [1,2]) out.push(v); out.push([...'ab'].length); var [p,q]=new Set([7,8]); out.push(p+q) } finally{ Symbol=S } log(out.join(':'))""" "1:2:2:15"
    c "shadowed-intrinsics" "template-typeof-instanceof-with-shadowed-globals" """(function(String,Symbol,Object,Array,Number,Math){ function C(){} var c=new C(); var o={ toString:function(){ return 'ts' } }; log(`a${1}b${o}`+':'+typeof c+':'+(c instanceof C)+':'+(2**3)+':'+(('x' in {x:1}))) })(null,null,null,null,null,null)""" "a1bts:object:true:8:true"
    c "shadowed-intrinsics" "for-in-and-destructuring-defaults-with-patched-object-keys" """(function(){ var k=Object.keys, n=0; Object.keys=function(){ n++; return ['patched'] }; var out; try{ var ks=[]; for(var key in {a:1,b:2}) ks.push(key); var {x=5,y:{z=6}={}}={}; var [m=7]=[]; var q=null; q??=8; out=ks.join('')+':'+x+z+m+q }catch(e){ out='threw '+e.message } finally{ Object.keys=k } log(out+':'+n) })()""" "ab:5678:0"
    c "shadowed-intrinsics" "async-function-with-promise-shadowed-locally" """(function(Promise){ async function f(){ return 1 } var p=f(); log(typeof p.then); p.then(function(v){ log('v'+v) }) })(null)""" "function,v1"
    c "shadowed-intrinsics" "generator-and-yield-star-with-symbol-shadowed" """(function(Symbol,Array){ function* inner(){ yield 1; yield 2 } function* g(){ yield* inner(); yield* [3] } log(all(g())) })(null,null)""" "1+2+3"
    c "shadowed-intrinsics" "user-names-that-look-like-compiler-temporaries" """function f(){ var destructTmp1='user', optChainTmp1='user2', implicitParam0='user3'; var [a,[b]]=[1,[2]]; var o={m:function(){return 'm'}}; var r=o?.m(); return destructTmp1+':'+optChainTmp1+':'+implicitParam0+':'+a+b+r } log(f())""" "user:user2:user3:12m"
    c "shadowed-intrinsics" "class-fields-and-private-with-shadowed-object" """(function(Object){ class A{ x=1; #p=2; static sf=3; getP(){ return this.#p } } var a=new A(); log(a.x+':'+a.getP()+':'+A.sf) })(null)""" "1:2:3"
    c "shadowed-intrinsics" "spread-arguments-containing-yield" """function f(a,b,c){ return a+b+c } function* g(){ var r=f(...[yield 1, yield 2], 3); yield r; var o={...{a:yield 'o'}, b:1}; yield o.a+o.b; var arr=[...[yield 'q'], 5]; yield arr.join('') } var it=g(); it.next(); it.next(10); log(it.next(20).value); log(it.next().value); log(it.next('A').value); log(it.next().value); log(it.next('Z').value)""" "33,o,A1,q,Z5"
    // END shadowed-intrinsics
    // The two xfails above: object spread copies with the code behind Object.assign
    // ([[Set]], so an accessor on Object.prototype intercepts the copy; the spec says
    // CreateDataProperty), and `new.target` is still desugared to `this.constructor`
    // (the engine has no new.target).

    // ---- real-site-regressions: reduced from pages that crashed or failed to parse, and
    // the accessor / array representation limits found with them. Expected values from Node.
    // react.dev (Google Tag Manager): any fn.toString() was a SIGSEGV (tests/repro/react-dev).
    c "real-site-regressions" "function-tostring-has-a-receiver" """function Cc(a){return a.toString().indexOf("`")===-1} var f=function(a){return a(1)}; log(typeof f.toString()); log(Cc(f)); log(String(f)===f.toString()); log((f+'')===f.toString()); log(Function.prototype.toString.call(f)===f.toString()); log(f.toString().indexOf('function')===0); var o={toString:Function.prototype.toString}; log(typeof Function.prototype.toString)""" "string,true,true,true,true,true,function"
    // react.dev (core-js polyfills): `1..toString` was a lexer error.
    c "real-site-regressions" "number-literal-followed-by-member-dot" """log(1..toString()); log(1.5.toFixed(1)); log(1.+2); log(0..toString()+10.5e1); log(.5+1.); log([1.,2.].join()); log(5..constructor===Number); log(1.e2+1)""" "1,1.5,3,0105,1.5,1,2,true,101"
    // react.dev (webpack runtime): a destructuring pattern as the first declarator of a classic for.
    c "real-site-regressions" "classic-for-destructuring-first-declarator" """var e=[[[1,2],3,4]]; for(var[a,o,n]=e[0],i=!0,f=0;f<a.length;f++) log(a[f]+':'+o+':'+n+':'+i); for(let {x,y}={x:1,y:2},k=0;k<2;k++) log(x+y+k); for(const [p,q]=[5,6];;){ log(p+q); break } for(var [u]=[9];u<11;u++) log(u); for(const [r,t] of [[5,6]]) log(r*t); for(var {z} of [{z:'of'}]) log(z)""" "1:3:4:true,2:3:4:true,3,4,11,9,10,30,of"
    // react.dev (core-js): Object.prototype.propertyIsEnumerable / isPrototypeOf were missing.
    c "real-site-regressions" "object-prototype-propertyisenumerable-and-isprototypeof" """var l={}.propertyIsEnumerable; log(l.call({1:2},1)); log(l.call([1],'length')); log({a:1}.propertyIsEnumerable('a')); log({}.propertyIsEnumerable('toString')); var h={}; Object.defineProperty(h,'x',{value:1,enumerable:false}); log(h.propertyIsEnumerable('x')); function A(){} var a=new A(); log(A.prototype.isPrototypeOf(a)); log(Object.prototype.isPrototypeOf(a)); log(Array.prototype.isPrototypeOf(a)); log(Object.prototype.isPrototypeOf(1)); log(Function.prototype.isPrototypeOf(A)); var k=[]; for(var q in {x:1}) k.push(q); log(k.join()); log(Object.keys(Object.prototype).length)""" "true,false,true,false,false,true,true,false,false,true,x,0"
    c "property-contracts" "dynamic-accessor-data-transition" """
        var key = ['val','ue'].join(''), o = {}, hits = 0;
        o[key] = 4;
        function named(o) { return o.value; }
        function computed(o, key) { return o[key]; }
        log(named(o)); log(computed(o, key));
        o.marker = 11;
        Object.defineProperty(o, key, {get:function(){hits++;return this.marker;},configurable:true,enumerable:true});
        log(named(o)); log(named(o)); log(computed(o, key));
        Object.defineProperty(o, key, {value:19,writable:true});
        log(named(o)); log(computed(o, key)); log(hits);
    """ "4,4,11,11,11,19,19,3"
    c "property-contracts" "dynamic-accessor-mixed-receivers" """
        var key = ['val','ue'].join(''), data = {}, accessor = {}, hits = 0;
        data[key] = 5; accessor[key] = 0; accessor.marker = 9;
        Object.defineProperty(accessor, key, {get:function(){hits++;return this.marker;},configurable:true});
        function named(o) { return o.value; }
        function computed(o, key) { return o[key]; }
        var total = 0;
        for (var i=0;i<4;i++) total += named(data)+named(accessor)+computed(data,key)+computed(accessor,key);
        log(total); log(hits);
    """ "112,8"
    c "property-contracts" "dynamic-accessor-inherited-method-and-setter-only" """
        var key = ['met','hod'].join(''), proto = {}, hits = 0;
        proto[key] = 0;
        Object.defineProperty(proto,key,{get:function(){hits++;var receiver=this;return function(){return this===receiver?this.marker:-1;};},configurable:true});
        var child = Object.create(proto); child.marker = 23;
        log(child.method()); log(child[key]()); log(hits);
        var writeKey = ['write','Only'].join(''), target = {};
        target[writeKey] = 7;
        Object.defineProperty(target,writeKey,{set:function(v){this.seen=v;},configurable:true});
        log(typeof target.writeOnly); log(typeof target[writeKey]);
        target[writeKey] = 31; log(target.seen);
    """ "23,23,2,undefined,undefined,31"
    c "property-contracts" "dynamic-accessor-throw-and-collection" """
        var key = ['val','ue'].join(''), o = {}, held = {marker:31}, thrown = {marker:47};
        o[key] = 1;
        Object.defineProperty(o,key,{get:function(){
            if(typeof __forceMinorGC==='function') __forceMinorGC();
            this.touched=held; throw thrown;
        },configurable:true});
        try { o.value; } catch(e) { log(e===thrown); }
        log(o.touched===held);
        try { o[key]; } catch(e) { log(e===thrown); }
        log(o.touched.marker);
    """ "true,true,true,31"
    c "property-contracts" "dynamic-accessor-reflective-values" """
        var key = ['read','ing'].join(''), o = {}, hits = 0;
        o[key] = 0;
        Object.defineProperty(o,key,{get:function(){hits++;return 41;},enumerable:true,configurable:true});
        log(Object.values(o)[0]); log(Object.entries(o)[0][1]);
        log(typeof Object.getOwnPropertyDescriptor(o,key).get); log(hits);
    """ "41,41,function,2"
    c "property-contracts" "dynamic-accessor-global-binding" """
        var key = ['__dynamic','AccessorProbe'].join(''), hits = 0;
        globalThis[key] = 1;
        function readGlobal() { return __dynamicAccessorProbe; }
        log(readGlobal());
        Object.defineProperty(globalThis,key,{get:function(){hits++;return 73;},configurable:true});
        log(readGlobal()); log(typeof __dynamicAccessorProbe); log(globalThis[key]); log(hits);
        Reflect.deleteProperty(globalThis,key);
    """ "1,73,number,73,3"
    // Same-named accessors on many objects: every definition used to walk one global chain
    // (quadratic; 4e4 definitions took seconds). Each object keeps its own pair.
    c "real-site-regressions" "same-named-accessor-on-many-objects" """var N=20000, objs=[]; for(var i=0;i<N;i++){ (function(i){ var o={}; Object.defineProperty(o,'v',{get:function(){return this._v+i}, set:function(x){this._v=x*2}, configurable:true}); objs.push(o) })(i) } var s=0; for(var i=0;i<N;i++){ objs[i].v=1; s+=objs[i].v } log(s); log(objs[7].v+':'+objs[19999].v+':'+Object.keys(objs[3]).join()); Object.defineProperty(objs[5],'v',{get:function(){return 'g2'}, set:function(x){this.w='s2'+x}, configurable:true}); objs[5].v=4; log(objs[5].v+objs[5].w+':'+objs[6].v)""" "200030000,9:20001:_v,g2s24:8"
    c "real-site-regressions" "class-expression-accessors-evaluated-many-times" """var last, first; for(var i=0;i<3000;i++){ last=class { m1(){return 1} m2(){return 2} get a(){return this._a} set a(x){this._a=x+i} get b(){return this._b} set b(x){this._b=x*2} }; if(i===0) first=last } var p=new first(), q=new last(); p.a=1; p.b=2; q.a=10; q.b=20; log(p.a+':'+p.b+':'+q.a+':'+q.b+':'+q.m2()+':'+(first.prototype!==last.prototype))""" "3001:4:3010:40:2:true"
    // More setters than one object's hidden storage holds (16), a getter-only accessor, an
    // accessor redefined as data, and accessors on a function and through a prototype.
    c "real-site-regressions" "many-accessors-on-one-object" """var o={}, n=40; for(var i=0;i<n;i++){ (function(i){ Object.defineProperty(o,'p'+i,{get:function(){return this['_'+i]}, set:function(x){this['_'+i]=x+i}, configurable:true, enumerable:true}) })(i) } for(var i=0;i<n;i++) o['p'+i]=100; var s=0; for(var i=0;i<n;i++) s+=o['p'+i]; log(s); Object.defineProperty(o,'ro',{get:function(){return 'r'}, configurable:true}); o.ro='x'; log(o.ro); Object.defineProperty(o,'p3',{value:'data',writable:true,configurable:true}); o.p3='d2'; log(o.p3+':'+o._3); function F(){} Object.defineProperty(F,'acc',{get:function(){return F._x}, set:function(v){F._x=v+'!'}}); F.acc='f'; log(F.acc); var child=Object.create(o); child.p39=1; log(child.p39+':'+child.hasOwnProperty('_39')+':'+o.p39)""" "4780,r,d2:103,f!,40:true:139"
    // Arrays across the small/large layout boundary (65,535 elements). `length = n` used to
    // write 16 bits of n and allocate nothing; shrinking then growing re-exposed old elements.
    // concat over the same boundary is in the case since arr_set keeps a relocated array in the
    // small layout (tests/repro/array-concat-large-under-gc-stress.js).
    c "real-site-regressions" "array-layout-boundary-65535" """function edge(n){ var r=[]; var a=new Array(n); r.push(a.length); a[n-1]='z'; a[0]='a'; r.push(a[n-1]+a[0]+(a[n-2]===undefined)); a.push('p'); a.push('q'); r.push(a.length+':'+a[n]+a[n+1]); var c=a.concat(['x','y']); r.push(c.length+':'+c[n+2]+c[n+3]+c[n-1]); var s=a.slice(n-2); r.push(s.length+':'+s.join('|')); r.push(a.slice(-3,-1).join('|')); var t=[], k=0; for(var v of a){ if(k>=n-1) t.push(v); k++ } r.push(k+':'+t.join('')); a.length=n-1; r.push(a.length+':'+(a[n-1]===undefined)+':'+a[0]); a.length=n+5; r.push(a.length+':'+(a[n+4]===undefined)+':'+(a[n-1]===undefined)); var f=new Array(n+1).fill(7); r.push(f.length+':'+f[n]+f[0]); var b=[]; b.length=n+3; r.push(b.length+':'+(b[n+2]===undefined)); b[n+2]=1; r.push(b.length+':'+b[n+2]); var d=[]; d[n]=5; r.push(d.length+':'+d[n]+':'+(d[n-1]===undefined)); r.push(a.indexOf('a')+':'+a.pop()+':'+a.length); return r.join(' ') } log(edge(65534)); log(edge(65535)); log(edge(65536))""" "65534 zatrue 65536:pq 65538:xyz 4:|z|p|q z|p 65536:zpq 65533:true:a 65539:true:true 65535:77 65537:true 65537:1 65535:5:true 0:undefined:65538,65535 zatrue 65537:pq 65539:xyz 4:|z|p|q z|p 65537:zpq 65534:true:a 65540:true:true 65536:77 65538:true 65538:1 65536:5:true 0:undefined:65539,65536 zatrue 65538:pq 65540:xyz 4:|z|p|q z|p 65538:zpq 65535:true:a 65541:true:true 65537:77 65539:true 65539:1 65537:5:true 0:undefined:65540"
    c "real-site-regressions" "array-push-across-layout-boundary" """var a=[]; for(var i=0;i<65530;i++) a.push(i); var out=[]; for(var i=65530;i<65545;i++){ a.push(i); out.push(a.length) } log(out.join(' ')); log(a[65534]+':'+a[65535]+':'+a[65544]+':'+a[0]); var s=0; for(var v of a) s+=v; log(s); var m=a.map(function(x){return x+1}); log(m.length+':'+m[65544]); log(a.slice(65533,65537).join('|'))""" "65531 65532 65533 65534 65535 65536 65537 65538 65539 65540 65541 65542 65543 65544 65545,65534:65535:65544:0,2148040740,65545:65545,65533|65534|65535|65536"
    c "real-site-regressions" "array-length-assignment" """var g=[1,2,3]; g.length=1; g.length=3; log(g.length+':'+(g[2]===undefined)+':'+g.join('|')); var b=[]; b.length=70000; log(b.length+':'+(b[69999]===undefined)); b[69999]='e'; b.length=5; b.length=70000; log((b[69999]===undefined)+':'+b.length); try{ b.length=-1; log('no') }catch(e){ log('threw') } log(b.length); var h=[1,2,3,4]; h.length=2; h.push(9); log(h.join()); h.length=0; log(h.length+':'+(h[0]===undefined)); var q=[1]; q.length=3; log(q.length+':'+q.hasOwnProperty(1)+':'+q.indexOf(undefined)+':'+Object.keys(q).join())""" "3:true:1||,70000:true,true:70000,threw,70000,1,2,9,0:true,3:false:-1:0"
    // MDN (client script): a private name used before its declaration in the class body failed to
    // parse ("Private field #c used outside of class body"; tests/repro/private-name-used-before-its-declaration.js).
    c "real-site-regressions" "private-name-used-before-its-declaration" """class A {
  #i = this.#c.bind(this);
  #n = () => this.#late + 1;
  #late = 5
  #c() { return 1 }
  get v() { return this.#i() }
  get w() { return this.#n() }
  four() { class B { #q = 4; get q() { return this.#q } } return new B().q }
  inner() { const self = this; class C { get x() { return self.#c() === 1 ? 'inner' : 'no' } } return new C().x }
}
var a = new A(); log(a.v); log(a.w); log(a.four()); log(a.inner())""" "1,6,4,inner"
    // END real-site-regressions
    // ---- found with the trap mode (JS_GC_POISON=2: the evacuated semispace is inaccessible) ----
    // A reference PARAMETER of a runtime builtin was a root only if the body passed it
    // to something that demanded one. objGetFunctionPrototype just dereferenced its
    // function (`obj + heapBase`), so a collection at its first allocation left it
    // reading the function's old copy and `F.prototype` came back a fresh object.
    c "gc-stress" "function-prototype-identity-across-collections" """function F(){} var p=F.prototype; var bad=0; var junk; for(var i=0;i<3000;i++){ junk={a:i,b:[i]}; if(F.prototype!==p) bad++ } log(bad+':'+(p.constructor===F))""" "0:true"
    c "gc-stress" "function-prototype-with-statics-across-collections" """(function(){ function F(){} F.x=1; var p=F.prototype; var s=0; for(var i=0;i<20000;i=i+1){ if(F.prototype===p) s=s+1 } log(s+':'+F.x) })()""" "20000:1"
    // obj_create stored its prototype parameter into the new object after the
    // allocation that could collect: the object got the prototype's old address.
    c "gc-stress" "object-create-prototype-across-collections" """var P={m:function(){ return 7 }}; var bad=0; for(var i=0;i<3000;i++){ var o=Object.create(P); if(o.m()!==7||Object.getPrototypeOf(o)!==P) bad++ } log(bad)""" "0"
    c "gc-stress" "nested-generators-under-stress" """function* chain(n){ if(n==0){ yield 'leaf'; return } var c=chain(n-1); var s=c.next(); yield n+':'+s.value } log(chain(40).next().value.length)""" "115"
    // The cases that failed at a collection every 4 KB, in the standing gate at that interval.
    c "gc-stress" "fifty-suspended-generators-under-stress" """function* g(id){ var o={id:id}; var s=0; while(true){ var x=yield o; if(x<0) return o.id+':'+s; s+=x } } var gens=[]; for(var i=0;i<50;i++){ var it=g(i); it.next(); gens.push(it) } for(var round=1;round<=3;round++){ var junk=[]; for(var j=0;j<500;j++) junk.push({j:j}); for(var i=0;i<gens.length;i++) gens[i].next(round*i) } var out=[]; for(var i=0;i<gens.length;i+=7) out.push(gens[i].next(-1).value); log(out.join(','))""" "0:0,7:42,14:84,21:126,28:168,35:210,42:252,49:294"
    c "gc-stress" "for-of-try-finally-break-return-under-stress" """function* g(){ try{ yield 1; yield 2 }finally{ log('closed') } } function f(mode){ try{ for(var v of g()){ if(mode=='b') break; if(mode=='r') return 'ret'; if(mode=='t') throw 'thr' } return 'normal' }finally{ log('fin '+mode) } } log(f('b')); log(f('r')); try{ f('t') }catch(e){ log(e) } log(f('n'))""" "closed,fin b,normal,closed,fin r,ret,closed,fin t,thr,closed,fin n,normal"
    c "gc-stress" "deep-async-recursion-under-stress" """async function d(n){ if(n==0) return 0; return 1 + await d(n-1) } d(100).then(log)""" "100"
    c "gc-stress" "many-locals-live-across-await-under-stress" """async function f(){ var a=1,b=2,c=3,d=4,e=5,g=6,h=7,k=8,l=9,m=10,n=11,o=12,p='s',q=[1,2],r={z:3}; var x=await (a+b); a+=x; var y=await (c+d+e); q.push(y); r.z+=x; await 0; return [a,b,c,d,e,g,h,k,l,m,n,o,p,q.join('|'),r.z].join(',') } f().then(log)""" "4,2,3,4,5,6,7,8,9,10,11,12,s,1|2|12,6"
    c "gc-stress" "reentrant-call-from-own-continuation-under-stress" """async function f(n){ await 0; if(n>0){ var inner=f(n-1); log('spawn'+n); await inner } log('end'+n); return n } f(2).then(function(v){ log('done'+v) })""" "spawn2,spawn1,end0,end1,end2,done2"
    c "gc-stress" "fifty-suspended-async-functions-under-stress" """var rs=[]; var res=[]; async function f(id){ var o={id:id}; var s=0; for(var round=0;round<3;round++){ s+=await new Promise(function(r){ rs.push(r) }) } return o.id+':'+s } for(var i=0;i<50;i++) f(i).then(function(v){ res.push(v) }); function later(fn){ var p=Promise.resolve(); for(var t=0;t<6;t++) p=p.then(function(){}); p.then(fn) } function round(n){ var junk=[]; for(var j=0;j<300;j++) junk.push({j:j}); var cur=rs; rs=[]; for(var k=0;k<cur.length;k++) cur[k](n*k); later(function(){ if(n<3) round(n+1); else { var o=[]; for(var q=0;q<res.length;q+=7) o.push(res[q]); log(res.length+'|'+o.join(',')) } }) } round(1)""" "50|0:0,7:42,14:84,21:126,28:168,35:210,42:252,49:294"
    // The optimizing tier's `catch` restored the registers it saved at the try's entry
    // as raw words, so a local that lived in a register came back with the address it
    // had before the callee collected; and the GC root-frame chain was left pointing
    // at the frames the throw had abandoned. (Passes on the baseline tier, whose
    // handler was fixed earlier; this is the HL-tier regression test.)
    c "gc-stress" "catch-uses-pre-try-locals-after-callee-collects" """function thrower(n){ var junk=[]; for(var i=0;i<n;i++) junk.push({i:i}); throw junk.length } function f(k){ var o={v:41+k}; var a=[k,k+1]; try{ thrower(150) }catch(e){ return o.v+a[1]+e } return -1 } var bad=0; for(var k=0;k<40;k++){ if(f(k)!==192+2*k) bad++ } log(bad)""" "0"
    // A runtime function that takes its arguments from the caller-pushed area
    // (JsArgs.at) reads the later ones after appending the earlier ones has
    // collected. The area is no frame's root table; the function publishes it in an
    // argument-area root frame (kind -2). With JS_GC_ARGS_AREA_FRAME=0 this reports 213.
    c "gc-stress" "varargs-builtin-reads-arguments-after-a-collection" """var bad=0; for(var i=0;i<600;i++){ var a=[0].concat([{v:i}],[{v:i+1}],[{v:i+2}],[{v:i+3}],[{v:i+4}],[{v:i+5}],[{v:i+6}],[{v:i+7}],[{v:i+8}],[{v:i+9}],[{v:i+10}],[{v:i+11}]); if(a.length!==13) bad++; for(var j=1;j<13;j++){ if(a[j].v!==i+j-1) bad++ } var b=Array.of({w:i},{w:i+1},{w:i+2},{w:i+3},{w:i+4},{w:i+5},{w:i+6},{w:i+7},{w:i+8},{w:i+9}); for(var j=0;j<10;j++){ if(b[j].w!==i+j) bad++ } } log(bad)""" "0"
    // The hand-assembled JS-call adapters (push with several arguments, Array.of,
    // Object.assign's fold, bind and the bound-call invoker, Object.fromEntries,
    // "return argument 0" builtins such as Object.freeze) kept `this`, their result
    // or their captures in registers and plain stack slots, and re-read later
    // arguments, across calls that collect. Found with tools/gc-trap.sh.
    c "gc-stress" "bind-push-assign-from-entries-across-collections" """var bad=0; function tgt(a,b,c,d,e,f){ return this.t+':'+a.v+':'+b.v+':'+c.v+':'+d.v+':'+(e?e.v:'-')+':'+(f?f.v:'-') } for(var i=0;i<120;i++){ var th={t:i}; var bf=tgt.bind(th,{v:i},{v:i+1},{v:i+2}); var r=bf({v:i+3},{v:i+4},{v:i+5}); if(r!==i+':'+i+':'+(i+1)+':'+(i+2)+':'+(i+3)+':'+(i+4)+':'+(i+5)) bad++; var bf2=bf.bind(null,{v:i+6}); if(bf2({v:i+7})!==i+':'+i+':'+(i+1)+':'+(i+2)+':'+(i+6)+':'+(i+7)+':-') bad++; var arr=[]; arr.push({x:i},{x:i+1},{x:i+2},{x:i+3},{x:i+4},{x:i+5},{x:i+6},{x:i+7}); for(var j=0;j<8;j++){ if(arr[j].x!==i+j) bad++ } var o=Object.fromEntries([['k'+i,{w:i}],['m'+i,{w:i+1}],['n'+i,{w:i+2}],['p'+i,{w:i+3}]]); if(o['k'+i].w!==i||o['m'+i].w!==i+1||o['n'+i].w!==i+2||o['p'+i].w!==i+3) bad++; var as=Object.assign({a0:i},{a1:{u:i}},{a2:{u:i+1}},{a3:{u:i+2}},{a4:{u:i+3}}); if(as.a0!==i||as.a1.u!==i||as.a4.u!==i+3) bad++; var fz=Object.freeze({z:{y:i}}); if(fz.z.y!==i) bad++; var t=Array.of({z:i},{z:i+1},{z:i+2}); if(t[2].z!==i+2||t[0].z!==i) bad++ } log(bad)""" "0"
    // `this` in a suspendable function is read from [rbp+16] like anywhere else (the
    // dedicated rooted temp is gone): across yields, awaits and collections.
    c "gc-stress" "this-in-generator-and-async-across-collections" """function churn(){ var j=[]; for(var i=0;i<200;i++) j.push({i:i}); return j.length } var o={k:7, g:function*(){ var s=this.k; churn(); var x=yield this.k+1; churn(); s+=this.k+x; yield s; return this===o }, a:async function(){ var s=this.k; churn(); await 0; churn(); s+=this.k; await null; return s+':'+(this===o) } }; var it=o.g(); var r1=it.next().value; var r2=it.next(5).value; var r3=it.next().value; log(r1+','+r2+','+r3); o.a().then(log)""" "8,19,true,14:true"
    // The script's completion value was held by managed code while the microtasks ran
    // (and collected), then stringified from its old address.
    c "gc-stress" "await-promise-all-under-stress" """async function f(){ var r=await Promise.all([1,Promise.resolve(2),(async function(){await 0;return 3})()]); var junk=[]; for(var j=0;j<300;j++) junk.push({j:j}); log(r.join('+')) } f()""" "1+2+3"
    // arr_set (an index write or a hole past the end) relocated a small-layout array into
    // twice its length; from 32,768 elements on that is a large-layout array, which the
    // relocation then filled through small-layout offsets: element 0 overwrote the capacity
    // field and the collector sized the array by a string reference ("live data does not
    // fit in a semispace" under the stress knob, shifted elements without it).
    c "gc-stress" "holey-array-concat-relocates-past-32768-elements" """var h=new Array(40000); h[39999]='z'; h[0]='a'; var c=h.concat(['x']); var holes=0; for(var i=0;i<c.length;i++){ if(c[i]===undefined) holes++ } log(c.length+':'+c[0]+c[39999]+c[40000]+':'+holes); var d=[]; for(var i=0;i<34000;i+=2){ d[i]=i } var bad=0; for(var i=0;i<34000;i+=2){ if(d[i]!==i||d[i+1]!==undefined) bad++ } log(d.length+':'+bad)""" "40001:azx:39998,33999:0"
    // The pre-built RangeError lives in a context slot the collector did not scan: after
    // the first collection `a.length = -1` threw whatever had been copied over it.
    c "gc-stress" "range-error-object-survives-collections" """var a=[1,2]; var junk=[]; for(var i=0;i<3000;i++) junk.push({i:i}); var r=[]; for(var k=0;k<3;k++){ try{ a.length=-1; r.push('no') }catch(e){ r.push((e instanceof RangeError)+':'+e.name) } for(var i=0;i<500;i++) junk.push([i]) } log(r.join()+':'+a.length)""" "true:RangeError,true:RangeError,true:RangeError:2"
    // A getter and a setter read out of a descriptor were parked in scratch root slots with
    // 64-bit stores; that was not counted as a use, so they were "raw integers", in no
    // stack map, and went stale at the next allocation of the definition - the property
    // slot then held whatever was copied over the old function. getOwnPropertyDescriptor
    // held the getter it had read in a join variable (no root) across the allocation of
    // the descriptor object.
    c "gc-stress" "accessor-pair-defined-and-described-across-collections" """var bad=0; for(var rep=0;rep<60;rep++){ var o={}; for(var i=0;i<24;i++){ var g=function(){return 7}; var s=function(x){ this._v=x }; Object.defineProperty(o,'p'+i,{get:g,set:s}); var d=Object.getOwnPropertyDescriptor(o,'p'+i); if(d.get!==g||d.set!==s) bad++; if(o['p'+i]!==7) bad++; o['p'+i]=i; if(o._v!==i) bad++ } } log(bad)""" "0"
    // An object's hidden storage (its setters) stopped at 16 slots; the rest went to a
    // process-wide table. 200 accessors on one object, 20 on each of 300 objects.
    c "real-site-regressions" "two-hundred-accessors-on-one-object" """var o={}, n=200; for(var i=0;i<n;i++){ (function(i){ Object.defineProperty(o,'p'+i,{get:function(){return this['_'+i]}, set:function(x){this['_'+i]=x+i}, configurable:true}) })(i) } for(var i=0;i<n;i++) o['p'+i]=1000; var s=0; for(var i=0;i<n;i++) s+=o['p'+i]; var objs=[]; for(var k=0;k<300;k++){ var q={}; for(var i=0;i<20;i++){ (function(i){ Object.defineProperty(q,'a'+i,{get:function(){return this.v+i}, set:function(x){this.v=x}}) })(i) } q.a19=k; objs.push(q) } var t=0; for(var k=0;k<300;k++) t+=objs[k].a3; log(s+':'+t)""" "219900:45750"
    // Optimizing tier: the result of an inline-cache property read was in no stack map,
    // and neither the IC miss path nor the slow path of `+` published the function's
    // roots - a global read before `t.length` / `'y'+i` kept its old address.
    c "gc-stress" "global-held-across-a-collecting-property-read" """var s='abc'; var n=0; for(var i=0;i<3000;i++){ var t=s+'x'+i; n+=t.length } log(n); var g={v:{k:7}}; var bad=0; for(var i=0;i<2000;i++){ var a=g.v; var l=('y'+i).length; if(a.k!==7||l<2) bad++ } log(bad)""" "22890,0"
    // Optimizing tier: the arithmetic slow path kept one operand in a plain push while a
    // valueOf / toString call converted the other (and collected).
    c "gc-stress" "operands-converted-by-valueof-that-collects" """function churn(){ var j=[]; for(var k=0;k<40;k++) j.push({k:k}); return j.length } var o={valueOf:function(){ churn(); return 5 }}; var p={valueOf:function(){ churn(); return 7 }}; var q={toString:function(){ churn(); return 'q' }}; var bad=0; for(var i=0;i<60;i++){ var x={v:i}; var s='s'+i; if(o+p!==12) bad++; if(o*p!==35) bad++; if(p-o!==2) bad++; if(s+q!=='s'+i+'q') bad++; if(q+s!=='qs'+i) bad++; if(o+s!=='5s'+i) bad++; if(x.v!==i) bad++ } log(bad)""" "0"
    c "gc-stress" "in-place-baseline-roots-reentrant-getter-and-unwind"
        """function pair(o,x){return o.n+x} function run(d,fail){var local={n:d+10}, captured={n:d+20}; function fromEnv(){return captured.n} try{return pair({n:d+1},d?this.run(d-1,fail):(fail?this.trap:this.ok))+local.n+fromEnv()+this.n}catch(e){if(d!==2)throw e; gc(); return e.n+local.n+fromEnv()+this.n}} var o={n:7,run:run}; Object.defineProperty(o,'ok',{get:function(){gc();return 3}}); Object.defineProperty(o,'trap',{get:function(){gc();throw {n:9}}}); log(o.run(2,false)); log(o.run(2,true))"""
        "126,50"
    // Repro files (tests/repro/) that pass on this tree, as regression cases (expectations from Node,
    // iteration counts reduced for the 4 KB stress interval of this category).
    c "gc-stress" "proto-method-read-on-fresh-objects-across-collections" """function P(){ this.a = 1; } P.prototype.then = function(){ return 1; }; var proto = { then: function(){ return 1; } }; var ctor = 0, create = 0, promise = 0, map = 0; for (var i = 0; i < 3000; i++) { var p = new P(); if (typeof p.then !== 'function') ctor++; var q = Object.create(proto); if (typeof q.then !== 'function') create++; var r = Promise.resolve(i); if (typeof r.then !== 'function') promise++; var m = new Map(); if (typeof m.get !== 'function') map++; } log('ctor=' + ctor + ' create=' + create + ' promise=' + promise + ' map=' + map)""" "ctor=0 create=0 promise=0 map=0"
    // The slow paths of the JS operators and the getter call of a property
    // read, each with a reference live across it and a conversion that allocates
    // (LowCodeGen: enterJsOpSlowPath / icAccessorCall). Also the values of negate.
    c "gc-stress" "js-operator-slow-paths-across-collections" """var keep = {a: [1,2,3]}; var big = {toString: function(){ var t = []; for (var k = 0; k < 20; k++) t.push({k:k}); return '5'; }}; var lt = 0, eq = 0, ne = 0, neg = 0, ok = 0; for (var i = 0; i < 400; i++) { var h = {n: i}; if (big < 6) lt += h.n - i + keep.a.length; if (big == 5) eq += h.n - i + 1; if (big != 4) ne += h.n - i + 1; neg += -big + 5 + (h.n - i); if (-('3') === -3 && -(1.5) === -1.5) ok++; } log([lt, eq, ne, neg, ok, -undefined, -null, -true, -'x', -'-3', -{toString: function(){ return '7' }}].join(','))""" "1200,400,400,0,400,NaN,0,-1,NaN,3,-7"
    c "gc-stress" "getter-reads-across-collections" """function run(){ var a = {}; Object.defineProperty(a, 'g', { get: function(){ var t = []; for (var k = 0; k < 20; k++) t.push({k:k}); return 2; } }); function C(){} C.prototype = { get h(){ var u = []; for (var k = 0; k < 20; k++) u.push({k:k}); return 3; } }; var c = new C(); var s = 0; for (var i = 0; i < 300; i++) { var h = {n: i}; s += a.g + c.h + (h.n - i); } return s; } log(run())""" "1500"
    c "gc-stress" "runtime-constructor-arguments-across-collections" """var regexp = 0, promise = 0, map = 0, hit = 0; var executor = function(resolve){ hit++; resolve(1); }; var o1 = { a: 1 }, o2 = { a: 2 }; var pairs = [[1, o1], [2, o2]]; var mapGet = Map.prototype.get; for (var i = 0; i < 3000; i++) { var r = new RegExp('a' + (i & 3)); if (r.source !== 'a' + (i & 3)) regexp++; var before = hit; var p = new Promise(executor); if (hit !== before + 1) promise++; var m = new Map(pairs); if (mapGet.call(m, 2) !== o2) map++; } log('regexp=' + regexp + ' promise=' + promise + ' map=' + map)""" "regexp=0 promise=0 map=0"
    c "gc-stress" "array-join-of-integers-across-collections" """var bad=0; for (var i=0;i<3000;i++){ var s=[1234567,7654321,1111111,2222222,3333333].join(); if(s!=="1234567,7654321,1111111,2222222,3333333") bad++; var t=[1234567,[7654321,1111111],2222222,3333333].toString(); if(t!=="1234567,7654321,1111111,2222222,3333333") bad++ } log(bad)""" "0"
    c "gc-stress" "string-built-by-concatenation-across-collections" """var s = ''; for (var i = 0; i < 1000; i++) { s += '[object Object]' } log(s.length)""" "15000"
    // ---- function-meta: `name`, `length` and Function.prototype.toString of page functions and
    // built-ins (expectations from Node). Known gaps are the xfails: toString on a non-function
    // does not throw; a class expression, a computed key and a symbol key do not name the
    // function; assigning to / deleting `name` and `length` is not refused / honoured.
    c "function-meta" "fn-tostring-declaration" """function  f ( a, b ) { return a + b /* c */ } log(f.toString()); log(String(f)); log('' + f === f.toString()); log(`${f}` === f.toString())""" "function  f ( a, b ) { return a + b /* c */ },function  f ( a, b ) { return a + b /* c */ },true,true"
    c "function-meta" "fn-tostring-expressions" """var a = function (x) { return x }; var b = function named(x, y) {}; var c = (p, q) => p * q; var d = x => x; var e = async function (z) {}; var g = async (z) => z; var h = function* gen() { yield 1 }; log([a, b, c, d, e, g, h].map(function (f) { return f.toString() }).join('|'))""" "function (x) { return x }|function named(x, y) {}|(p, q) => p * q|x => x|async function (z) {}|async (z) => z|function* gen() { yield 1 }"
    c "function-meta" "fn-tostring-methods" """var k = 'comp'; var o = { m(a) { return a }, get x() { return 1 }, set x(v) {}, async am() {}, *gm() {}, [k](q) {}, 'quoted'() {}, prop: function () {} }; var d = Object.getOwnPropertyDescriptor(o, 'x'); log([o.m, d.get, d.set, o.am, o.gm, o.comp, o.quoted, o.prop].map(function (f) { return f.toString() }).join('|'))""" "m(a) { return a }|get x() { return 1 }|set x(v) {}|async am() {}|*gm() {}|[k](q) {}|'quoted'() {}|function () {}"
    c "function-meta" "fn-tostring-class" """class A { constructor(a) { this.a = a } m(x) { return x } static s(y) {} get g() { return 1 } set g(v) {} async am() {} *gm() {} } class B extends A {} var E = class { z() {} }; var d = Object.getOwnPropertyDescriptor(A.prototype, 'g'); log([A, A.prototype.m, A.s, d.get, d.set, A.prototype.am, A.prototype.gm, B, E].map(function (f) { return f.toString() }).join('|'))""" "class A { constructor(a) { this.a = a } m(x) { return x } static s(y) {} get g() { return 1 } set g(v) {} async am() {} *gm() {} }|m(x) { return x }|s(y) {}|get g() { return 1 }|set g(v) {}|async am() {}|*gm() {}|class B extends A {}|class { z() {} }"
    c "function-meta" "fn-tostring-native" """log(Object.keys.toString()); log(Function.prototype.toString.call(Math.max)); log([].map.toString()); log((function f(a) {}).bind(null).toString()); log(Symbol.toString()); log(/native code/.test(Array.isArray)); log(/native code/.test(function () {})); log(Function.prototype.toString.call(Map.prototype.get))""" "function keys() { [native code] },function max() { [native code] },function map() { [native code] },function () { [native code] },function Symbol() { [native code] },true,false,function get() { [native code] }"
    c "function-meta" "fn-tostring-non-ascii" """function grüße(ä) { return 'ß→' + ä } log(grüße.toString()); var after = function () { return 1 }; log(after.toString())""" "function grüße(ä) { return 'ß→' + ä },function () { return 1 }"
    c "function-meta" "fn-tostring-nested-and-args" """function outer(a) { function inner(b) { return arguments.length } return inner } log(outer.toString()); log(outer().toString()); log((function (a, b) { return arguments[0] }).toString())""" "function outer(a) { function inner(b) { return arguments.length } return inner },function inner(b) { return arguments.length },function (a, b) { return arguments[0] }"
    // baseline: got 'nothrow,nothrow'
    c "function-meta" "fn-tostring-not-a-function" """try { Function.prototype.toString.call({}); log('nothrow') } catch (e) { log(e instanceof TypeError) } try { Function.prototype.toString.call(1); log('nothrow') } catch (e) { log(e instanceof TypeError) }""" "true,true"
    // baseline: got 'a|b|classExprTmp1|p|q|r|get s|||x|e|||classExprTmp2'
    x "function-meta" "fn-name-inference" """var a = function () {}; let b = () => {}; const c = class {}; var o = { p: function () {}, q: () => {}, r() {}, get s() { return 1 }, ['t' + 1]: function () {} }; var sym = Symbol('desc'); var o2 = { [sym]: function () {}, [Symbol()]: function () {} }; function d(x = function () {}) { return x } var e; e = function () {}; log([a.name, b.name, c.name, o.p.name, o.q.name, o.r.name, Object.getOwnPropertyDescriptor(o, 's').get.name, o.t1.name, o2[sym].name, d().name, e.name, (function () {}).name, (() => {}).name, (class {}).name].join('|'))""" "a|b|c|p|q|r|get s|t1|[desc]|x|e|||"
    // baseline: got 'K|m|s|get g|set g|get sg||K'
    x "function-meta" "fn-name-class-members" """class K { m() {} static s() {} get g() { return 1 } set g(v) {} static get sg() { return 1 } ['c' + 'm']() {} } var d = Object.getOwnPropertyDescriptor(K.prototype, 'g'); log([K.name, K.prototype.m.name, K.s.name, d.get.name, d.set.name, Object.getOwnPropertyDescriptor(K, 'sg').get.name, K.prototype.cm.name, new K().constructor.name].join('|'))""" "K|m|s|get g|set g|get sg|cm|K"
    c "function-meta" "fn-name-bound" """function f(a, b, c) {} var g = f.bind(null, 1); var h = g.bind(null, 2, 3, 4); log(g.name + '|' + h.name + '|' + g.length + '|' + h.length + '|' + (function () {}).bind().name + '|' + Math.max.bind(null).name + '|' + Math.max.bind(null, 1, 2, 3).length)""" "bound f|bound bound f|2|0|bound |bound max|0"
    c "function-meta" "fn-name-length-descriptors" """function f(a, b) {} var dn = Object.getOwnPropertyDescriptor(f, 'name'); var dl = Object.getOwnPropertyDescriptor(f, 'length'); log([dn.value, dn.writable, dn.enumerable, dn.configurable, dl.value, dl.writable, dl.enumerable, dl.configurable].join()); log(f.hasOwnProperty('name') + ',' + f.hasOwnProperty('length') + ',' + Object.hasOwn(f, 'name') + ',' + f.propertyIsEnumerable('name')); log(Object.keys(f).length + ':' + Object.getOwnPropertyNames(f).indexOf('name') + ':' + Object.getOwnPropertyNames(f).indexOf('length') + ':' + (Reflect.ownKeys(f).indexOf('length') >= 0))""" "f,false,false,true,2,false,false,true,true,true,true,false,0:1:0:true"
    c "function-meta" "fn-name-length-builtin-descriptors" """var dn = Object.getOwnPropertyDescriptor(Array.prototype.map, 'name'); var dl = Object.getOwnPropertyDescriptor(Array.prototype.map, 'length'); log([dn.value, dn.writable, dn.enumerable, dn.configurable, dl.value, dl.writable, dl.enumerable, dl.configurable].join()); log(Object.getOwnPropertyNames(Math.max).sort().join()); log(Math.max.hasOwnProperty('length') + ',' + Object.assign.hasOwnProperty('name'))""" "map,false,false,true,1,false,false,true,length,name,true,true"
    c "function-meta" "fn-name-redefine" """function f(a, b) {} Object.defineProperty(f, 'name', { value: 'renamed', configurable: true }); Object.defineProperty(f, 'length', { value: 7 }); log(f.name + ':' + f.length); var d = Object.getOwnPropertyDescriptor(f, 'name'); log(d.writable + ',' + d.enumerable + ',' + d.configurable); Object.defineProperty(Math.min, 'name', { value: 'smallest', configurable: true }); log(Math.min.name); log(Math.min.toString()); delete Math.min.name""" "renamed:7,false,false,true,smallest,function min() { [native code] }"
    c "function-meta" "fn-name-static-wins" """class A { static name = 'custom' } class B { static name() { return 1 } } class C { static get length() { return 42 } } log(A.name + '|' + typeof B.name + '|' + C.length)""" "custom|function|42"
    // baseline: got 'x:9,nothrow'
    x "function-meta" "fn-name-assign-ignored" """function f(a) {} f.name = 'x'; f.length = 9; log(f.name + ':' + f.length); (function () { 'use strict'; try { f.name = 'y'; log('nothrow') } catch (e) { log(e instanceof TypeError) } })()""" "f:1,true"
    // baseline: got 'true,false,true,true,1'
    x "function-meta" "fn-name-delete" """function f(a) {} log(delete f.name); log(f.name === ''); log(f.hasOwnProperty('name')); log(delete f.length); log(f.length)""" "true,true,false,true,0"
    c "function-meta" "fn-length-forms" """log([function (a, b = 1, c) {}, function (...r) {}, function (a, ...r) {}, function ({ a, b }, [c]) {}, function ({ a } = {}, b) {}, (a, b) => {}, async (a) => {}, function* (a, b, c) {}, async function (a, b) {}].map(function (f) { return f.length }).join()); var o = { m(a, b) {}, set s(v) {}, get g() { return 1 } }; log(o.m.length + ',' + Object.getOwnPropertyDescriptor(o, 's').set.length + ',' + Object.getOwnPropertyDescriptor(o, 's').get); log((function (a, b) { return arguments.length }).length)""" "1,0,1,2,0,2,1,3,2,2,1,undefined,2"
    c "function-meta" "builtin-name-length-sample" """log([Object.keys, Object.prototype.hasOwnProperty, Function.prototype.call, Function.prototype.apply, Function.prototype.bind, Array.prototype.push, Array.prototype.concat, Array.from, String.prototype.replace, String.fromCharCode, Number.prototype.toFixed, Math.max, Math.pow, JSON.stringify, JSON.parse, Reflect.apply, Promise.prototype.then, Promise.all, Map.prototype.set, Set.prototype.add, RegExp.prototype.exec, Date.now, parseInt, isNaN, Symbol.for].map(function (f) { return f.name + ':' + f.length }).join())""" "keys:1,hasOwnProperty:1,call:1,apply:2,bind:1,push:1,concat:1,from:1,replace:2,fromCharCode:1,toFixed:1,max:2,pow:2,stringify:3,parse:2,apply:3,then:2,all:1,set:2,add:1,exec:1,now:0,parseInt:2,isNaN:1,for:1"
    c "function-meta" "builtin-ctor-name-length" """log([Object, Function, Array, String, Number, Boolean, Symbol, Map, Set, WeakMap, WeakSet, Promise, RegExp, Date, Error, TypeError, RangeError].map(function (f) { return f.name + ':' + f.length }).join())""" "Object:1,Function:1,Array:1,String:1,Number:1,Boolean:1,Symbol:0,Map:0,Set:0,WeakMap:0,WeakSet:0,Promise:1,RegExp:2,Date:7,Error:1,TypeError:1,RangeError:1"
    c "function-meta" "builtin-accessor-and-symbol-names" """log(Object.getOwnPropertyDescriptor(Map.prototype, 'size').get.name); log(Array.prototype[Symbol.iterator].name + '|' + String.prototype[Symbol.iterator].name + '|' + Map.prototype[Symbol.iterator].name + '|' + Set.prototype[Symbol.iterator].name + '|' + Set.prototype.keys.name); log(Object.getOwnPropertyDescriptor(RegExp.prototype, 'source').get.name + '|' + Object.getOwnPropertyDescriptor(RegExp.prototype, 'flags').get.name)""" "get size,values|[Symbol.iterator]|entries|values|values,get source|get flags"
    // ---- polyfill-detection: what core-js 3.50 feature-detects before it replaces a native
    // (reduced from core-js/internals; expectations from Node), and the natives it found missing.
    // A `corejs-*` xfail is a detection this engine still fails, i.e. a native core-js replaces.
    c "polyfill-detection" "symbol-description" """log('description' in Symbol.prototype); log(Symbol().description === undefined); log(Symbol('x').description); log(Symbol('').description === ''); var d = Object.getOwnPropertyDescriptor(Symbol.prototype, 'description'); log(typeof d.get + ':' + d.set + ':' + d.enumerable + ':' + d.configurable); log(d.get.call(Symbol('y')))""" "true,true,x,true,function:undefined:false:true,y"
    c "polyfill-detection" "symbol-well-known-present" """var keys = ['species', 'match', 'replace', 'search', 'split', 'isConcatSpreadable', 'unscopables', 'iterator', 'toPrimitive', 'toStringTag', 'hasInstance', 'matchAll']; log(keys.map(function (k) { return k + ':' + typeof Symbol[k] }).join()); log(keys.map(function (k) { var d = Object.getOwnPropertyDescriptor(Symbol, k); return d ? '' + d.writable + d.enumerable + d.configurable : 'no descriptor' }).join()); log(Symbol.species === Symbol.species)""" "species:symbol,match:symbol,replace:symbol,search:symbol,split:symbol,isConcatSpreadable:symbol,unscopables:symbol,iterator:symbol,toPrimitive:symbol,toStringTag:symbol,hasInstance:symbol,matchAll:symbol,falsefalsefalse,falsefalsefalse,falsefalsefalse,falsefalsefalse,falsefalsefalse,falsefalsefalse,falsefalsefalse,falsefalsefalse,falsefalsefalse,falsefalsefalse,falsefalsefalse,falsefalsefalse,true"
    c "polyfill-detection" "species-getters" """log([Array, Map, Set, Promise, RegExp, ArrayBuffer].map(function (C) { var d = Object.getOwnPropertyDescriptor(C, Symbol.species); return (C[Symbol.species] === C) + ':' + typeof d.get + ':' + d.set + ':' + d.enumerable + ':' + d.configurable + ':' + d.get.name }).join()); class MyArr extends Array {} log(MyArr[Symbol.species] === MyArr)""" "true:function:undefined:false:true:get [Symbol.species],true:function:undefined:false:true:get [Symbol.species],true:function:undefined:false:true:get [Symbol.species],true:function:undefined:false:true:get [Symbol.species],true:function:undefined:false:true:get [Symbol.species],true:function:undefined:false:true:get [Symbol.species],true"
    c "polyfill-detection" "symbol-to-primitive-method" """var f = Symbol.prototype[Symbol.toPrimitive]; var s = Symbol('q'); log(typeof f); log(f.call(s) === s); var d = Object.getOwnPropertyDescriptor(Symbol.prototype, Symbol.toPrimitive); log(d.writable + ':' + d.enumerable + ':' + d.configurable); log(f.name + ':' + f.length)""" "function,true,false:false:true,[Symbol.toPrimitive]:1"
    c "polyfill-detection" "object-get-own-property-descriptors" """var s = Symbol('s'); var o = { a: 1, get b() { return 2 } }; o[s] = 3; Object.defineProperty(o, 'h', { value: 4, enumerable: false }); var d = Object.getOwnPropertyDescriptors(o); log(Object.keys(d).join()); log(d.a.value + ':' + d.a.writable + ':' + typeof d.b.get + ':' + d.h.enumerable + ':' + d[s].value); log(Object.getOwnPropertyDescriptors.name + ':' + Object.getOwnPropertyDescriptors.length); try { Object.getOwnPropertyDescriptors(null); log('nothrow') } catch (e) { log(e instanceof TypeError) }""" "a,b,h,1:true:function:false:3,getOwnPropertyDescriptors:1,true"
    c "polyfill-detection" "array-at" """var a = [1, 2, 3]; log([a.at(0), a.at(-1), a.at(3), a.at(-4), a.at(1.9), a.at('1'), a.at(), a.at(NaN)].join()); log(Array.prototype.at.call({ length: 2, 0: 'x', 1: 'y' }, -1)); log([].at.name + ':' + [].at.length); try { Array.prototype.at.call(null, 0); log('nothrow') } catch (e) { log(e instanceof TypeError) }""" "1,3,,,2,2,1,1,y,at:1,true"
    c "polyfill-detection" "array-last-index-of" """var a = [1, 2, 3, 2, 1]; log([a.lastIndexOf(2), a.lastIndexOf(2, 2), a.lastIndexOf(2, -3), a.lastIndexOf(9), a.lastIndexOf(1, -6), a.lastIndexOf(1, 99), [NaN].lastIndexOf(NaN), a.lastIndexOf(2, undefined)].join()); log([].lastIndexOf.name + ':' + [].lastIndexOf.length)""" "3,1,1,-1,-1,4,-1,-1,lastIndexOf:1"
    c "polyfill-detection" "array-copy-within" """log([1, 2, 3, 4, 5].copyWithin(0, 3).join()); log([1, 2, 3, 4, 5].copyWithin(1, 0).join()); log([1, 2, 3, 4, 5].copyWithin(-2, -3, -1).join()); log([1, 2, 3, 4, 5].copyWithin(0, 1, 2).join()); var a = [1, 2]; log(a.copyWithin(0, 1) === a); log(Array.prototype.copyWithin.call({ length: 3, 0: 'a', 1: 'b', 2: 'c' }, 0, 1)[0]); log([].copyWithin.name + ':' + [].copyWithin.length)""" "4,5,3,4,5,1,1,2,3,4,1,2,3,3,4,2,2,3,4,5,true,b,copyWithin:2"
    c "polyfill-detection" "string-from-code-point" """log(String.fromCodePoint(97, 0x1F600, 0x10FFFF, 0).length); log(String.fromCodePoint(0x1F600) === '😀'); log(String.fromCodePoint()); log(String.fromCodePoint('65', 66.0)); ['-1', 1.5, 0x110000, NaN, 'x', Infinity].forEach(function (v) { try { String.fromCodePoint(v); log('nothrow') } catch (e) { log(e instanceof RangeError) } }); log(String.fromCodePoint.name + ':' + String.fromCodePoint.length)""" "6,true,,AB,true,true,true,true,true,true,fromCodePoint:1"
    c "polyfill-detection" "string-raw" """log(String.raw`a\n${1}b${2}A`); log(String.raw({ raw: ['x', 'y', 'z'] }, 1, 2, 3)); log(String.raw({ raw: 'abc' }, '-', '+')); log(String.raw({ raw: [] }, 1) === ''); log(String.raw({ raw: { length: 2, 0: 'p', 1: 'q' } }, 0)); try { String.raw(); log('nothrow') } catch (e) { log(e instanceof TypeError) } log(String.raw.name + ':' + String.raw.length)""" "a\\n1b2A,x1y2z,a-b+c,true,p0q,true,raw:1"
    c "polyfill-detection" "reflect-apply-construct-validation" """[function () { Reflect.apply(function () {}) }, function () { Reflect.apply(1, null, []) }, function () { Reflect.construct(function () {}) }, function () { Reflect.construct(1, []) }, function () { Reflect.construct(function () {}, [], 1) }].forEach(function (f) { try { f(); log('nothrow') } catch (e) { log(e instanceof TypeError) } }); log(Reflect.apply(function (a, b) { return this.x + a + b }, { x: 1 }, [2, 3])); log(Reflect.apply(Math.max, null, { length: 2, 0: 5, 1: 9 })); function F(a) { this.a = a } function G() {} log(Reflect.construct(F, [7]).a + ':' + (Reflect.construct(F, [1], G) instanceof G) + ':' + Reflect.construct(Date, [0]).getTime()); log(Reflect.apply.name + ':' + Reflect.apply.length + ':' + Reflect.construct.name + ':' + Reflect.construct.length)""" "true,true,true,true,true,6,9,7:true:0,apply:3:construct:2"
    c "polyfill-detection" "string-trim-whitespace-set" """var ws = '\u0009\u000A\u000B\u000C\u000D                　  ﻿'; var non = '​\u0085᠎'; log(['trim', 'trimStart', 'trimEnd', 'trimLeft', 'trimRight'].map(function (m) { return (ws + 'a' + ws)[m]().length + ':' + (non[m]() === non) + ':' + ('\u0000a\u0001'[m]().length) }).join())""" "1:true:3,26:true:3,26:true:3,26:true:3,26:true:3"
    c "polyfill-detection" "parse-float-whitespace" """var ws = '\u0009\u000A\u000B\u000C\u000D\u0020\u00A0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u202F\u205F\u3000\u2028\u2029\uFEFF'; log(parseFloat(ws + '1.5e1x')); log(parseFloat('\u200B1')); log(parseFloat(ws + '-2.5')); log(Number.parseFloat === parseFloat)""" "15,NaN,-2.5,true"
    c "polyfill-detection" "function-expression-named-with-contextual-keyword" """var a = function from(x) { return x ? 1 : from(1) + 1 }; var b = function of() { return 'of' }; var c = function async() { return 'fn' }; var d = function* static() { yield 1 }; log(a(0) + ':' + a.name + ':' + b() + ':' + c() + ':' + d().next().value + ':' + d.name); var o = { from: function from() { return 2 } }; log(o.from())""" "2:from:of:fn:1:static,2"
    c "polyfill-detection" "string-escape-vertical-tab" """log(['\v', '\f', '\b', '\0', '\t', '\r', '\n', '\x41', 'B', '\u{1F600}', '\a', '\'', "\"", '\\'].map(function (s) { return s.length + ':' + s.charCodeAt(0) }).join()); log(`\v`.charCodeAt(0))""" "1:11,1:12,1:8,1:0,1:9,1:13,1:10,1:65,1:66,2:55357,1:97,1:39,1:34,1:92,11"
    // baseline: got 'true,@@s215440,true,symbol'
    x "polyfill-detection" "corejs-symbol-ctor" """var symbol = Symbol('symbol detection'); log(!!Object.getOwnPropertySymbols); log(String(symbol)); log(Object(symbol) instanceof Symbol); log(typeof Object(symbol));""" "true,Symbol(symbol detection),true,object"
    c "polyfill-detection" "corejs-assign-getter" """log(Object.assign({ b: 1 }, Object.assign(Object.defineProperty({}, 'a', { enumerable: true, get: function () { Object.defineProperty(this, 'b', { value: 3, enumerable: false }); } }), { b: 2 })).b)""" "1"
    c "polyfill-detection" "corejs-assign-symbol-order" """var A = {}; var B = {}; var symbol = Symbol('assign detection'); var alphabet = 'abcdefghijklmnopqrst'; A[symbol] = 7; alphabet.split('').forEach(function (chr) { B[chr] = chr; }); log(Object.assign({}, A)[symbol]); log(Object.keys(Object.assign({}, B)).join(''))""" "7,abcdefghijklmnopqrst"
    c "polyfill-detection" "corejs-array-of-generic" """function F() {} log(Array.of.call(F) instanceof F); log(Array.of.call(F, 1, 2).length)""" "true,2"
    c "polyfill-detection" "corejs-concat-spreadable" """log(typeof Symbol.isConcatSpreadable); var array = []; array[Symbol.isConcatSpreadable] = false; log(array.concat()[0] === array); var o = {length: 2, 0: 'a', 1: 'b'}; o[Symbol.isConcatSpreadable] = true; log([1].concat(o).join())""" "symbol,true,1,a,b"
    c "polyfill-detection" "corejs-concat-species" """var array = []; var constructor = array.constructor = {}; constructor[Symbol.species] = function () { return { foo: 1 }; }; log(array.concat(Boolean).foo)""" "1"
    c "polyfill-detection" "corejs-is-regexp-logic" """var r = []; ['startsWith','endsWith','includes'].forEach(function (m) { var regexp = /./; try { '/./'[m](regexp); r.push('nothrow') } catch (e1) { try { regexp[Symbol.match] = false; r.push('/./'[m](regexp)) } catch (e2) { r.push('throw2') } } }); log(r.join())""" "true,true,true"
    c "polyfill-detection" "corejs-trim-forced" """var ws = '\u0009\u000A\u000B\u000C\u000D                　  ﻿'; var non = '​\u0085᠎'; ['trim','trimStart','trimEnd','trimLeft','trimRight'].forEach(function (m) { log(m + ':' + !!ws[m]() + ':' + (non[m]() === non) + ':' + ws[m].name) })""" "trim:false:true:trim,trimStart:false:true:trimStart,trimEnd:false:true:trimEnd,trimLeft:false:true:trimStart,trimRight:false:true:trimEnd"
    c "polyfill-detection" "corejs-parse-float" """var ws = '\u0009\u000A\u000B\u000C\u000D                　  ﻿'; log(1 / parseFloat(ws + '-0')); try { parseFloat(Object(Symbol.iterator)); log('nothrow') } catch (e) { log(e instanceof TypeError) }""" "-Infinity,true"
    c "polyfill-detection" "corejs-parse-int" """var ws = '\u0009\u000A\u000B\u000C\u000D                　  ﻿'; log(parseInt(ws + '08')); log(parseInt(ws + '0x16')); try { parseInt(Object(Symbol.iterator)); log('nothrow') } catch (e) { log(e instanceof TypeError) }""" "8,22,true"
    c "polyfill-detection" "corejs-number-ctor" """log(Number(' 0o1')); log(Number('0b1')); log(Number('+0x1')); log(Number('0x1f')); log(Number('  12  '))""" "1,1,NaN,31,12"
    // baseline: got 'match:null,replace:,search:-1,split:'
    x "polyfill-detection" "corejs-symbol-delegation" """var r = []; ['match','replace','search','split'].forEach(function (KEY) { var O = {}; O[Symbol[KEY]] = function () { return 7; }; r.push(KEY + ':' + ''[KEY](O)) }); log(r.join())""" "match:7,replace:7,search:7,split:7"
    // baseline: got 'PROBE error: Uncaught JavaScript exception in builtin-access len=478: 0xC628 detail=value=TypeError: Cannot read properties of undefined name=TypeError message=Cannot read properties of undefined missingGlobalName=undefined stack...'
    x "polyfill-detection" "corejs-symbol-exec-delegation" """var r = []; ['match','replace','search'].forEach(function (KEY) { var execCalled = false; var re = /a/; re.exec = function () { execCalled = true; return null; }; re[Symbol[KEY]](''); r.push(KEY + ':' + execCalled) }); log(r.join())""" "match:true,replace:true,search:true"
    // baseline: got 'PROBE error: Uncaught JavaScript exception in builtin-access len=544: 0xC628 detail=value=TypeError: Cannot read properties of undefined name=TypeError message=Cannot read properties of undefined missingGlobalName=undefined stack...'
    x "polyfill-detection" "corejs-split-exec-delegation" """var execCalled = false; var re = /a/; var constructor = {}; constructor[Symbol.species] = function () { return re; }; re = { constructor: constructor, flags: '' }; re[Symbol.split] = /./[Symbol.split]; re.exec = function () { execCalled = true; return null; }; re[Symbol.split](''); log(execCalled)""" "true"
    c "polyfill-detection" "corejs-regexp-exec-lastindex" """var re1 = /a/; var re2 = /b*/g; re1.exec('a'); re2.exec('a'); log(re1.lastIndex + ':' + re2.lastIndex); log(/()??/.exec('')[1] === undefined)""" "0:0,true"
    // baseline: got 'a,undefined,null'
    x "polyfill-detection" "corejs-regexp-sticky" """var re = RegExp('a', 'y'); re.lastIndex = 2; log(re.exec('abcd')); log(RegExp('a', 'y').sticky); var re2 = RegExp('^r', 'gy'); re2.lastIndex = 2; log(re2.exec('str'))""" "null,true,null"
    // baseline: got 'undefined,true,s'
    x "polyfill-detection" "corejs-regexp-dotall" """var re = RegExp('.', 's'); log(re.dotAll); log(re.test('\n')); log(re.flags)""" "true,true,s"
    // baseline: got 'PROBE error: Uncaught JavaScript exception in builtin-access len=336: 0xC3C0 detail=value=TypeError: Cannot read properties of null name=TypeError message=Cannot read properties of null missingGlobalName=undefined stack=TypeError...'
    x "polyfill-detection" "corejs-regexp-ncg" """var re = RegExp('(?<a>b)', 'g'); log(re.exec('b').groups.a); log('b'.replace(re, '$<a>c'))""" "b,bc"
    // baseline: got 'true::'
    x "polyfill-detection" "corejs-regexp-flags-getter" """var ok = true; try { RegExp('.', 'd') } catch (e) { ok = false } var O = {}; var calls = ''; var pairs = { dotAll: 's', global: 'g', ignoreCase: 'i', multiline: 'm', sticky: 'y' }; if (ok) pairs.hasIndices = 'd'; for (var key in pairs) (function (key, chr) { Object.defineProperty(O, key, { get: function () { calls += chr; return true; } }) })(key, pairs[key]); var result = Object.getOwnPropertyDescriptor(RegExp.prototype, 'flags').get.call(O); log(ok + ':' + result + ':' + calls)""" "true:dgimsy:dgimsy"
    // baseline: got 'false'
    x "polyfill-detection" "corejs-regexp-test-exec" """var execCalled = false; var re = /[ac]/; re.exec = function () { execCalled = true; return /./.exec.apply(this, arguments); }; log(re.test('abc') === true && execCalled)""" "true"
    // baseline: got '/(?:)/,toString'
    x "polyfill-detection" "corejs-regexp-tostring-generic" """log(/./.toString.call({ source: 'a', flags: 'b' })); log(/./.toString.name)""" "/a/b,toString"
    // baseline: got '[null],{},undefined'
    x "polyfill-detection" "corejs-json-symbols" """var symbol = Symbol('stringify detection'); log(JSON.stringify([symbol])); log(JSON.stringify({ a: symbol })); log(JSON.stringify(Object(symbol)))""" "[null],{},{}"
    c "polyfill-detection" "corejs-json-ill-formed" """log(JSON.stringify('\uDF06\uD834')); log(JSON.stringify('\uDEAD'))""" "\"\\udf06\\ud834\",\"\\udead\""
    c "polyfill-detection" "corejs-reflect-apply-args" """try { Reflect.apply(function () {}); log('nothrow') } catch (e) { log(e instanceof TypeError) }""" "true"
    c "polyfill-detection" "corejs-reflect-construct" """function F() {} log(Reflect.construct(function () {}, [], F) instanceof F); try { Reflect.construct(function () {}); log('nothrow') } catch (e) { log(e instanceof TypeError) }""" "true,true"
    c "polyfill-detection" "corejs-reflect-set-receiver" """var Constructor = function () {}; var object = Object.defineProperty(new Constructor(), 'a', { configurable: true }); log(Reflect.set(Constructor.prototype, 'a', 1, object))""" "false"
    c "polyfill-detection" "corejs-promise-species" """var promise = new Promise(function (resolve) { resolve(1); }); var FakePromise = function (exec) { exec(function () {}, function () {}); }; var constructor = promise.constructor = {}; constructor[Symbol.species] = FakePromise; log(promise.then(function () {}) instanceof FakePromise); log(typeof PromiseRejectionEvent); log(/native code/.test(Function.prototype.toString.call(Promise)))""" "true,undefined,true"
    // JSON, Object.assign, concat, Reflect.set, groupBy, Promise.try, RegExp.escape: spec behaviour behind the detections above.
    c "polyfill-detection" "json-indent" """log(JSON.stringify({a:1,b:[1,{c:2}],d:[],e:{}}, null, 2)); log(JSON.stringify([1,[2]], null, '--')); log(JSON.stringify({a:1}, null, 20).length); log(JSON.stringify({a:[1]}, null, 'abcdefghijklmnop'))""" "{\n  \"a\": 1,\n  \"b\": [\n    1,\n    {\n      \"c\": 2\n    }\n  ],\n  \"d\": [],\n  \"e\": {}\n},[\n--1,\n--[\n----2\n--]\n],20,{\nabcdefghij\"a\": [\nabcdefghijabcdefghij1\nabcdefghij]\n}"
    c "polyfill-detection" "json-replacer" """log(JSON.stringify({a:1,b:2,c:{a:3,b:4}}, ['a','c'])); log(JSON.stringify({a:1,b:2}, function (k, v) { return k === 'a' ? undefined : v })); log(JSON.stringify({a:1,b:[2,3]}, function (k, v) { return typeof v === 'number' ? v * 2 : v })); log(JSON.stringify({1:1,2:2}, [1, '2', 1]))""" "{\"a\":1,\"c\":{\"a\":3}},{\"b\":2},{\"a\":2,\"b\":[4,6]},{\"1\":1,\"2\":2}"
    c "polyfill-detection" "json-tojson" """log(JSON.stringify({toJSON: function () { return 5 }})); log(JSON.stringify(new Date(0))); log(JSON.stringify({d: new Date(86400000), n: {toJSON: function (k) { return 'key:' + k }}})); log(JSON.stringify([{toJSON: function (k) { return k }}]))""" "5,\"1970-01-01T00:00:00.000Z\",{\"d\":\"1970-01-02T00:00:00.000Z\",\"n\":\"key:n\"},[\"0\"]"
    c "polyfill-detection" "json-wrappers-and-skips" """log(JSON.stringify({a: undefined, b: function () {}, c: Symbol('x'), d: null, e: NaN, f: -Infinity})); log(JSON.stringify([undefined, function () {}, Symbol('x')])); log(JSON.stringify(undefined) + ':' + JSON.stringify(function () {}) + ':' + JSON.stringify(Symbol('q')) + ':' + JSON.stringify(null)); log(JSON.stringify({get a() { return 1 }}))""" "{\"d\":null,\"e\":null,\"f\":null},[null,null,null],undefined:undefined:undefined:null,{\"a\":1}"
    c "polyfill-detection" "json-string-escapes" """log(JSON.stringify('\u0001\u001f\u007f "\\\b\t\n\f\r')); log(JSON.stringify('a😀b')); log(JSON.stringify({'k"\n': 1}))""" "\"\\u0001\\u001f \\\"\\\\\\b\\t\\n\\f\\r\",\"a😀b\",{\"k\\\"\\n\":1}"
    c "polyfill-detection" "json-cycle" """var c = {}; c.c = c; try { JSON.stringify(c); log('nothrow') } catch (e) { log(e instanceof TypeError) } var a = [1]; a.push({x: a}); try { JSON.stringify(a); log('nothrow') } catch (e) { log(e instanceof TypeError) } var shared = {s: 1}; log(JSON.stringify({a: shared, b: shared, c: [shared]}))""" "true,true,{\"a\":{\"s\":1},\"b\":{\"s\":1},\"c\":[{\"s\":1}]}"
    c "polyfill-detection" "json-parse-reviver" """log(JSON.stringify(JSON.parse('{"a":[1,2,{"b":null}],"c":3}', function (k, v) { return typeof v === 'number' ? v + 1 : v }))); log(JSON.stringify(JSON.parse('{"a":1,"b":2,"c":[1,2,3]}', function (k, v) { return k === 'a' || v === 2 ? undefined : v }))); var seen = []; JSON.parse('{"x":{"y":[7]}}', function (k, v) { seen.push(k === '' ? '(root)' : k); return v }); log(seen.join())""" "{\"a\":[2,3,{\"b\":null}],\"c\":4},{\"c\":[1,null,3]},0,y,x,(root)"
    c "polyfill-detection" "json-parse-syntax-error" """['{', '', '[1,]', '{"a":1,}', "{'a':1}", 'undefined', '01', '1 2', '"\n"'].forEach(function (t) { try { JSON.parse(t); log('nothrow') } catch (e) { log(e instanceof SyntaxError) } }); log(JSON.parse(' [1, {"a": "b"}] ')[1].a + JSON.parse('null') + JSON.parse('"s"') + JSON.parse('-1.5e2')); log([JSON.parse('1.5E+2'), JSON.parse('[1e3]')[0], 1 / JSON.parse('-0'), JSON.parse('0.5'), JSON.parse('{"a":-12.25e-1}').a, JSON.parse('9007199254740993'), JSON.parse('[0,-7]')[1]].join()); ['1.', '.5', '1e', '-', '+1', '1.e2', '0x1'].forEach(function (t) { try { JSON.parse(t); log('nothrow') } catch (e) { log(e instanceof SyntaxError) } })""" "true,true,true,true,true,true,true,true,true,bnulls-150,150,1000,-Infinity,0.5,-1.225,9007199254740992,-7,true,true,true,true,true,true,true"
    c "polyfill-detection" "object-assign-spec" """var s = Symbol('s'); var src = {a: 1}; src[s] = 2; Object.defineProperty(src, 'h', {value: 3, enumerable: false}); var t = Object.assign({}, src, null, undefined, 'xy', {get g() { return 9 }}); log(Object.keys(t).join() + ':' + t[s] + ':' + t.h + ':' + t.g + ':' + t[0] + t[1]); try { Object.assign(null, {}); log('nothrow') } catch (e) { log(e instanceof TypeError) } log(Object.assign.length + ':' + Object.assign.name); var r = {}; log(Object.assign(r) === r)""" "0,1,a,g:2:undefined:9:xy,true,2:assign,true"
    c "polyfill-detection" "array-of-and-concat" """log(Array.of(1, 2, 3).join() + ':' + Array.of().length + ':' + Array.of(7).length + ':' + Array.of.length); function C(n) { this.made = n } var c = Array.of.call(C, 'a', 'b'); log(c.made + ':' + c.length + ':' + c[1] + ':' + (c instanceof C)); log([1].concat([2, [3]], 4, 'five', {length: 1, 0: 'x'}).length); log([1, , 3].concat([4, , 6]).length + ':' + (1 in [1, , 3].concat([4]))); var sp = [1]; sp.constructor = {}; Object.defineProperty(sp.constructor, Symbol.species, {get: function () { return function (n) { return {viaGetter: n} } }}); log(sp.concat([2]).viaGetter + ':' + sp.concat([2])[1]); log([].concat.length + ':' + [].concat.name)""" "1,2,3:0:1:0,2:2:b:true,6,6:false,0:2,1:concat"
    c "polyfill-detection" "string-search-methods-regexp" """['startsWith', 'endsWith', 'includes'].forEach(function (m) { try { 'abc'[m](/a/); log('nothrow') } catch (e) { log(e instanceof TypeError) } var o = {toString: function () { return 'b' }}; o[Symbol.match] = true; try { 'abc'[m](o); log('nothrow') } catch (e) { log(e instanceof TypeError) } }); log('abc'.startsWith('b', 1) + ':' + 'abc'.endsWith('b', 2) + ':' + 'abc'.includes('a', 1) + ':' + 'abc'.endsWith('c', undefined) + ':' + 'a1'.includes(1) + ':' + ''.startsWith.length + ''.endsWith.length + ''.includes.length)""" "true,true,true,true,true,true,true:true:false:true:true:111"
    c "polyfill-detection" "reflect-set-receiver" """var calls = []; var proto = {set x(v) { calls.push(this === recv ? 'recv' : 'other'); this._x = v }}; var obj = Object.create(proto); var recv = {}; log(Reflect.set(obj, 'x', 1, recv) + ':' + recv._x + ':' + calls.join()); var plain = {a: 1}; var r2 = {}; log(Reflect.set(plain, 'a', 2, r2) + ':' + plain.a + ':' + r2.a); log(Reflect.set(plain, 'b', 3) + ':' + plain.b); var frozen = Object.freeze({q: 1}); log(Reflect.set(frozen, 'q', 2, {}) + ':' + Reflect.set({}, 'k', 1, 5)); try { Reflect.set(1, 'a', 1); log('nothrow') } catch (e) { log(e instanceof TypeError) } log(Reflect.set.length)""" "true:1:recv,true:1:2,true:3,false:false,true,3"
    c "polyfill-detection" "group-by" """var g = Object.groupBy([1, 2, 3, 4, 5], function (v, i) { return v % 2 ? 'odd' : 'even' }); log(Object.keys(g).join() + ':' + g.odd.join('') + ':' + g.even.join('') + ':' + Object.getPrototypeOf(g)); var k1 = {}; var m = Map.groupBy([1, 2, 3], function (v) { return v > 1 ? k1 : 'one' }); log((m instanceof Map) + ':' + m.size + ':' + m.get(k1).join() + ':' + m.get('one').join()); log(Object.keys(Object.groupBy('abca', function (c) { return c })).join() + ':' + Object.groupBy(new Set([1, 2]), function (v, i) { return i }) [1][0]); try { Object.groupBy([1], null); log('nothrow') } catch (e) { log(e instanceof TypeError) } log(Object.groupBy.length + Object.groupBy.name + Map.groupBy.length + Map.groupBy.name)""" "odd,even:135:24:null,true:2:2,3:1,a,b,c:2,true,2groupBy2groupBy"
    c "polyfill-detection" "promise-try" """var out = []; Promise.try(function (a, b) { return a + b }, 1, 2).then(function (v) { out.push('v' + v) }); Promise.try(function () { throw new Error('boom') }).catch(function (e) { out.push('e' + e.message) }); Promise.try(function () { return Promise.resolve(7) }).then(function (v) { out.push('p' + v) }); log((Promise.try(function () {}) instanceof Promise) + ':' + Promise.try.length + ':' + Promise.try.name); Promise.resolve().then(function () {}).then(function () {}).then(function () { log(out.join()) })""" "true:1:try,v3,eboom,p7"
    c "polyfill-detection" "regexp-escape" """log(RegExp.escape('a.b*c') + '|' + RegExp.escape('1+1=2') + '|' + RegExp.escape('_x-y z') + '|' + RegExp.escape('^$\\.*+?()[]{}|/') + '|' + RegExp.escape(',-=<>#&!%:;@~\'`"') + '|' + RegExp.escape('\t\n\v\f\r   ﻿') + '|' + RegExp.escape('😀\uD800') + '|' + RegExp.escape('')); try { RegExp.escape(1); log('nothrow') } catch (e) { log(e instanceof TypeError) } log(RegExp.escape.length + RegExp.escape.name); log(new RegExp(RegExp.escape('a.b')).test('axb') + ':' + new RegExp(RegExp.escape('a.b')).test('a.b'))""" "\\x61\\.b\\*c|\\x31\\+1\\x3d2|_x\\x2dy\\x20z|\\^\\$\\\\\\.\\*\\+\\?\\(\\)\\[\\]\\{\\}\\|\\/|\\x2c\\x2d\\x3d\\x3c\\x3e\\x23\\x26\\x21\\x25\\x3a\\x3b\\x40\\x7e\\x27\\x60\\x22|\\t\\n\\v\\f\\r\\x20\\xa0\\u2028\\ufeff|😀\\ud800|,true,1escape,false:true"
    c "polyfill-detection" "function-has-instance" """var f = Function.prototype[Symbol.hasInstance]; function F() {} var d = Object.getOwnPropertyDescriptor(Function.prototype, Symbol.hasInstance); log(typeof f + ':' + f.call(F, new F()) + ':' + f.call(F, {}) + ':' + f.call(F, 1) + ':' + f.call({}, new F()) + ':' + d.writable + d.enumerable + d.configurable + ':' + f.name + ':' + f.length); log((new F() instanceof F) + ':' + ([] instanceof Array) + ':' + ({} instanceof F))""" "function:true:false:false:false:falsefalsefalse:[Symbol.hasInstance]:1,true:true:false"
    c "polyfill-detection" "promise-then-species" """var p = Promise.resolve(1); var made = 0; function Fake(exec) { made++; var self = this; exec(function (v) { self.v = v }, function (e) { self.e = e }) } p.constructor = {}; p.constructor[Symbol.species] = Fake; var d = p.then(function (v) { return v + 1 }); log((d instanceof Fake) + ':' + made); var q = Promise.resolve(5); log((q.then(function () {}) instanceof Promise) + ':' + (q.catch(function () {}) instanceof Promise) + ':' + (q.finally(function () {}) instanceof Promise)); Promise.resolve().then(function () {}).then(function () {}).then(function () {}).then(function () { log(d.v) })""" "true:1,true:true:true,2"
    c "polyfill-detection" "parse-int-whitespace" """log(parseInt(' ﻿ 08') + ':' + parseInt(' -0x1f') + ':' + parseInt('​1') + ':' + parseInt('  12px') + ':' + parseInt('\n\t z', 36) + ':' + parseInt('') + ':' + Number.parseInt('　7', 8) + ':' + parseInt(' 0b11'))""" "8:-31:NaN:12:35:NaN:7:0"
    c "polyfill-detection" "promise-combinators-iterable" """var out = []; var called = 0; var it = {}; it[Symbol.iterator] = function () { return { next: function () { called++; return { done: true } } } }; Promise.all(it).then(function (v) { out.push('empty' + v.length) }); Promise.all(new Set([1, Promise.resolve(2)])).then(function (v) { out.push(v.join()) }); Promise.race(new Set([Promise.resolve(3)])).then(function (v) { out.push(v) }); Promise.allSettled((function* () { yield 1; yield Promise.reject(2) })()).then(function (v) { out.push(v.map(function (r) { return r.status }).join()) }); Promise.any(new Set([Promise.reject(1), Promise.resolve(4)])).then(function (v) { out.push(v) }); Promise.all('ab').then(function (v) { out.push(v.join('+')) }); var p = Promise.resolve(); for (var i = 0; i < 8; i++) p = p.then(function () {}); p.then(function () { log(called + ':' + out.sort().join('|')) })""" "1:1,2|3|4|a+b|empty0|fulfilled,rejected"
    // ---- inline caches: inherited data and getters, warmed, then the chain changes ----
    c "inline-cache" "ic-data-intermediate-shadow" """var P2={x:'P2'},P1=Object.create(P2),o=Object.create(P1); function r(o){return o.x} var a=''; for(var i=0;i<60;i++)a=r(o); P1.x='P1'; log(a+','+r(o))""" "P2,P1"
    c "inline-cache" "ic-data-holder-write" """var P2={x:'old'},P1=Object.create(P2),o=Object.create(P1); function r(o){return o.x} for(var i=0;i<60;i++)r(o); P2.x='new'; log(r(o))""" "new"
    c "inline-cache" "ic-data-holder-write-warm-write-site" """var P={x:0},o=Object.create(P); function w(p,v){p.x=v} function r(o){return o.x} var s=0; for(var i=0;i<60;i++){w(P,i);s+=r(o)} log(s)""" "1770"
    c "inline-cache" "ic-data-own-shadow" """var P={x:'P'},o=Object.create(P); function r(o){return o.x} for(var i=0;i<60;i++)r(o); o.x='own'; log(r(o)+','+r(Object.create(P)))""" "own,P"
    c "inline-cache" "ic-data-intermediate-define" """var P2={x:'P2'},P1=Object.create(P2),o=Object.create(P1); function r(o){return o.x} for(var i=0;i<60;i++)r(o); Object.defineProperty(P1,'x',{value:'P1def'}); log(r(o))""" "P1def"
    c "inline-cache" "ic-data-holder-delete" """var P2={x:'P2'},P1=Object.create(P2),o=Object.create(P1); function r(o){return o.x} for(var i=0;i<60;i++)r(o); delete P2.x; log(r(o))""" "undefined"
    c "inline-cache" "ic-data-intermediate-set-prototype-of" """var P2={x:'P2'},Q={x:'Q'},P1=Object.create(P2),o=Object.create(P1); function r(o){return o.x} for(var i=0;i<60;i++)r(o); Object.setPrototypeOf(P1,Q); log(r(o)); P1.__proto__=P2; log(r(o))""" "Q,P2"
    c "inline-cache" "ic-data-receiver-dictionary-gains-own" """var P={x:'P'},o=Object.create(P); for(var i=0;i<64;i++)o['k'+i]=i; function r(o){return o.x} var a=''; for(var i=0;i<60;i++)a=r(o); o.x='own'; log(a+','+r(o))""" "P,own"
    c "inline-cache" "ic-data-intermediate-dictionary-gains-property" """var P2={x:'P2'},P1=Object.create(P2),o=Object.create(P1); for(var i=0;i<64;i++)P1['k'+i]=i; function r(o){return o.x} for(var i=0;i<60;i++)r(o); P1.x='P1'; log(r(o)); P1.k70=1; log(r(o))""" "P1,P1"
    c "inline-cache" "ic-data-receivers-with-different-prototypes" """function mk(v){var P={x:v};return Object.create(P)} var os=[mk('a'),mk('b'),mk('c')]; function r(o){return o.x} var s=''; for(var i=0;i<60;i++)s=r(os[0])+r(os[1])+r(os[2]); log(s)""" "abc"
    c "inline-cache" "ic-data-string-primitive-intermediate" """Object.prototype.icProbe='OP'; function r(s){return s.icProbe} var a=''; for(var i=0;i<60;i++)a=r('abc'); String.prototype.icProbe='SP'; log(a+','+r('abc'))""" "OP,SP"
    c "inline-cache" "ic-getter-prototype-this-is-receiver" """class A{constructor(v){this.v=v} get x(){return this.v}} var os=[new A(1),new A(2),new A(3)]; function r(o){return o.x} var s=0; for(var i=0;i<60;i++)for(var j=0;j<3;j++)s+=r(os[j]); log(s)""" "360"
    c "inline-cache" "ic-getter-depth-two" """var P2={},P1=Object.create(P2); Object.defineProperty(P2,'x',{get:function(){return 'g:'+this.t},configurable:true}); var o=Object.create(P1); o.t=1; var o2=Object.create(P1); o2.t=2; function r(o){return o.x} var a=''; for(var i=0;i<60;i++)a=r(o)+r(o2); log(a)""" "g:1g:2"
    c "inline-cache" "ic-getter-redefined-on-holder" """var P={}; Object.defineProperty(P,'x',{get:function(){return 'g1'},configurable:true}); var o=Object.create(P); function r(o){return o.x} var a=''; for(var i=0;i<60;i++)a=r(o); Object.defineProperty(P,'x',{get:function(){return 'g2'},configurable:true}); log(a+','+r(o))""" "g1,g2"
    c "inline-cache" "ic-getter-replaced-by-data" """var P={}; Object.defineProperty(P,'x',{get:function(){return 'g'},configurable:true}); var o=Object.create(P); function r(o){return o.x} for(var i=0;i<60;i++)r(o); Object.defineProperty(P,'x',{value:'data',configurable:true}); log(r(o))""" "data"
    c "inline-cache" "ic-getter-deleted" """var P={}; Object.defineProperty(P,'x',{get:function(){return 'g'},configurable:true}); var o=Object.create(P); function r(o){return o.x} for(var i=0;i<60;i++)r(o); delete P.x; log(r(o))""" "undefined"
    c "inline-cache" "ic-getter-shadowed-on-receiver" """var P={}; Object.defineProperty(P,'x',{get:function(){return 'g'},configurable:true}); var o=Object.create(P); function r(o){return o.x} for(var i=0;i<60;i++)r(o); Object.defineProperty(o,'x',{value:'own'}); log(r(o)+','+r(Object.create(P)))""" "own,g"
    c "inline-cache" "ic-getter-shadowed-on-intermediate" """var P2={}; Object.defineProperty(P2,'x',{get:function(){return 'g2'},configurable:true}); var P1=Object.create(P2),o=Object.create(P1); function r(o){return o.x} for(var i=0;i<60;i++)r(o); Object.defineProperty(P1,'x',{get:function(){return 'g1'}}); log(r(o)); var Q=Object.create(P2); Q.x='ignored'; log(Object.create(Q).x)""" "g1,g2"
    c "inline-cache" "ic-getter-intermediate-set-prototype-of" """var P2={},Q={}; Object.defineProperty(P2,'x',{get:function(){return 'P2'}}); Object.defineProperty(Q,'x',{get:function(){return 'Q'}}); var P1=Object.create(P2),o=Object.create(P1); function r(o){return o.x} for(var i=0;i<60;i++)r(o); Object.setPrototypeOf(P1,Q); log(r(o)); Object.setPrototypeOf(o,P2); log(r(o))""" "Q,P2"
    c "inline-cache" "ic-getter-that-throws" """var n=0; class A{get x(){n++; if(n%25===0)throw new Error('e'+n); return n}} var o=new A(); function r(o){return o.x} var s=0,e=''; for(var i=0;i<60;i++){try{s+=r(o)}catch(x){e+=x.message}} log(s+','+e)""" "1755,e25e50"
    c "inline-cache" "ic-getter-on-proxy-target-and-prototype" """var T={}; Object.defineProperty(T,'x',{get:function(){return 'T:'+(this===T)}}); var p=new Proxy(T,{get:function(t,k,rc){return k==='x'?'trap':Reflect.get(t,k,rc)}}); function r(o){return o.x} var a=''; for(var i=0;i<60;i++)a=r(p)+','+r(T); log(a); var q=new Proxy(T,{}); for(var i=0;i<60;i++)a=r(q); log(a)""" "trap,T:true,T:false"
    c "inline-cache" "ic-getter-on-string-prototype" """Object.defineProperty(String.prototype,'icLen',{get:function(){return this.length},configurable:true}); function r(s){return s.icLen} var t=0; for(var i=0;i<60;i++)t+=r('abc'); Object.defineProperty(String.prototype,'icLen',{get:function(){return -1},configurable:true}); log(t+','+r('abc'))""" "180,-1"
    c "inline-cache" "ic-getter-on-function-prototype" """Object.defineProperty(Function.prototype,'icName',{get:function(){return 'f:'+this.name},configurable:true}); function foo(){} function r(f){return f.icName} var a=''; for(var i=0;i<60;i++)a=r(foo); Object.defineProperty(Function.prototype,'icName',{get:function(){return 'g'},configurable:true}); log(a+','+r(foo))""" "f:foo,g"
    c "inline-cache" "ic-getter-setter-only-reads-undefined" """var P={}; Object.defineProperty(P,'x',{set:function(v){},configurable:true}); var o=Object.create(P); function r(o){return o.x} var a; for(var i=0;i<60;i++)a=r(o); log(a)""" "undefined"
    c "inline-cache" "ic-getter-method-call-through-getter" """class A{get f(){var self=this;return function(){return self.v}}} var o=new A(); o.v=7; var s=0; for(var i=0;i<60;i++)s+=o.f(); log(s)""" "420"
    c "gc-stress" "ic-getter-prototypes-recreated-across-collections" """function r(o){return o.x} var s=0; for(var i=0;i<200;i++){var P={}; (function(i){Object.defineProperty(P,'x',{get:function(){return i}})})(i); var o=Object.create(P); s+=r(o)+r(o); if(i%10===0)gc()} log(s)""" "39800"
    c "gc-stress" "ic-data-prototypes-recreated-across-collections" """function r(o){return o.x} var s=0; for(var i=0;i<200;i++){var P={x:i}; var o=Object.create(P); s+=r(o)+r(o); if(i%10===0)gc()} log(s)""" "39800"
    // ---- inline caches: own slots on every tier, prototype dynamic maps, own getters ----
    c "inline-cache" "ic-own-slots-zero-to-six-warm" """function mk(i){return {a:i,b:i+1,c:i+2,d:i+3,e:i+4,f:i+5,g:i+6}} var os=[mk(0),mk(10),mk(20)]; function rd(o){return o.a+','+o.b+','+o.c+','+o.d+','+o.e+','+o.f+','+o.g} var last='',bad=0; for(var i=0;i<300;i++){var r=rd(os[i%3]); if(r!==rd(os[i%3]))bad++; last=r} log(last+'|'+rd(os[0])+'|bad='+bad)""" "20,21,22,23,24,25,26|0,1,2,3,4,5,6|bad=0"
    c "inline-cache" "ic-proto-dynmap-named-write-warm" """var P={}; var k='d'+'x'; P[k]=0; var o=Object.create(P); function w(p,v){p.dx=v} function r(o){return o.dx} var s=0; for(var i=0;i<60;i++){w(P,i);s+=r(o)} log(s)""" "1770"
    c "inline-cache" "ic-proto-dynmap-computed-write-warm" """var P={}; var k='d'+'x'; P[k]=0; var o=Object.create(P); function w(p,v){p[k]=v} function r(o){return o.dx} var s=0; for(var i=0;i<60;i++){w(P,i);s+=r(o)} log(s)""" "1770"
    c "inline-cache" "ic-proto-dynmap-delete-and-readd" """var P={}; var k='d'+'x'; P[k]='a'; var o=Object.create(P); function r(o){return o.dx} var a=''; for(var i=0;i<60;i++)a=r(o); Reflect.deleteProperty(P,k); var b=r(o); P[k]='c'; log(a+','+b+','+r(o))""" "a,undefined,c"
    c "inline-cache" "ic-proto-dynmap-intermediate-shadow" """var P2={}; var k='d'+'x'; P2[k]='P2'; var P1=Object.create(P2); P1['z'+'z']=1; var o=Object.create(P1); function r(o){return o.dx} var a=''; for(var i=0;i<60;i++)a=r(o); P1[k]='P1'; log(a+','+r(o))""" "P2,P1"
    c "inline-cache" "ic-proto-dynmap-getter" """var P={}; P['z'+'z']=1; var k='d'+'x'; Object.defineProperty(P,k,{get:function(){return 'g'+this.t},configurable:true}); var o=Object.create(P); o.t=1; function r(o){return o.dx} var a=''; for(var i=0;i<60;i++)a=r(o); o.t=2; var b=r(o); Object.defineProperty(P,k,{value:'data',configurable:true}); log(a+','+b+','+r(o))""" "g1,g2,data"
    c "inline-cache" "ic-proto-dynmap-defineproperty-value" """var P={}; var k='d'+'x'; P[k]=1; var o=Object.create(P); function r(o){return o.dx} var s=0; for(var i=0;i<60;i++)s+=r(o); Object.defineProperty(P,k,{value:100}); log(s+','+r(o))""" "60,100"
    c "inline-cache" "ic-own-getter-this-is-receiver" """var os=[]; for(var j=0;j<3;j++)os.push({v:j+1,get x(){return this.v}}); function r(o){return o.x} var s=0; for(var i=0;i<60;i++)for(var j=0;j<3;j++)s+=r(os[j]); os[0].v=10; log(s+','+r(os[0]))""" "360,10"
    c "inline-cache" "ic-own-getter-redefined" """var o={}; Object.defineProperty(o,'x',{get:function(){return 'g1'},configurable:true}); function r(o){return o.x} var a=''; for(var i=0;i<60;i++)a=r(o); Object.defineProperty(o,'x',{get:function(){return 'g2'},configurable:true}); log(a+','+r(o))""" "g1,g2"
    c "inline-cache" "ic-own-getter-deleted" """var o={y:1}; Object.defineProperty(o,'x',{get:function(){return 'g'},configurable:true}); function r(o){return o.x} var a=''; for(var i=0;i<60;i++)a=r(o); Reflect.deleteProperty(o,'x'); log(a+','+r(o))""" "g,undefined"
    c "inline-cache" "ic-own-getter-replaced-by-data" """var o={}; Object.defineProperty(o,'x',{get:function(){return 'g'},configurable:true}); function r(o){return o.x} var a=''; for(var i=0;i<60;i++)a=r(o); Object.defineProperty(o,'x',{value:'data',configurable:true}); log(a+','+r(o))""" "g,data"
    c "inline-cache" "ic-own-data-replaced-by-getter" """var o={x:'data'}; function r(o){return o.x} var a=''; for(var i=0;i<60;i++)a=r(o); Object.defineProperty(o,'x',{get:function(){return 'g'},configurable:true}); log(a+','+r(o))""" "data,g"
    c "inline-cache" "ic-own-getter-receiver-changes-shape" """var o={v:1,get x(){return this.v}}; function r(o){return o.x} var s=0; for(var i=0;i<60;i++){s+=r(o); if(i===30){o.y=2; o.v=5}} var p={v:7,get x(){return this.v*2}}; log(s+','+r(o)+','+r(p))""" "176,5,14"
    c "inline-cache" "ic-own-getter-many-shapes" """function mk(n){var o={}; for(var j=0;j<n;j++)o['p'+j]=j; Object.defineProperty(o,'x',{get:function(){return n}}); return o} var os=[]; for(var n=0;n<7;n++)os.push(mk(n)); function r(o){return o.x} var s=0; for(var i=0;i<60;i++)for(var n=0;n<7;n++)s+=r(os[n]); log(s)""" "1260"
    c "inline-cache" "ic-own-getter-and-data-mixed-shapes" """var os=[{x:1},{a:0,get x(){return 2}},{a:0,b:0,x:3},{get x(){return 4},b:1}]; function r(o){return o.x} var s=0; for(var i=0;i<60;i++)for(var j=0;j<4;j++)s+=r(os[j]); log(s)""" "600"
    c "inline-cache" "ic-own-setter-only-reads-undefined" """var o={set x(v){}}; function r(o){return o.x} var a; for(var i=0;i<60;i++)a=r(o); log(a)""" "undefined"
    c "inline-cache" "ic-own-getter-on-global-with-setter" """var store=0; Object.defineProperty(globalThis,'icGx',{get:function(){return store+1},set:function(v){store=v},configurable:true}); function r(){return icGx} function w(v){icGx=v} var s=0; for(var i=0;i<60;i++){w(i);s+=r()} log(s+','+store)""" "1830,59"
    c "inline-cache" "ic-own-getter-write-site-same-name" """var store=0; var o={get x(){return store},set x(v){store=v*2}}; function r(o){return o.x} function w(o,v){o.x=v} var s=0; for(var i=0;i<60;i++){w(o,i);s+=r(o)} log(s+','+Object.getOwnPropertyDescriptor(o,'x').get.call(o))""" "3540,118"
    c "inline-cache" "ic-own-getter-method-call" """var o={v:7,get f(){var self=this;return function(){return self.v}}}; var s=0; for(var i=0;i<60;i++)s+=o.f(); log(s)""" "420"
    c "inline-cache" "ic-own-getter-that-throws" """var n=0; var o={get x(){n++; if(n%25===0)throw new Error('e'+n); return n}}; function r(o){return o.x} var s=0,e=''; for(var i=0;i<60;i++){try{s+=r(o)}catch(x){e+=x.message}} log(s+','+e)""" "1755,e25e50"
    c "gc-stress" "ic-own-getter-objects-recreated-across-collections" """function r(o){return o.x} var s=0; for(var i=0;i<200;i++){var o={}; (function(i){Object.defineProperty(o,'x',{get:function(){return i}})})(i); s+=r(o)+r(o); if(i%10===0)gc()} log(s)""" "39800"
    c "class-super" "class-super-parent-returns-object" """class A{constructor(){return {tag:'a'}}} class B extends A{constructor(){super(); this.b=1}} var o=new B(); log(o.tag+','+o.b+','+(o instanceof B)+','+(o instanceof A)+','+Object.keys(o).join())""" "a,1,false,false,tag,b"
    c "class-super" "class-super-parent-returns-object-implicit" """var ret={tag:'r'}; class A{constructor(){this.x=1; return ret}} class B extends A{} var o=new B(); log((o===ret)+','+o.x+','+(o instanceof B))""" "true,undefined,false"
    c "class-super" "class-super-parent-returns-primitive" """class A{constructor(){this.a=1; return 42}} class B extends A{constructor(){var r=super(); this.b=(r===this)}} var o=new B(); log(o.a+','+o.b+','+(o instanceof B)+','+(o instanceof A))""" "1,true,true,true"
    // xfail, also on master: a private field is stored under its numeric id as an ordinary,
    // enumerable property key (`#p` is key "1"), so Object.keys lists it. Error: an instance of
    // a class extending Error is made by `new` and initialized by Error as a function; it does
    // not get Error's brand (Object.prototype.toString gives [object Object]).
    c "class-super" "class-super-fields-on-returned-object" """var ret={}; class A{constructor(){return ret}} class B extends A{f=1; g=this.f+1; #p=3; getP(){return this.#p}} var o=new B(); log((o===ret)+','+ret.f+','+ret.g+','+Object.keys(ret).join()+','+(B.prototype.getP.call(ret)))""" "true,1,2,f,g,3"
    c "class-super" "class-super-fields-after-super" """var seen; class A{constructor(){seen=this.f}} class B extends A{f=7; constructor(){super(); this.h=this.f}} var o=new B(); log(seen+','+o.f+','+o.h)""" "undefined,7,7"
    c "class-super" "class-super-twice-throws" """class A{constructor(){A.n=(A.n||0)+1}} class B extends A{constructor(){super(); try{super()}catch(e){this.e=(e instanceof ReferenceError)}}} var o=new B(); log(o.e+','+A.n)""" "true,2"
    c "class-super" "class-super-missing-throws" """class A{} class B extends A{constructor(){}} try{new B(); log('no')}catch(e){log(e instanceof ReferenceError)}""" "true"
    c "class-super" "class-super-arrow-sees-this" """var ret={k:'ret'}; class A{constructor(){return ret}} class B extends A{constructor(){var f=()=>this; super(); this.same=(f()===ret); var g=()=>this.k; this.k2=g()}} var o=new B(); log((o===ret)+','+o.same+','+o.k2)""" "true,true,ret"
    c "class-super" "class-super-in-arrow" """class A{constructor(v){this.v=v}} class B extends A{constructor(){var call=()=>super(5); call(); this.w=this.v+1}} var o=new B(); log(o.v+','+o.w+','+(o instanceof B))""" "5,6,true"
    c "class-super" "class-super-extends-function-returning-object" """function F(){this.ignored=1; return {fromF:true}} class B extends F{constructor(){super(); this.b=2}} var o=new B(); log(o.fromF+','+o.b+','+o.ignored+','+(o instanceof B))""" "true,2,undefined,false"
    c "class-super" "class-super-new-target-reaches-parent" """var t; class A{constructor(){t=new.target}} class B extends A{} new B(); log((t===B)+','+(new B() instanceof B))""" "true,true"
    c "class-super" "class-super-function-parent-new-target" """var t; function F(){t=new.target; this.x=1} class B extends F{} var o=new B(); log((t===B)+','+o.x+','+(o instanceof B))""" "true,1,true"
    c "class-super" "class-super-derived-returns-object" """class A{} class B extends A{constructor(){super(); return {own:1}}} var o=new B(); log(o.own+','+(o instanceof B))""" "1,false"
    c "class-super" "class-super-derived-returns-undefined" """class A{} class B extends A{constructor(){super(); this.z=1; return undefined}} var o=new B(); log(o.z+','+(o instanceof B))""" "1,true"
    c "class-super" "class-super-three-levels-return" """var ret={}; class A{constructor(){return ret}} class B extends A{b=1} class C extends B{c=2; constructor(){super(); this.d=3}} var o=new C(); log((o===ret)+','+o.b+','+o.c+','+o.d)""" "true,1,2,3"
    c "class-super" "class-super-js-parent-returns-existing-instance" """class A{constructor(){if(A.i)return A.i; A.i=this; this.a=1}} var a=new A(); class B extends A{constructor(){super(); this.b=2}} var b=new B(); log((b===a)+','+(Object.getPrototypeOf(a)===A.prototype)+','+(b instanceof B)+','+a.b)""" "true,true,false,2"
    c "class-super" "class-super-extends-error" """class E extends Error{constructor(m){super(m); this.extra=1}} var e=new E('boom'); log(e.message+','+e.extra+','+(e instanceof E)+','+(e instanceof Error)+','+Object.prototype.toString.call(e))""" "boom,1,true,true,[object Error]"
    c "class-super" "class-super-extends-array" """class L extends Array{sum(){var s=0; for(var x of this)s+=x; return s}} var l=new L(); l.push(1,2,3); log(l.length+','+l.sum()+','+Array.isArray(l)+','+(l instanceof L))""" "3,6,true,true"
    c "class-super" "class-super-extends-array-species" """class B extends Array{} var b=new B(); b.push(1,2,3); log(b.length); log(b instanceof B); log(b instanceof Array); log(Array.isArray(b)); log(Object.getPrototypeOf(b)===B.prototype); var m=b.map(function(x){return x*2}); log(m instanceof B); log(m.join()); var f=b.filter(function(x){return x>1}); log(f instanceof B); log(f.length); var fr=B.from([4,5]); log(fr instanceof B); log(fr.join()); var o=B.of(7,8); log(o instanceof B); log(o.length); b.length=1; log(b.join()); b[5]=9; log(b.length); log(b.constructor===B); log(String(b.slice(0,1) instanceof B)); log(b.concat([1]) instanceof B); class C extends B{ last(){ return this[this.length-1] } } var c=new C(3); log(c.length); c.push('z'); log(c.last()); log(c instanceof B); var n=new B(1,2); log(n.length+':'+n.join()); log(JSON.stringify(b)); log([...new B(1,2,3)].length); log(Object.prototype.toString.call(b));""" "3,true,true,true,true,true,2,4,6,true,2,true,4,5,true,2,1,6,true,true,true,3,z,true,2:1,2,[1,null,null,null,null,9],3,[object Array]"
    c "class-super" "class-super-extends-array-from-of-species" """class N extends Array{} Object.defineProperty(N, Symbol.species, {get(){return Array}}); var n=new N(1,2,3); log(n.map(function(x){return x}) instanceof N); log(n.filter(function(){return true}).constructor===Array); class B extends Array{} var b=B.from(new Set([1,2])); log(b instanceof B); log(b.length); var m=B.from([1,2],function(x){return x*10}); log(m.join()); log(B.of(3).constructor===B); var s=b.slice(); log(s instanceof B); var sp=b.splice(0,1); log(sp instanceof B); log(sp.join()); log(b.join()); log(b.flat() instanceof B); log(b.flatMap(function(x){return [x,x]}).join()); log(new B(3).fill(0).join()); log([].concat(b) instanceof B); log(b.concat([9]) instanceof B);""" "false,true,true,2,10,20,true,true,true,1,2,true,2,2,0,0,0,false,true"
    c "class-super" "class-super-extends-array-fields-and-private" """class P extends Array{#n=1; tag='t'; get n(){return this.#n} bump(){this.#n++; return this.#n} static has(o){return #n in o}} var p=new P(1,2); p.bump(); log(p.length+','+p.tag+','+p.n+','+P.has(p)+','+P.has([])+','+Object.keys(p).join('|')+','+JSON.stringify(p)+','+Array.isArray(p))""" "2,t,2,true,false,0|1|tag,[1,2],true"
    c "class-super" "derived-constructor-return-primitive-throws" """class A{constructor(){}} class D extends A{constructor(){super(); return 1}} try{ new D(); log('no') }catch(e){ log(e instanceof TypeError) } class E extends A{constructor(){super(); return undefined}} log(new E() instanceof E); class F extends A{constructor(){super(); return {z:1}}} log(new F().z); class G extends A{constructor(){super(); return null}} try{ new G(); log('no') }catch(e){ log(e instanceof TypeError) } class H extends A{constructor(){ return 'x' }} try{ new H(); log('no') }catch(e){ log(e instanceof TypeError) } class I extends A{constructor(){super(); return Symbol()}} try{ new I(); log('no') }catch(e){ log(e.constructor.name) } class J{constructor(){ return 5 }} log(typeof new J());""" "true,true,1,true,true,TypeError,object"
    c "class-super" "array-set-prototype-of" """var a=[1,2]; var P={hi(){return 'hi'+this.length}}; Object.setPrototypeOf(a,P); log(a.hi()); log(Object.getPrototypeOf(a)===P); log(a instanceof Array); log(Array.isArray(a)); log(a.push===undefined); Object.setPrototypeOf(a,Array.prototype); log(a.push(3)); log(Object.keys(a).join('|')); var b=[]; Object.setPrototypeOf(b,null); log(Object.getPrototypeOf(b)); log(b.push); b.x=1; log(Object.keys(b).join('|')); var c=[5]; c.__proto__=P; log(c.hi()); log(c.__proto__===P); var d=[1]; d.foo=1; Object.setPrototypeOf(d,P); log(d.foo+d.hi()); log(JSON.stringify(Object.getOwnPropertyNames(d))); for (var k in d) log('k'+k);""" """hi2,true,false,true,true,3,0|1|2,null,undefined,x,hi1,true,1hi1,["0","length","foo"],k0,kfoo,khi"""
    c "class-super" "array-prototype-lookups-in-and-large" """var P={hi:1}; var a=[1]; Object.setPrototypeOf(a,P); log('hi' in a); log('push' in a); log(a.hasOwnProperty === Object.prototype.hasOwnProperty); log(Object.prototype.hasOwnProperty.call(a,'hi')); log(P.isPrototypeOf(a)); log(Array.prototype.isPrototypeOf(a)); log(Reflect.getPrototypeOf(a)===P); log(a.__proto__===P); a.__proto__=Array.prototype; log(Object.getPrototypeOf(a)===Array.prototype); log(a.push(2)); class C extends Array{} var c=new C(); log(c.__proto__===C.prototype); log(c.constructor.name); var k=[]; for(var x in c) k.push(x); log(k.length); var big=new C(); for(var i=0;i<70000;i++) big.push(i); log(big instanceof C); log(big.length); log(Object.getPrototypeOf(big)===C.prototype);""" "true,false,true,false,true,false,true,true,true,2,true,C,0,true,70000,true"
    c "class-super" "array-subclass-tostring-after-growth" """var T=Object.prototype.toString; class B extends Array{} var b=new B(); b.push(1,2,3); log(T.call(b)); b.length=1; log(T.call(b)); b[5]=9; log(T.call(b)+b.length+(b instanceof B)); log(JSON.stringify(b)); log(T.call(b)); log([...new B(1,2,3)].length); log(T.call(b));""" "[object Array],[object Array],[object Array]6true,[1,null,null,null,null,9],[object Array],3,[object Array]"
    c "proxy-instanceof" "proxy-proto-accessor-uses-traps" """var log2=[]; var P={a:1}; var Q={b:2}; var t={}; var p=new Proxy(t,{getPrototypeOf(tg){ log2.push('get'); return P }, setPrototypeOf(tg,v){ log2.push('set'); return Reflect.setPrototypeOf(tg,v) }}); log(p.__proto__===P); p.__proto__=Q; log(Object.getPrototypeOf(t)===Q); log(log2.join()); var p2=new Proxy({},{}); p2.__proto__=Q; log(Object.getPrototypeOf(p2)===Q); log(p2.__proto__===Q);""" "true,true,get,set,true,true"
    c "class-private" "private-members-on-array-and-regexp" """class Base{constructor(o){return o}} class W extends Base{#x=1; static has(o){return #x in o} getX(){return this.#x} setX(v){this.#x=v} #m(){return 'm'+this.length} callM(){return this.#m()} get #g(){return this.#x*10} gg(){return this.#g}} var a=new W([1,2]); log(Array.isArray(a)); log(W.has(a)); log(a.length); a.setX ? 0:0; log(W.prototype.getX.call(a)); W.prototype.setX.call(a,5); log(W.prototype.getX.call(a)); log(W.prototype.callM.call(a)); log(W.prototype.gg.call(a)); var r=new W(/ab/g); log(W.has(r)); log(W.prototype.getX.call(r)); log(W.prototype.callM.call(r)); log(r.test('ab')); log(W.has([])); try{ W.prototype.getX.call([]) }catch(e){ log(e instanceof TypeError) } log(Object.keys(a).join('|')); log(JSON.stringify(a));""" "true,true,2,1,5,m2,50,true,1,mundefined,true,false,true,0|1,[1,2]"
    c "gc-stress" "array-prototypes-and-private-members-across-collections" """class S extends Array{constructor(){super()} sum(){var t=0; for(var x of this)t+=x; return t}} var xs=[]; for(var i=0;i<300;i++){var s=new S(); s.push(i,1); xs.push(s); if(i%50===0) gc()} gc(); var bad=0; for(var j=0;j<xs.length;j++){ if(!(xs[j] instanceof S)||xs[j].sum()!==j+1||Object.getPrototypeOf(xs[j])!==S.prototype) bad++ } var P={k(){return this.length}}; var ys=[]; for(var i=0;i<200;i++){var a=[i]; Object.setPrototypeOf(a,P); ys.push(a)} gc(); for(var j=0;j<ys.length;j++){ if(ys[j].k()!==1||ys[j][0]!==j) bad++ } class Q{#v; constructor(v){this.#v=v} static v(o){return o.#v}} class R extends Q{constructor(a){return a}} log(bad)""" "0"
    c "class-super" "class-super-extends-map" """class M extends Map{constructor(){super(); this.set('a',1)}} var m=new M(); log(m.get('a')+','+m.size+','+(m instanceof M))""" "1,1,true"
    c "class-super" "class-super-extends-error-brand" """class E extends TypeError{constructor(m){super(m); this.name='E'}} var e=new E('bad'); log(Object.prototype.toString.call(e)+','+Object.prototype.toString.call(new RangeError('r'))+','+Object.prototype.toString.call(Object.create(Error.prototype))+','+(e instanceof TypeError)+','+e.message+','+String(e)+','+(typeof e.stack))""" "[object Error],[object Error],[object Object],true,bad,E: bad,string"
    c "proxy-instanceof" "proxy-get-prototype-of-trap" """var P={tag:'p'}; var calls=0; var px=new Proxy({}, {getPrototypeOf:function(t){calls++; return P}}); log((Object.getPrototypeOf(px)===P)+','+(Reflect.getPrototypeOf(px)===P)+','+P.isPrototypeOf(px)+','+calls)""" "true,true,true,3"
    c "proxy-instanceof" "proxy-get-prototype-of-default" """var t=[]; var px=new Proxy(t, {}); log((Object.getPrototypeOf(px)===Array.prototype)+','+(px instanceof Array))""" "true,true"
    c "proxy-instanceof" "proxy-instanceof-walks-trap" """function C(){} var px=new Proxy({}, {getPrototypeOf:function(){return C.prototype}}); log((px instanceof C)+','+(px instanceof Object)+','+C.prototype.isPrototypeOf(px))""" "true,true,true"
    c "proxy-instanceof" "proxy-own-keys-trap" """var px=new Proxy({a:1,b:2}, {ownKeys:function(t){return ['b','a','z']}, getOwnPropertyDescriptor:function(t,k){return k==='z'?undefined:{value:t[k],enumerable:true,configurable:true}}}); var fi=[]; for(var k in px)fi.push(k); log(Object.keys(px).join()+'|'+Reflect.ownKeys(px).join()+'|'+Object.getOwnPropertyNames(px).join()+'|'+fi.join())""" "b,a|b,a,z|b,a,z|b,a"
    c "proxy-instanceof" "instanceof-symbol-hasinstance" """var Even={[Symbol.hasInstance]:function(v){return v%2===0}}; class K{static [Symbol.hasInstance](v){return v==='k'}} var r=[2 instanceof Even, 3 instanceof Even, 'k' instanceof K, ({}) instanceof K]; try{({}) instanceof {}}catch(e){r.push(e instanceof TypeError)} log(r.join())""" "true,false,true,false,true"
    c "proxy-instanceof" "instanceof-hasinstance-truthiness-and-this" """var seen; var F=function(){}; Object.defineProperty(F,Symbol.hasInstance,{value:function(v){seen=this; return 1}}); log((({}) instanceof F)+','+(seen===F)+','+(Function.prototype[Symbol.hasInstance].call(F,new F())))""" "true,true,true"
    c "proxy-instanceof" "instanceof-proxy-with-hasinstance" """var Fake=new Proxy(function(){}, {get:function(t,k){if(k===Symbol.hasInstance)return function(v){return v&&v.fake===true}; return t[k]}}); log((({fake:true}) instanceof Fake)+','+(({}) instanceof Fake))""" "true,false"
    c "class-private" "private-invisible-to-reflection" """class A{#x=1; #m(){return 2} y=3; get(){return this.#x+this.#m()}} var a=new A(); var k=[]; for(var p in a)k.push(p); log(Object.keys(a).join()+'|'+k.join()+'|'+JSON.stringify(a)+'|'+Object.getOwnPropertyNames(a).join()+'|'+Reflect.ownKeys(a).length+'|'+Object.keys(Object.assign({},a)).join()+'|'+Object.keys({...a}).join()+'|'+a.get())""" """y|y|{"y":3}|y|1|y|y|3"""
    c "class-private" "private-numeric-key-no-collision" """class A{#x='p'; read(){return this.#x}} var a=new A(); a[1]='n'; a['1']='s'; log(a.read()+','+a[1]+','+('1' in a)+','+Object.keys(a).join())""" "p,s,true,1"
    c "class-private" "private-brand-check-throws" """class A{#x=1; static read(o){return o.#x} static write(o){o.#x=2}} var r=[]; try{A.read({})}catch(e){r.push(e instanceof TypeError)} try{A.write({})}catch(e){r.push(e instanceof TypeError)} r.push(A.read(new A())); log(r.join())""" "true,true,1"
    c "class-private" "private-in-brand" """class A{#x; static has(o){return #x in o}} var r=[A.has(new A()),A.has({})]; try{A.has(1)}catch(e){r.push(e instanceof TypeError)} log(r.join())""" "true,false,true"
    c "class-private" "private-undefined-field" """class A{#x; #y=undefined; get(){return [this.#x,this.#y,#x in this].join(':')} set(){this.#x=undefined; return this.#x}} var a=new A(); log(a.get()+','+a.set())""" "::true,undefined"
    c "class-private" "private-compound-update" """class A{#n=1; run(){this.#n+=4; this.#n++; ++this.#n; this.#n*=2; var o=this.#n--; return o+':'+this.#n}} log(new A().run())""" "14:13"
    c "class-private" "private-accessors" """class A{#v=1; get #x(){return this.#v*10} set #x(n){this.#v=n} run(){this.#x=5; var r=this.#x; this.#x+=1; return r+':'+this.#x+':'+(#x in this)}} log(new A().run())""" "50:510:true"
    c "class-private" "private-static" """class A{static #count=3; static #inc(){return ++A.#count} static run(){A.#inc(); return A.#count+':'+(#count in A)+':'+Object.keys(A).length}} log(A.run())""" "4:true:0"
    c "class-private" "private-method-call-receiver" """var n=0; class A{#v=7; #m(a,b){return this.#v+a+b} run(){return this.#m(1,2)+':'+this.#m(...[3,4])} static get(){n++; return a}} var a=new A(); log(a.run()+':'+A.get().run().length+':'+n)""" "10:14:5:1"
    c "class-private" "private-optional-chain" """class A{#x=9; static f(o){return o?.#x}} log(A.f(new A())+','+A.f(null))""" "9,undefined"
    c "class-private" "private-distinct-classes" """class A{#x='a'; ax(){return this.#x}} class B extends A{#x='b'; bx(){return this.#x}} var b=new B(); log(b.ax()+b.bx()+','+Object.keys(b).length)""" "ab,0"
    c "class-private" "private-on-function-and-derived-return" """class A{constructor(o){return o}} class B extends A{#t=1; static has(o){return #t in o}} var f=function(){}; new B(f); log(B.has(f)+','+Object.keys(f).length+','+B.has({}))""" "true,0,false"
    c "class-private" "private-define-twice-throws" """class A{constructor(o){return o}} class B extends A{#t=1} var o={}; new B(o); try{new B(o); log('no')}catch(e){log(e instanceof TypeError)}""" "true"
    c "class-private" "private-cross-script-subclass" """class Base{#x=1; getX(){return this.#x} static hasX(o){return #x in o}} globalThis.Base=Base; (0,eval)("class D extends Base{#y=2; getY(){return this.#y}} globalThis.D=D; class S{#z=3} globalThis.S=S"); var d=new D(); var r=[d.getX(),d.getY(),Base.hasX(d),Base.hasX(new S())]; try{Base.prototype.getX.call(new S()); r.push('no')}catch(e){r.push(e instanceof TypeError)} log(r.join())""" "1,2,true,false,true"
    c "class-private" "private-names-per-class-evaluation" """function mk(){return class{#p=1; static has(o){return #p in o} static get(o){return o.#p}}} var A=mk(),B=mk(); var r=[B.has(new A()),A.has(new A()),B.has(new B())]; try{B.get(new A()); r.push('no')}catch(e){r.push(e instanceof TypeError)} log(r.join())""" "false,true,true,true"
    c "class-private" "private-names-new-function-scripts" """var mkA=new Function("return class A{#v='a'; v(){return this.#v}}"); var mkB=new Function("Base","return class B extends Base{#w='b'; w(){return this.#w}}"); var A=mkA(); var B=mkB(A); var b=new B(); log(b.v()+b.w())""" "ab"
    // ---- `with` and CreateDynamicFunction (Function constructor) ----
    c "ordinary-js" "with-nested-innermost-wins"
        """var o={x:'o',y:'oy'}, p={x:'p'}; var r=[]; with(o){ with(p){ r.push(x, y) } } with(o){ var f=function(){ with(p){ return x+y } }; r.push(f()) } with(p){ (function(){ with(o){ r.push(x) } })() } with(o){ with({}){ r.push(x) } } var x='g'; with(o){ with(p){ x='set' } } r.push(p.x, o.x); function h(x){ with(p){ return x } } r.push(h('param')); with(o){ let z='lz'; with({z:'oz'}){ r.push(z) } } log(r.join())"""
        "p,oy,poy,o,o,set,o,set,oz"
    c "ordinary-js" "with-var-initializer-assigns-through-object"
        """var o={x:1}; with(o){ var x=2; var y=3; } log(o.x); log(typeof x); log(y); log('y' in o); function g(){ var p={a:'pa'}; with(p){ var a='set', b='lb'; } return [p.a, typeof a, b].join(':'); } log(g())"""
        "2,undefined,3,false,set:undefined:lb"
    c "ordinary-js" "with-var-initializer-names-anonymous-functions"
        """var o2={}; with(o2){ var f=function(){}; } var q={h:0}; with(q){ var h=function(){}; } log(f.name); log(q.h.name); log(typeof h)"""
        "f,h,undefined"
    c "ordinary-js" "with-any-statement-body"
        """var o={x:1}; with(o) x = 2; with(o) if (x===2) log('if'); var n=0; with({a:3}) for(var i=0;i<a;i++) n++; log(o.x); log(n); with(o) log(x); with({k:'v'}) with({}) log(k)"""
        "if,2,3,2,v"
    c "ordinary-js" "function-constructor-injection-is-syntax-error"
        """var r=[]; globalThis.evil=function(){r.push('evil')}; function t(f){try{f(); r.push('created')}catch(e){r.push(e.constructor.name)}} t(function(){new Function("a","}); evil(); (function(){")}); t(function(){new Function("a) { evil(); } (function(b", "return a")}); t(function(){new Function("/*", "*/){")}); t(function(){new Function("a", "}\n{")}); t(function(){new Function("a = (", ") => 1", "return a")}); log(r.join())"""
        "SyntaxError,SyntaxError,SyntaxError,SyntaxError,SyntaxError"
    c "ordinary-js" "runtime-scripts-keep-the-callers-functions"
        """function a(){return 'a'} function b(){return a()+'b'} var f=new Function('x','return x+1'); var g=new Function('return function(){return 7}')(); log(b()); log(f(1)); log(g()); var h=(0,eval)('(function(){return b()+"e"})'); log(h()); function c(){return new Function('return 3')()+b()} log(c()); log(b())"""
        "ab,2,7,abe,3ab,ab"
    c "ordinary-js" "function-constructor-parameters-and-body"
        """var f=new Function('a','b','return a+b'); var g=new Function('a, b = 2', '...c', 'return a+b+c.length'); log(f(1,2)); log(g(1,undefined,3,4)); log(f.name); log(new Function('return this')()===globalThis); log(new Function('"use strict"; return this')()); log(f.length); log(new Function('return typeof anonymous')()); log(new Function('a', '// comment')(1)); log(new Function('{a, b}', 'return a + b')({a: 1, b: 2})); log(Function('return 7')())"""
        "3,5,anonymous,true,undefined,2,undefined,undefined,3,7"
    c "ordinary-js" "rest-parameters-collect-extra-arguments"
        """function f(a, ...r){ return r.length + ':' + r.join('|') } log(f()); log(f(1)); log(f(1,2,3)); var g = (...xs) => xs.length; log(g(1,2,3,4,5,6,7,8,9,10)); class L extends Array{}; log(new L().length); log(new L(3).length); log(new L(1,2,3).join()); class B { constructor(...a){ this.n = a.length } } class D extends B {} log(new D().n); log(new D(1,2,3,4,5,6,7,8,9,10).n); var o = { m(x, ...rest){ return this.k + rest.length } , k: 'k' }; log(o.m(1,2,3)); function h(...r){ var inner = function(){ return r.length }; return inner() } log(h(1,2));"""
        "0:,0:,2:2|3,10,0,3,1,2,3,0,10,k2,2"
    c "ordinary-js" "object-literal-inherits-object-prototype"
        """log(Object.prototype.isPrototypeOf({})); var P={}; var x=Object.create(P); log(P.isPrototypeOf(x)); log(Array.prototype.isPrototypeOf([])); log(P.isPrototypeOf({})); log(Object.prototype.isPrototypeOf.call(Function.prototype, function(){})); log(Object.prototype.isPrototypeOf(1)); class A{}; class Bc extends A{}; log(A.prototype.isPrototypeOf(new Bc())); log(A.isPrototypeOf(Bc));"""
        "true,true,true,false,true,false,true,true"
    c "function-meta" "class-name-forms"
        """class A{}; log(A.name); const C = class {}; log(C.name); let D = class E {}; log(D.name); var F = class{}; log(F.name); log((class{}).name === ''); var o = { K: class {} }; log(o.K.name); class S { static name2(){ return 1 } } log(S.name); class N { static name = 'custom' } log(N.name); let G; G = class {}; log(G.name); function mk(){ return class {} } log(mk().name === ''); var d = Object.getOwnPropertyDescriptor(A, 'name'); log([d.value, d.writable, d.enumerable, d.configurable].join('|')); log(Object.keys(A).length); class M { static name(){ return 'm' } } log(typeof M.name);"""
        "A,C,E,F,true,K,S,custom,G,true,A|false|false|true,0,function"
    c "class-super" "super-called-twice-reference-error"
        """class A {} class B extends A { constructor(){ super(); try { super(); } catch(e) { log(e.name); log(e instanceof ReferenceError); log(e.constructor === ReferenceError); log(String(e)); log(typeof e.stack); log(Object.keys(e).length) } } } new B(); class C extends A { constructor(){ } } try { new C() } catch(e) { log(e.name + ':' + (e instanceof ReferenceError)) } class Dd { constructor(){} } try { Dd() } catch(e) { log(e.name + ':' + (e instanceof TypeError)) } class E2 extends A { constructor(){ return 1 } } try { new E2() } catch(e) { log(String(e)) } class P { #x = 1; static has(o){ return o.#x } } try { P.has({}) } catch(e) { log(e.name + ':' + (e instanceof TypeError)) }"""
        "ReferenceError,true,true,ReferenceError: Super constructor may only be called once,string,0,ReferenceError:true,TypeError:true,TypeError: Derived constructors may only return object or undefined,TypeError:true"
    c "ordinary-js" "error-prototype-names-and-own-properties"
        """log(Error.prototype.name); log(ReferenceError.prototype.name); log(TypeError.prototype.name); log(Object.prototype.hasOwnProperty.call(new TypeError('x'), 'name')); log(new RangeError('q').name); log(Object.keys(new Error('a')).length); log(JSON.stringify(new Error('m'))); log(Error.prototype.message === ''); log(Object.prototype.hasOwnProperty.call(new Error(), 'message')); log(new SyntaxError('s').toString()); log(URIError.prototype.name + EvalError.prototype.name); var nul = null; try { nul.x } catch(e) { log(e.name); log(Object.prototype.hasOwnProperty.call(e,'name')) } var e = new Error('z'); e.name = 'Custom'; log(String(e)); log(Error.prototype.name);"""
        "Error,ReferenceError,TypeError,false,RangeError,0,{},true,false,SyntaxError: s,URIErrorEvalError,TypeError,false,Custom: z,Error"
    c "class-private" "private-field-fast-path-semantics"
        """class A { #v; #w = 2; static #s = 's'; get #acc(){ return 'g' + this.#w } set #acc(x){ this.#w = x * 10 } #m(){ return 'm' }   run(){ var r = []; r.push(this.#v); this.#v = undefined; r.push(this.#v); this.#v = null; r.push(this.#v); this.#v = 0; this.#v++; this.#v += 5; r.push(this.#v);     r.push(this.#acc); this.#acc = 3; r.push(this.#acc); r.push(this.#m()); r.push(A.#s); A.#s += '!'; r.push(A.#s); r.push(#w in this); return r.join(':') }   static read(o){ try { return o.#w } catch(e) { return e.constructor.name } }   static write(o){ try { o.#w = 1; return 'wrote' } catch(e) { return e.constructor.name } }   static callM(o){ try { o.#m = 1; return 'wrote' } catch(e) { return e.constructor.name } } } log(new A().run()); log(A.read({})); log(A.write({})); log(A.read(1)); log(A.write(null)); log(A.read(new A())); class B extends A { #w = 'b'; get(){ return this.#w } } var b = new B(); log(b.get() + A.read(b)); var arr = []; class Fn { constructor(o){ return o } } class Stamp extends Fn { #tag = 't'; static tag(o){ return o.#tag } } new Stamp(arr); log(Stamp.tag(arr)); var f = function(){}; new Stamp(f); log(Stamp.tag(f)); class C { #o = {k: 1}; bump(){ for (var i = 0; i < 1000; i++) { this.#o = {k: this.#o.k + 1} } return this.#o.k } } log(new C().bump());"""
        ":::6:g2:g30:m:s:s!:true,TypeError,TypeError,TypeError,TypeError,2,b2,t,t,1001"
  ]

/// Expectations of the HL/CPS tier (`SUSPEND_TIER=hl`), kept apart from the case table: the
/// table's own marks (Xfail, Skip) describe the baseline tier and are
/// ignored in HL mode. A case this module says nothing about is expected to pass.
/// `HlXfail` cases run and must fail (an unexpected pass fails the gate). `HlSkip` cases
/// crash the process, hang, or are not deterministic on this tier and are never executed
/// by default (`SUSPEND_RUN_SKIPPED=1` runs them).
module HlTierExpectations =
    type HlStatus =
        | HlXfail of reason: string
        | HlSkip of reason: string

    /// Suspension is baseline-only by owner decision: the HL front-end refuses every
    /// generator and async function ("suspendable function on HL tier: unsupported").
    let unsupportedSuspension = "suspendable function on HL tier: unsupported (suspension is baseline-only)"

    /// Categories in which every case declares a suspendable function.
    let suspensionCategories =
        set [ "gen-basic"; "gen-state"; "sent-values"; "control-flow"; "try-gen"; "gen-gc"; "yield-star"
              "async"; "async-gc"; "async-gen"; "ordering"; "mixed" ]

    /// Cases outside those categories, by name.
    let table : (string * HlStatus) list =
      [
        yield! [ "delete-with-object-key" ]
               |> List.map (fun name -> name, HlXfail "'delete o[k]' is not supported on the HL tier (observed: Invalid primop: LowBuiltin \"obj_delete_by_key\" with 2 args)")
        yield! [ "object-rest-key-order"
                 "assignment-to-members-and-object-rest"
                 "delete-in-instanceof"
                 "ic-data-holder-delete"
                 "ic-getter-deleted" ]
               |> List.map (fun name -> name, HlXfail "'delete obj.name' (also object rest patterns): builtin obj_delete_by_name has no implementation (observed: Invalid primop: LowBuiltin obj_delete_by_name with 2 args)")
        yield! [ "destructuring-assignment-object-rest-excludes-keys"
                 "destructuring-assignment-leaves-no-global-names"
                 "destructuring-object-rest-reads-named-getter-once" ]
               |> List.map (fun name -> name, HlXfail "an object rest pattern deletes the named keys from its copy: 'delete' does not compile on this tier (observed: Invalid primop: LowBuiltin obj_delete_by_name / obj_delete_by_key with 2 args)")
        yield! [ "destructuring-assignment-object-evaluation-order" ]
               |> List.map (fun name -> name, HlXfail "this tier evaluates a conditional right-hand side of a member assignment before the member's object: `t().x = c() ? 2 : 3` logs c before t (observed: 'key a,get a,default,target,set x 1,...')")
        yield! [ "destructuring-assignment-steps-iterator-per-element" ]
               |> List.map (fun name -> name, HlXfail "array destructuring takes all its elements before the first target (iter_take), as on baseline; observed: 'next 0,next 1,return,default,target,set p 1,b 5'")
        yield! [ "function-constructor-parameters-and-body" ]
               |> List.map (fun name -> name, HlXfail "the Function constructor's script compiles on this tier, which gives the function no name from its computed property key (NamedEvaluation: `f.name` is '') and does not honour a \"use strict\" directive of a function body for `this` (observed: '3,5,,true,[object Object],2,undefined,undefined,3,7')")
        yield! [ "with-var-initializer-names-anonymous-functions" ]
               |> List.map (fun name -> name, HlXfail "this tier gives functions no inferred names (NamedEvaluation): `var h = function(){}; h.name` and `({f: function(){}}).f.name` are '' (observed: ',,undefined')")
        yield! [ "undeclared-name-throws-reference-error" ]
               |> List.map (fun name -> name, HlXfail "reading an undeclared name yields undefined instead of throwing ReferenceError on the HL tier (observed: 'no')")
        // A suspendable function in a category that is not uniformly suspending (44 + 8 gc-stress).
        yield! [ "this-in-generator-and-async-across-collections"
                 "nested-generators-under-stress"
                 "fifty-suspended-generators-under-stress"
                 "for-of-try-finally-break-return-under-stress"
                 "deep-async-recursion-under-stress"
                 "many-locals-live-across-await-under-stress"
                 "reentrant-call-from-own-continuation-under-stress"
                 "fifty-suspended-async-functions-under-stress"
                 "await-promise-all-under-stress"
                 "spread-long-generator"
                 "spread-generator-collecting-twice-per-step"
                 "for-of-generator"
                 "for-of-break-calls-return"
                 "spread"
                 "destructuring-closes"
                 "array-from"
                 "for-of-infinite-break"
                 "for-of-infinite-break-closes"
                 "destructure-infinite"
                 "for-of-return-closes"
                 "for-of-continue"
                 "for-of-is-lazy"
                 "for-of-throw-closes"
                 "map-from-generator"
                 "spread-call"
                 "for-of-return-closes-before-later-values"
                 "for-of-throw-closes-before-later-values"
                 "for-of-break-in-nested-try-finally"
                 "for-of-inside-try-finally-break-and-return"
                 "labeled-continue-closes-inner-only"
                 "labeled-break-closes-inner-then-outer"
                 "nested-return-closes-inner-then-outer"
                 "for-of-in-generator-suspends-mid-loop"
                 "nested-for-of-in-generator-across-suspends"
                 "for-of-destructuring-patterns"
                 "destructuring-assignment-parameters-nested"
                 "infinite-iterators-terminate"
                 "own-iterator-on-array-instance"
                 "local-Promise-binding"
                 "global-Promise-replaced-after-define"
                 "Promise-resolve-patched"
                 "Promise-prototype-then-patched"
                 "generator-unaffected-by-array-iterator"
                 "yield-star-array-uses-patched-iterator"
                 "generator-next-patched-direct-call"
                 "for-of-uses-patched-next"
                 "Promise-constructor-property-patched-await"
                 "local-Promise-shadow-with-thenable"
                 "global-Promise-deleted-during-run"
                 "spread-gc-inside-next"
                 "destructure-rest-gc-inside-next"
                 "array-from-gc-inside-next"
                 "generator-throws-in-reaction" ]
               |> List.map (fun name -> name, HlXfail unsupportedSuspension)
        yield! [ "large-arrays" ]
               |> List.map (fun name -> name, HlSkip "not deterministic on the HL tier: Array.prototype.push past 65535 elements intermittently throws a TypeError (fails alone, can pass inside a full run)")
        // Eight gc-stress cases that were expected failures here ("not root-caused") pass
        // since the result of an inline-cache property read is a GC root and the IC miss
        // and the arithmetic slow paths publish the function's roots (LowCodeGen:
        // "A property read through an inline cache is a safepoint", genArithSlowWithConversion).
        yield! [ "computed-keys-get-set-delete" ]
               |> List.map (fun name -> name, HlXfail "'delete o[k]' is not supported on the HL tier (observed: Invalid primop: LowBuiltin \"obj_delete_by_key\" with 2 args)")
        yield! [ "let-captured-per-iteration" ]
               |> List.map (fun name -> name, HlXfail "a 'for (let ...)' header binding is one binding for the whole loop, not one per iteration (observed: '3+3+3')")
        yield! [ "runtime-type-errors"
                 "runtime-error-through-finally" ]
               |> List.map (fun name -> name, HlSkip "segfault (exit 139): property read on a literal null/undefined lexically inside a try")
        // ---- generated block: cases added with the plain-JS baseline fixes (HL tier) ----
        yield! [ "compound-and-update-on-nullish-throw"
                 "computed-delete-readd-moves-to-end"
                 "define-property-defaults-false"
                 "delete-and-in-with-symbol-keys"
                 "destructured-catch-with-defaults-and-rest"
                 "for-in-mutation-during"
                 "getter-after-delete-of-backing-field"
                 "getter-then-shape-change"
                 "keys-delete-readd"
                 "many-computed-with-deletes"
                 "method-call-after-delete-at-warm-site"
                 "read-after-delete-at-warm-site"
                 "rest-order" ]
               |> List.map (fun name -> name, HlXfail "'delete' is not supported on the HL tier (observed: Invalid primop: LowBuiltin obj_delete_by_name / obj_delete_by_key)")
        yield! [ "boolean-contexts-do-not-call-valueof"
                 "computed-write-on-nullish-evaluation-order"
                 "computed-write-on-undefined-throws"
                 "date-prefers-string-in-addition"
                 "function-length-with-defaults-and-rest"
                 "relational-and-equality-with-objects"
                 "static-method-this-and-inheritance"
                 "symbol-toprimitive-hints"
                 "valueof-returning-object-falls-back" ]
               |> List.map (fun name -> name, HlXfail "wrong result on the HL tier, not investigated (the HL tier has its own property, accessor and number paths)")
        yield! [ "num-wide-keys" ]
               |> List.map (fun name -> name, HlXfail "'delete obj[key]': observed 'Invalid primop: LowBuiltin \"obj_delete_by_key\" with 2 args' (the builtin has no implementation on this tier)")
        yield! [ "computed-accessor-names" ]
               |> List.map (fun name -> name, HlXfail "not investigated on the HL tier; observed error: Expected TComma but got TLBracket at line 2, column 25 near TLBracket")
        yield! [ "arguments-in-async-arrow-is-enclosing"
                 "async-method-with-keyword-name"
                 "generator-parameter-defaults-run-at-call"
                 "generator-prototype-keys"
                 "own-iterator-assigned-on-array-instance"
                 "own-iterator-defined-on-array-instance" ]
               |> List.map (fun name -> name, HlXfail unsupportedSuspension)
        yield! [ "arguments-and-string-object-keys" ]
               |> List.map (fun name -> name, HlXfail "no 'arguments' object on the HL tier (observed: Variable 'arguments' used but not defined)")
        // ---- end of generated block ----
        // ---- shadowed-intrinsics: gaps of the HL tier itself, none of them in the
        // intrinsic calls (which this tier lowers: JsIRToHL `EIntrinsic`). ----
        yield! [ "class-members-descriptor-pollution"
                 "object-spread-defines-not-sets"
                 "object-rest-object-assign-patched"
                 "object-rest-local-object" ]
               |> List.map (fun name -> name, HlXfail "`delete` does not compile on this tier: Invalid primop: LowBuiltin \"obj_delete_by_name\" with 2 args")
        yield! [ "class-method-attributes-and-names" ]
               |> List.map (fun name -> name, HlXfail "function names are dropped on this tier; observed: got 'true|false|true|false|true|undefined,undefined:undefined:undefined,0:0'")
        yield! [ "new-target-with-patched-constructor-property" ]
               |> List.map (fun name -> name, HlXfail "same gap as on baseline (new.target is this.constructor); observed: got 'false:true', expected 'true:true'")
        yield! [ "async-function-with-promise-shadowed-locally"
                 "generator-and-yield-star-with-symbol-shadowed"
                 "spread-arguments-containing-yield" ]
               |> List.map (fun name -> name, HlXfail unsupportedSuspension)
        yield! [ "optional-call-function-call-patched"
                 "optional-call-callee-with-own-call-property" ]
               |> List.map (fun name -> name, HlSkip "segfault (exit 139) on the HL tier: `f == null` with f a function crashes (`(function(t){ var f=t.m; return f==null?undefined:5 })(o)` alone does), which the `o.m?.()` desugar evaluates. The unmodified tree crashes in the first of these cases too.")
        // ---- iterators-builtin on the HL tier ----
        yield! [ "arr-iter-proto-chain"
                 "forof-instance-iterator"
                 "string-iter-patched"
                 "pristine-subclass-own-iterator"
                 "pristine-unrelated-proto-methods"
                 "pristine-object-prototype-iterator-after-delete"
                 "arr-entries-forof-destructure-break"
                 "map-ctor-sources"
                 "weak-ctor-protocol"
                 "from-entries-iterables"
                 "array-from-sources"
                 "generator-iterator-prototype"
                 "promise-all-iterables"
                 "gc-ctor-from-generators" ]
               |> List.map (fun name -> name, HlXfail unsupportedSuspension)
        yield! [ "forof-delete-array-iterator"
                 "pristine-delete-next-then-restore" ]
               |> List.map (fun name -> name, HlXfail "`delete obj[key]` / `delete obj.name`: the builtins have no implementation on this tier (observed: Invalid primop: LowBuiltin \"obj_delete_by_key\" / \"obj_delete_by_name\" with 2 args)")
        yield! [ "iter-helpers-present" ]
               |> List.map (fun name -> name, HlXfail "same gap as on baseline (Iterator helpers are not implemented); observed: got 'undefined:undefined:undefined', expected 'function:function:function'")
        // ---- real-site-regressions: gaps of the HL tier itself (each reduced on that tier). ----
        // Cases added with the symbol-identity / spec-gap work.
        yield! [ "array-index-own-property-hasown-and-in"
                 "nullish-named-write-order"
                 "nullish-computed-write-order"
                 "symbol-in-and-delete" ]
               |> List.map (fun name -> name, HlXfail "`delete` does not compile on this tier: Invalid primop: LowBuiltin \"obj_delete_by_key\" / \"obj_delete_by_name\" with 2 args")
        yield! [ "arguments-in-nested-async-arrows"
                 "generator-and-async-parameter-binding-at-call"
                 "then-getter-throws-async-and-await"
                 "async-arrow-this-in-class-method" ]
               |> List.map (fun name -> name, HlXfail unsupportedSuspension)
        yield! [ "symbol-to-string-coercion-throws" ]
               |> List.map (fun name -> name, HlXfail "this tier has its own `+` and unary-plus paths, which do not reach the coercing builtins: `''+sym`, `sym+''` and `sym*2` do not throw (observed: got 'no,no,true,true,true,true,true,no,true,true,true,true')")
        yield! [ "symbol-keyed-function-names"
                 "symbol-keys-copied-by-assign-and-spread"
                 "symbol-wrapper-json-stringify"
                 "promise-all-throwing-then-getter" ]
               |> List.map (fun name -> name, HlXfail "same gap as on baseline (the case is an xfail there)")
        yield! [ "function-prototype-tostring-requires-function" ]
               |> List.map (fun name -> name, HlXfail "the TypeErrors are thrown on this tier too; a function compiled by this tier has no source text (observed: 'function () { [native code] }' for the last value)")
        yield! [ "class-methods-are-strict" ]
               |> List.map (fun name -> name, HlXfail "`this` of a function called without a receiver is the global object on this tier whatever the strictness (observed: got 'false,false,false,true,true,object:object')")
        // function-meta / polyfill-detection (step "what polyfills detect").
        yield! [ "promise-combinators-iterable" ]
               |> List.map (fun name -> name, HlXfail "passes on this tier when run alone (SUSPEND_CATEGORY). In the full run it comes after `same-named-accessor-on-many-objects`: accessors are not invoked on this tier, so that case builds a long string in a loop, which fails once it has caused two collections (tests/repro/string-concat-loop-fails-after-two-collections.js, also on master and on the baseline tier), and every later case in the process then fails with a bare Error. The same happens on master to the cases that followed it there.")
        yield! [ "function-expression-named-with-contextual-keyword" ]
               |> List.map (fun name -> name, HlXfail "observed: error: UnsupportedJsIrToHl 'suspendable function on HL tier: unsupported (generator function static); suspension is baseline-only'")
        yield! [ "corejs-symbol-ctor" ]
               |> List.map (fun name -> name, HlXfail "observed: got 'true,@@s269912,true,symbol', expected 'true,Symbol(symbol detection),true,object'")
        yield! [ "corejs-trim-forced" ]
               |> List.map (fun name -> name, HlXfail "observed: got 'trim:true:true:trim,trimStart:true:true:trimStart,trimEnd:true:true:trimEnd,trimLeft:true:true:trimStart,trimRight:true:true:trimEnd', expected '")
        yield! [ "corejs-symbol-delegation" ]
               |> List.map (fun name -> name, HlXfail "observed: got 'match:null,replace:,search:-1,split:', expected 'match:7,replace:7,search:7,split:7'")
        yield! [ "corejs-symbol-exec-delegation"
                 "corejs-split-exec-delegation" ]
               |> List.map (fun name -> name, HlXfail "observed: error: Uncaught JavaScript exception in builtin-access detail=value=TypeError: Cannot read properties of undefined name=TypeError m...")
        yield! [ "corejs-regexp-sticky" ]
               |> List.map (fun name -> name, HlXfail "observed: got 'a,undefined,null', expected 'null,true,null'")
        yield! [ "corejs-regexp-dotall" ]
               |> List.map (fun name -> name, HlXfail "observed: got 'undefined,true,s', expected 'true,true,s'")
        yield! [ "corejs-regexp-ncg" ]
               |> List.map (fun name -> name, HlXfail "observed: error: Uncaught JavaScript exception in builtin-access detail=value=TypeError: Cannot read properties of null name=TypeError messag...")
        yield! [ "corejs-regexp-flags-getter" ]
               |> List.map (fun name -> name, HlXfail "observed: got 'true::', expected 'true:dgimsy:dgimsy'")
        yield! [ "corejs-regexp-test-exec" ]
               |> List.map (fun name -> name, HlXfail "observed: error: Variable 'arguments$13' used but not defined in func '<b4-fn-4>$1' (ident=(arguments,13))")
        yield! [ "corejs-regexp-tostring-generic" ]
               |> List.map (fun name -> name, HlXfail "observed: got '/(?:)/,toString', expected '/a/b,toString'")
        yield! [ "corejs-json-symbols" ]
               |> List.map (fun name -> name, HlXfail "observed: got '[null],{},undefined', expected '[null],{},{}'")
        yield! [ "fn-tostring-declaration" ]
               |> List.map (fun name -> name, HlXfail "observed: got 'function () { [native code] },function () { [native code] },true,true', expected 'function f ( a, b ) { return a + b /* c */ },function f ( a, b ")
        yield! [ "fn-tostring-expressions" ]
               |> List.map (fun name -> name, HlXfail "observed: error: UnsupportedJsIrToHl 'suspendable function on HL tier: unsupported (generator function gen); suspension is baseline-only'")
        yield! [ "fn-tostring-methods" ]
               |> List.map (fun name -> name, HlXfail "observed: error: UnsupportedJsIrToHl 'suspendable function on HL tier: unsupported (async function <b4-fn-7>); suspension is baseline-only'")
        yield! [ "fn-tostring-class" ]
               |> List.map (fun name -> name, HlXfail "observed: error: UnsupportedJsIrToHl 'suspendable function on HL tier: unsupported (async function <b4-fn-6>); suspension is baseline-only'")
        yield! [ "fn-tostring-native" ]
               |> List.map (fun name -> name, HlXfail "observed: got 'function keys() { [native code] },function max() { [native code] },function map() { [native code] },function () { [native code] },function S...',")
        yield! [ "fn-tostring-non-ascii" ]
               |> List.map (fun name -> name, HlXfail "observed: got 'function () { [native code] },function () { [native code] }', expected 'function grüße(ä) { return 'ß→' + ä },function () { return 1 }'")
        yield! [ "fn-tostring-nested-and-args" ]
               |> List.map (fun name -> name, HlXfail "observed: error: Variable 'arguments$16' used but not defined in func 'inner$26' (ident=(arguments,16))")
        yield! [ "fn-name-inference" ]
               |> List.map (fun name -> name, HlXfail "observed: got '|||||||||||||', expected 'a|b|c|p|q|r|get s|t1|[desc]|x|e|||'")
        yield! [ "fn-name-class-members" ]
               |> List.map (fun name -> name, HlXfail "observed: got '|||||||', expected 'K|m|s|get g|set g|get sg|cm|K'")
        yield! [ "fn-name-bound" ]
               |> List.map (fun name -> name, HlXfail "observed: got 'bound |bound bound |2|0|bound |bound max|0', expected 'bound f|bound bound f|2|0|bound |bound max|0'")
        yield! [ "fn-name-length-descriptors" ]
               |> List.map (fun name -> name, HlXfail "observed: got ',false,false,true,2,false,false,true,true,true,true,false,0:1:0:true', expected 'f,false,false,true,2,false,false,true,true,true,true,false,0:1:0")
        yield! [ "class-super-js-parent-returns-existing-instance" ]
               |> List.map (fun name -> name, HlXfail "this tier's functions do not carry the page-function header fn_is_page_function looks for (as a function's name reads empty here, fn-name-bound), so a JS parent counts as built-in and its returned instance gets the derived prototype (observed: got 'true,false,true,2')")
        yield! [ "ic-getter-on-function-prototype" ]
               |> List.map (fun name -> name, HlXfail "a function's name reads empty on this tier, as in fn-name-bound (observed: got 'f:,g', expected 'f:foo,g')")
        yield! [ "fn-name-redefine"
                 "fn-name-delete" ]
               |> List.map (fun name -> name, HlXfail "observed: error: Invalid primop: LowBuiltin 'obj_delete_by_name' with 2 args")
        yield! [ "fn-name-assign-ignored" ]
               |> List.map (fun name -> name, HlXfail "observed: got 'x:9,nothrow', expected 'f:1,true'")
        yield! [ "fn-length-forms" ]
               |> List.map (fun name -> name, HlXfail "observed: error: UnsupportedJsIrToHl 'suspendable function on HL tier: unsupported (async function <b4-fn-10>); suspension is baseline-only'")
      ]

    let private byName = lazy (Map.ofList table)
    let statusOf (category: string) (name: string) : HlStatus option =
        match Map.tryFind name byName.Value with
        | Some status -> Some status
        | None when Set.contains category suspensionCategories -> Some (HlXfail unsupportedSuspension)
        | None -> None
    let validate (caseNames: string list) =
        let known = Set.ofList caseNames
        let listed = table |> List.map fst
        if (listed |> List.distinct).Length <> listed.Length then failwith "duplicate names in HlTierExpectations"
        for n in listed do
            if not (Set.contains n known) then failwithf "HlTierExpectations names an unknown case: %s" n

// ---------------------------------------------------------------------------
// Runner
// ---------------------------------------------------------------------------

type Observed =
    | Value of string
    | Failure of string

let private flatten (s: string) =
    let t = s.Replace("\r", " ").Replace("\n", " ")
    // SUSPEND_FULL_ERRORS=1: do not truncate (development aid for SUSPEND_PROBE).
    let limit = if System.Environment.GetEnvironmentVariable "SUSPEND_FULL_ERRORS" = "1" then 4000 else 140
    if t.Length > limit then t.Substring(0, limit) + "..." else t

let private envOn name = System.Environment.GetEnvironmentVariable name = "1"


/// Run one case. The script runs, microtasks drain at the end of the run, then a
/// second snippet reads the collected log (how the existing async tests read results).
/// Cases of this category run with the general GC stress knob at this interval
/// (Js.Runtime.Builtins, JS_GC_STRESS): a collection every 4 KB of allocation, so the
/// allocation that finds the nursery full is, within a few hundred iterations, each
/// kind of allocation the script makes. Without it the same window opens once per
/// 512 MB. An explicit JS_GC_STRESS in the environment takes precedence.
let private gcStressCategory = "gc-stress"
let private gcStressCaseInterval = 4096L

let private observe (cse: Case) : Observed =
    let stressed = cse.Category = gcStressCategory && Js.Runtime.Builtins.gcStressInterval () = 0L
    if stressed then Js.Runtime.Builtins.setGcStressInterval gcStressCaseInterval |> ignore
    // From-space poisoning (JS_GC_POISON) makes a pointer the collector did not update
    // fail at its first use instead of two collections later.
    let poisonBefore = if stressed then Js.Runtime.Builtins.setGcPoison true else false
    try
        try
            Js.Program.runToString (prefix + cse.Script) |> ignore
            Value (Js.Program.runToString "__log.join(',')")
        with ex -> Failure (flatten ex.Message)
    finally
        if stressed then
            Js.Runtime.Builtins.setGcStressInterval 0L |> ignore
            Js.Runtime.Builtins.setGcPoison poisonBefore |> ignore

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

/// Which tier compiles the cases. Baseline V4 is what page scripts run on and is the
/// default. `SUSPEND_TIER=hl` compiles every case on the optimizing HL/CPS tier
/// (JsIR -> HighLang -> Core -> CFG -> CPS -> LowIR), which has its own expectations
/// (`HlTierExpectations`): the tiers legitimately differ in what they support.
type Tier =
    | Baseline
    | Hl

/// stderr tee: the compile log is the proof of which tier compiled a case.
type private CompileLogTee(inner: System.IO.TextWriter) =
    inherit System.IO.TextWriter()
    let captured = System.Text.StringBuilder()
    override _.Encoding = inner.Encoding
    override _.Write(c: char) = lock captured (fun () -> captured.Append c |> ignore); inner.Write c
    override _.Write(s: string) = lock captured (fun () -> captured.Append s |> ignore); inner.Write s
    override _.Flush() = inner.Flush()
    member _.Take() = lock captured (fun () -> let t = captured.ToString() in captured.Clear() |> ignore; t)

/// What the compile log must show for a case compiled in HL mode: the HL/CPS branch was
/// taken and the baseline compiler emitted nothing.
let private hlTierViolation (log: string) (obs: Observed) : string option =
    if log.Contains "[compile-baseline-v4]" || log.Contains "[baseline-v4]" || log.Contains "[page-baseline-v4]" then
        Some "TIER VIOLATION: the baseline compiler ran in SUSPEND_TIER=hl mode"
    else
        match obs with
        // A value was produced, so something compiled the script: it must have been HL/CPS.
        | Value _ when not (log.Contains "[jsir-wrapper] branch=hl-cps") ->
            Some "TIER VIOLATION: a result was produced without an HL/CPS compile in the compile log (SUSPEND_TIER=hl)"
        // A failure before any compile (a parse error) proves nothing about the tier and is reported as itself.
        | _ -> None

let runAll () : bool =
    let tier =
        match System.Environment.GetEnvironmentVariable "SUSPEND_TIER" with
        | null | "" | "baseline" -> Baseline
        | "hl" -> Hl
        | other -> failwithf "SUSPEND_TIER=%s: expected 'baseline' (default) or 'hl'" other
    let discover = envOn "SUSPEND_ALL_RUN" // treat Xfail as Run: list what actually passes/fails
    let filter = System.Environment.GetEnvironmentVariable "SUSPEND_FILTER"
    // SUSPEND_CATEGORY=<substring>: only cases whose category contains it.
    let categoryFilter = System.Environment.GetEnvironmentVariable "SUSPEND_CATEGORY"
    // SUSPEND_FROM=<n>: skip the first n cases (inventory driver: resume after a crash/hang).
    let fromIndex =
        match System.Int32.TryParse(System.Environment.GetEnvironmentVariable "SUSPEND_FROM") with
        | true, n when n > 0 -> n
        | _ -> 0
    // SUSPEND_ONLY=<name>,<name>,...: only the cases with exactly these names, in table order
    // (bisecting an interaction between cases down to a pair).
    let onlyNames =
        match System.Environment.GetEnvironmentVariable "SUSPEND_ONLY" with
        | null | "" -> None
        | s -> Some (Set.ofArray (s.Split(',', System.StringSplitOptions.RemoveEmptyEntries)))
    let timeoutSeconds =
        match System.Int32.TryParse(System.Environment.GetEnvironmentVariable "SUSPEND_CASE_TIMEOUT_S") with
        | true, n when n > 0 -> n
        | _ -> 30
    let names = cases |> List.map (fun k -> k.Name)
    if (names |> List.distinct).Length <> names.Length then failwith "duplicate case names in table"
    HlTierExpectations.validate names
    /// The status a case has in the mode being run. On the HL tier the case table's
    /// marks do not apply at all and `HlTierExpectations` decides.
    let statusOf (k: Case) =
        match tier with
        | Baseline -> k.Status
        | Hl ->
            match HlTierExpectations.statusOf k.Category k.Name with
            | Some (HlTierExpectations.HlXfail _) -> Xfail
            | Some (HlTierExpectations.HlSkip reason) -> Skip reason
            | None -> Run

    // Baseline setup mirrors the jsruntime testStrictBaselineV4 helper. HL setup selects the
    // optimizing entry (`compileWithFunctions` takes the HL/CPS branch only when
    // JS_DIRECT_OPTIMIZING=1 and JS_BASELINE_V4 is unset).
    let keys = [| "JS_BASELINE_V4"; "JS_BASELINE_V4_FAIL_UNSUPPORTED"; "JS_DIRECT_OPTIMIZING" |]
    let saved = keys |> Array.map (fun k -> k, System.Environment.GetEnvironmentVariable k)
    let prevBaseline = Js.Compile.Compile.useBaselineJIT
    match tier with
    | Baseline ->
        for k in [| "JS_BASELINE_V4"; "JS_BASELINE_V4_FAIL_UNSUPPORTED" |] do
            System.Environment.SetEnvironmentVariable(k, "1")
        Js.Compile.Compile.useBaselineJIT <- true
        Js.Program.resetEngineForTesting()
    | Hl ->
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4", null)
        System.Environment.SetEnvironmentVariable("JS_BASELINE_V4_FAIL_UNSUPPORTED", null)
        System.Environment.SetEnvironmentVariable("JS_DIRECT_OPTIMIZING", "1")
        Js.Compile.Compile.useBaselineJIT <- false
        Js.Program.resetEngineForTesting()
    let restoreTier () =
        for (key, value) in saved do System.Environment.SetEnvironmentVariable(key, value)
        Js.Compile.Compile.useBaselineJIT <- prevBaseline
        Js.Program.resetEngineForTesting()
    let originalStderr = System.Console.Error
    let tee = new CompileLogTee(originalStderr)
    if tier = Hl then System.Console.SetError tee
    /// Run a case; in HL mode the compile log of the case script must prove the tier.
    let observeOnTier (k: Case) : Observed =
        match tier with
        | Baseline -> observe k
        | Hl ->
            tee.Take() |> ignore
            let obs = observe k
            match hlTierViolation (tee.Take()) obs with
            | Some violation -> Failure violation
            | None -> obs

    printfn ""
    match tier with
    | Baseline -> printfn "Suspension conformance gate (tier: baseline V4 strict)"
    | Hl -> printfn "Suspension conformance gate (tier: HL/CPS optimizing)"
    printfn "=========================================="
    // Gate scripts use an empty selection to build the snapshot without stress.
    // Keep that warm-up independent of whether any case is selected.
    Js.Program.ensureJitInitialized() |> ignore

    // SUSPEND_PROBE=<file>: run one ad-hoc script under the gate's exact setup and print
    // what it logged (development aid; the table below is not run).
    let probe = System.Environment.GetEnvironmentVariable "SUSPEND_PROBE"
    if not (System.String.IsNullOrEmpty probe) then
        // Each probe file is an independent script world, like a table case.
        let mutable probeMinor = 0L
        let mutable probeFull = 0L
        let mutable probeArraySlots = 0L
        for file in probe.Split(',', System.StringSplitOptions.RemoveEmptyEntries) do
            Js.Program.resetEngineForTesting()
            let minorBefore = Js.Runtime.Builtins.gcMinorCount()
            let fullBefore = Js.Runtime.Builtins.gcFullCount()
            let slotsBefore = Js.Runtime.Builtins.gcArraySlotsScanned()
            let k = { Category = "probe"; Name = file; Status = Run; Script = System.IO.File.ReadAllText file; Expected = "" }
            match withTimeout file timeoutSeconds (fun () -> observeOnTier k) with
            | Value v -> printfn "PROBE value: %s" v
            | Failure m -> printfn "PROBE error: %s" m
            probeMinor <- probeMinor + Js.Runtime.Builtins.gcMinorCount() - minorBefore
            probeFull <- probeFull + Js.Runtime.Builtins.gcFullCount() - fullBefore
            probeArraySlots <- probeArraySlots + Js.Runtime.Builtins.gcArraySlotsScanned() - slotsBefore
        printfn "PROBE minor-gcs: %d full: %d" probeMinor probeFull
        printfn "PROBE array-slots-scanned: %d" probeArraySlots
        System.Console.Out.Flush()
        System.Console.SetError originalStderr
        restoreTier ()
        true
    else

    let mutable minorCollections = 0L
    let mutable overflowPeak = 0L
    let outcomes = System.Collections.Generic.List<Case * Outcome>()
    try
        for (index, k) in List.indexed cases do
            if index < fromIndex then ()
            elif not (isNull filter) && filter <> "" && not (k.Name.Contains filter) then ()
            elif not (isNull categoryFilter) && categoryFilter <> "" && not (k.Category.Contains categoryFilter) then ()
            elif (match onlyNames with Some names -> not (Set.contains k.Name names) | None -> false) then ()
            else
            // Printed (and flushed) before the case runs: if the process dies or hangs in this
            // case, the last BEGIN line names it.
            printfn "BEGIN %d %s" index k.Name
            System.Console.Out.Flush()
            let outcome =
                match statusOf k with
                | Skip reason when not (envOn "SUSPEND_RUN_SKIPPED") -> Skipped reason
                | status ->
                    // A case is an independent script realm. In particular,
                    // global lexical declarations must not leak to the next one.
                    Js.Program.resetEngineForTesting()
                    let minorBefore = Js.Runtime.Builtins.gcMinorCount()
                    let obs = withTimeout k.Name timeoutSeconds (fun () -> observeOnTier k)
                    minorCollections <- minorCollections + Js.Runtime.Builtins.gcMinorCount() - minorBefore
                    overflowPeak <- max overflowPeak (Js.Runtime.Context.readCtx64 (int Js.Runtime.Context.ContextOffsets.AccessorSetterOverflowCount))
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
        System.Console.SetError originalStderr
        restoreTier ()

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
    // How hard the run exercised the collector (JS_B4_SUSPEND_GC_STRESS=1 forces one
    // collection at every suspend and every resume).
    printfn " minor collections during the run: %d" minorCollections
    // Worlds are reset between cases, so report the largest count observed in
    // any case rather than only the final world's count.
    printfn " side tables at the end: accessor-setter overflow=%d" overflowPeak
    printfn "=========================================="
    unexpected = 0 && fail = 0 && overflowPeak = 0L
