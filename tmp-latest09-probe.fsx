#r "js/bin/Debug/net10.0/Js.dll"

let rawScript = System.IO.File.ReadAllText("/tmp/opencode/yt-latest-dump/script-09.js")

let script =
    rawScript
        .Replace(
            "(function(_){var window=this;",
            "(function(_){console.log('[latest09] wrapper-start _=' + typeof _ + ' this.default_base=' + (this && this.default_base ? 'object' : typeof this.default_base));var window=this;console.log('[latest09] after-window same=' + (window === this));")
        .Replace(
            "_._F_toggles_initialize=function(a){(typeof globalThis!==\"undefined\"?globalThis:typeof self!==\"undefined\"?self:this)._F_toggles_default_base=a||[]};(0,_._F_toggles_initialize)([0x4000000, 0x0, ]);",
            "console.log('[latest09] before-toggles');_._F_toggles_initialize=function(a){(typeof globalThis!==\"undefined\"?globalThis:typeof self!==\"undefined\"?self:this)._F_toggles_default_base=a||[]};(0,_._F_toggles_initialize)([0x4000000, 0x0, ]);console.log('[latest09] after-toggles');")
        .Replace(
            "_._DumpException=window._DumpException||function(a){throw a;};window._DumpException=_._DumpException;",
            "console.log('[latest09] before-dump-exception');_._DumpException=window._DumpException||function(a){console.log('[latest09] dump-exception ' + (a && a.name) + ':' + (a && a.message) + ' stack=' + (a && a.stack));throw a;};window._DumpException=_._DumpException;console.log('[latest09] after-dump-exception');")
        .Replace(
            "window.ytcsi&&window.ytcsi.tick&&window.ytcsi.tick(\"rses_dpj\");var $a,ab;_.jr=_.jr||{};_.Qa=this||self;_.kr=_.Qa._F_toggles_default_base||[];Va.get=function(){return null};_.li=null;",
            "var __ytcsi_probe=window.ytcsi;console.log('[latest09] before-ytcsi window=' + typeof window + ' sameGlobal=' + (typeof globalThis !== 'undefined' && window === globalThis) + ' ytcsi=' + typeof __ytcsi_probe + ' tick=' + (__ytcsi_probe ? typeof __ytcsi_probe.tick : 'no-ytcsi'));__ytcsi_probe&&__ytcsi_probe.tick&&__ytcsi_probe.tick(\"rses_dpj\");console.log('[latest09] after-ytcsi');var $a,ab;console.log('[latest09] before-jr typeof-jr=' + typeof _.jr);_.jr=_.jr||{};console.log('[latest09] after-jr');_.Qa=this||self;console.log('[latest09] after-Qa typeof-Qa=' + typeof _.Qa + ' typeof-toggles=' + typeof _.Qa._F_toggles_default_base);_.kr=_.Qa._F_toggles_default_base||[];console.log('[latest09] after-kr typeof-Va=' + typeof Va);Va.get=function(){return null};console.log('[latest09] after-Va-get');_.li=null;console.log('[latest09] after-li');")
        .Replace(
            "_.Yq=function(a,b,c){if(!_.C(\"web_csi_action_sampling_enabled\")||!_.Ep(c).actionDisabled){var d=_.Jp(c),e;",
            "_.Yq=function(a,b,c){console.log('[latest09] Yq-enter a=' + a + ' b=' + b + ' c=' + c + ' C=' + typeof _.C + ' Ep=' + typeof _.Ep + ' Jp=' + typeof _.Jp);if(!_.C(\"web_csi_action_sampling_enabled\")||!_.Ep(c).actionDisabled){console.log('[latest09] Yq-before-Jp');var d=_.Jp(c),e;console.log('[latest09] Yq-after-Jp d=' + d);")
        .Replace(
            "_.La=function(){for(var a=Number(this),b=[],c=a;c<arguments.length;c++)b[c-a]=arguments[c];return b};",
            "_.La=function(){console.log('[latest09] La-enter this=' + this + ' argc=' + arguments.length);var a=Number(this);console.log('[latest09] La-after-number a=' + a);var b=[],c=a;for(;c<arguments.length;c++){console.log('[latest09] La-loop c=' + c + ' v=' + arguments[c]);b[c-a]=arguments[c]}console.log('[latest09] La-return len=' + b.length);return b};")
        .Replace(
            "if(!e){if(a[0]!==\"_\"&&(e=a,_.Zq.mark)){",
            "if(!e){console.log('[latest09] Yq-before-mark-block a0=' + a[0] + ' Zq=' + typeof _.Zq + ' mark=' + (_.Zq ? typeof _.Zq.mark : 'no'));if(a[0]!==\"_\"&&(e=a,_.Zq.mark)){console.log('[latest09] Yq-in-mark-block');")
        .Replace(
            "try{_.Zq.mark(e,f)}catch(l){_.Zq.mark(e)}}e=_.Op(c||\"\");",
            "console.log('[latest09] Yq-before-mark-call');try{_.Zq.mark(e,f);console.log('[latest09] Yq-after-mark-call')}catch(l){console.log('[latest09] Yq-mark-catch ' + (l && l.name) + ':' + (l && l.message));_.Zq.mark(e)}}console.log('[latest09] Yq-before-Op3');e=_.Op(c||\"\");console.log('[latest09] Yq-after-Op3 e=' + typeof e + ' tick=' + (e ? typeof e.tick : 'no'));")
        .Replace(
            "$a=\"closure_uid_\"+(Math.random()*1E9>>>0);ab=0;_.mb(_.rb,Error);_.rb.prototype.name=\"CustomError\";var re;",
            "console.log('[latest09] before-closure-uid typeof-Math=' + typeof Math + ' random=' + typeof Math.random);$a=\"closure_uid_\"+(Math.random()*1E9>>>0);console.log('[latest09] after-closure-uid');ab=0;console.log('[latest09] before-rb-mb typeof-mb=' + typeof _.mb + ' rb=' + typeof _.rb + ' Error=' + typeof Error);_.mb(_.rb,Error);console.log('[latest09] after-rb-mb rb.proto=' + (_.rb ? typeof _.rb.prototype : 'no'));_.rb.prototype.name=\"CustomError\";console.log('[latest09] after-rb-name');var re;")
        .Replace(
            "_.Kba=Fs.promise;(function(a){_.er(\"mm_is\");",
            "_.Kba=Fs.promise;console.log('[latest09] after-Kba typeof-then=' + (_.Kba ? typeof _.Kba.then : 'no') + ' typeof-er=' + typeof _.er + ' typeof-Yq=' + typeof _.Yq + ' typeof-Zq=' + typeof _.Zq + ' mark=' + (_.Zq ? typeof _.Zq.mark : 'no'));(function(a){console.log('[latest09] skip-mm-is');")
        .Replace(
            "Cs=window;_.Zq=Cs.performance||Cs.mozPerformance||Cs.msPerformance||Cs.webkitPerformance||new Gaa;",
            "Cs=window;console.log('[latest09] before-Zq windowPerf=' + typeof Cs.performance + ' mark=' + (Cs.performance ? typeof Cs.performance.mark : 'no'));_.Zq=Cs.performance||Cs.mozPerformance||Cs.msPerformance||Cs.webkitPerformance||new Gaa;console.log('[latest09] after-Zq Zq=' + typeof _.Zq + ' mark=' + (_.Zq ? typeof _.Zq.mark : 'no'));")
        .Replace(
            "})(function(){Fs.resolve()});",
            "})(function(){console.log('[latest09] resolving-Fs');Fs.resolve();console.log('[latest09] resolved-Fs')});console.log('[latest09] after-mm-iife');")
        .Replace(
            "_._ModuleManager_initialize=function(a,b){if(!_.Le){if(!_.Oe)return;_.Pe(_.Oe())}_.Le.Vh(a,b)};",
            "console.log('[latest09] before-module-def');_._ModuleManager_initialize=function(a,b){console.log('[latest09] module-call Le=' + typeof _.Le + ' Oe=' + typeof _.Oe + ' arg=' + (typeof a === 'string' ? a.substring(0,24) : typeof a));if(!_.Le){if(!_.Oe){console.log('[latest09] module-no-Oe');return;}_.Pe(_.Oe())}console.log('[latest09] module-before-direct-Vh type=' + typeof _.Le.Vh + ' eqLa=' + (_.Le.Vh === _.La) + ' ctor=' + (_.Le.constructor && _.Le.constructor.name));_.Le.Vh(a,b);console.log('[latest09] module-done')};console.log('[latest09] after-module-def');")
        .Replace(
            "_.k.Vh=function(a,b){if(!(this instanceof Vh))",
            "_.k.Vh=function(a,b){console.log('[latest09] Vh-enter-before-instanceof typea=' + typeof a + ' len=' + (typeof a === 'string' ? a.length : 'na'));var __isVh=this instanceof Vh;console.log('[latest09] Vh-after-instanceof ' + __isVh);if(!__isVh)")
        .Replace(
            "else{a=a.split(\"/\");c=[];for(d=0;d<a.length;d++){",
            "else{console.log('[latest09] Vh-plain-split');a=a.split(\"/\");console.log('[latest09] Vh-parts ' + a.length);c=[];for(d=0;d<a.length;d++){console.log('[latest09] Vh-part ' + d + ':' + a[d]);")
        .Replace(
            "this.ia=c}b&&b.length?",
            "this.ia=c;console.log('[latest09] Vh-after-parse iaLen=' + (this.ia ? this.ia.length : 'no'))}console.log('[latest09] Vh-before-b');b&&b.length?")
        .Replace(
            "Object.freeze(this.ia);\nthis.v==this.U&&",
            "console.log('[latest09] Vh-before-freeze');Object.freeze(this.ia);console.log('[latest09] Vh-after-freeze vEqU=' + (this.v==this.U));\nthis.v==this.U&&")
        .Replace(
            "_.Oe=function(){return new Vh};var ri=[5E3,2E4];_.y(ni,hf);_.k=ni.prototype;_.k.Vh=function(){this.j&&this.j.getId()==\"{base}\"&&this.oe()};",
            "_.Oe=function(){return new Vh};var ri=[5E3,2E4];_.y(ni,hf);_.k=ni.prototype;_.k.Vh=function(){console.log('[latest09] niVh-enter j=' + typeof this.j);var __id=this.j&&this.j.getId();console.log('[latest09] niVh-after-getId id=' + __id);__id==\"{base}\"&&(console.log('[latest09] niVh-before-oe'),this.oe(),console.log('[latest09] niVh-after-oe'))};")
        .Replace(
            "_._ModuleManager_initialize('root/",
            "console.log('[latest09] before-module-call');_._ModuleManager_initialize('root/")
        .Replace(
            "_.Kba.then(function(){_.er(\"ep_init_cus\");",
            "console.log('[latest09] before-Kba-then');_.Kba.then(function(){console.log('[latest09] Kba-then-enter');_.er(\"ep_init_cus\");")
        .Replace(
            "Mq().tick(a,d,b,f);_.$q(c);return e",
            "console.log('[latest09] before-Mq-tick name=' + a);Mq().tick(a,d,b,f);console.log('[latest09] after-Mq-tick');_.$q(c);console.log('[latest09] after-dollarq');return e")
        .Replace(
            "e=_.Op(c||\"\");e.tick[a]=b||(0,_.xm)();",
            "console.log('[latest09] Yq-before-Op a=' + a + ' c=' + c);e=_.Op(c||\"\");console.log('[latest09] Yq-after-Op e=' + typeof e + ' tick=' + (e ? typeof e.tick : 'no'));e.tick[a]=b||(0,_.xm)();console.log('[latest09] Yq-after-tick-set');")
        .Replace(
            "e=_.Op(c||\"\");",
            "console.log('[latest09] Yq-before-Op2 a=' + a + ' c=' + c);e=_.Op(c||\"\");console.log('[latest09] Yq-after-Op2 e=' + typeof e + ' tick=' + (e ? typeof e.tick : 'no'));")
        .Replace(
            "if(e.callback&&e.callback[a])for(e=_.z(e.callback[a]),f=e.next();!f.done;f=e.next())f=f.value,f();e=_.Hp(c);",
            "console.log('[latest09] Yq-before-callback callback=' + (e ? typeof e.callback : 'no'));if(e.callback&&e.callback[a])for(e=_.z(e.callback[a]),f=e.next();!f.done;f=e.next())f=f.value,f();console.log('[latest09] Yq-before-Hp');e=_.Hp(c);console.log('[latest09] Yq-after-Hp e=' + typeof e + ' gelTicks=' + (e ? typeof e.gelTicks : 'no'));")
        .Replace(
            "e.gelTicks&&(e.gelTicks[a]=!0);f=_.Gp(c);e=b||(0,_.xm)();f[a]=e;f=_.Ep(c).cttAuthInfo;",
            "e.gelTicks&&(e.gelTicks[a]=!0);console.log('[latest09] Yq-before-Gp');f=_.Gp(c);console.log('[latest09] Yq-after-Gp f=' + typeof f);e=b||(0,_.xm)();f[a]=e;console.log('[latest09] Yq-before-Ep');f=_.Ep(c).cttAuthInfo;console.log('[latest09] Yq-after-Ep ctt=' + typeof f);")
        .Replace(
            "_.Ra(\"writeEmbed\",nva);",
            "console.log('[latest09] before-writeEmbed typeof-nva=' + typeof nva);_.Ra(\"writeEmbed\",nva);console.log('[latest09] after-writeEmbed typeof-global=' + typeof writeEmbed);")
        .Replace(
            "_.Se();\n}catch(e){_._DumpException(e)}",
            "console.log('[latest09] before-Se');_.Se();console.log('[latest09] after-Se');\n}catch(e){console.log('[latest09] catch-final ' + (e && e.name) + ':' + (e && e.message));_._DumpException(e)}")

ignore (Js.Program.runPageScript """
globalThis.window = globalThis;
globalThis.self = globalThis;
globalThis.parent = globalThis;
globalThis.document = { readyState: 'loading' };
globalThis.navigator = { userAgent: 'probe', onLine: true };
globalThis.location = { href: 'https://www.youtube.com/embed/dQw4w9WgXcQ', protocol: 'https:' };
globalThis.performance = { now: function(){ return 1; }, mark: function(){}, measure: function(){}, clearMarks: function(){}, timing: { navigationStart: 0 } };
globalThis.ytcsi = { tick: function(){}, info: function(){} };
globalThis.addEventListener = function(){};
globalThis.removeEventListener = function(){};
""")

printfn "[latest09] running len=%d" script.Length
printfn "[latest09] marker Vh-enter present=%b" (script.Contains("[latest09] Vh-enter"))

try
    ignore (Js.Program.runPageScript script)
    printfn "[latest09] run-ok"
with ex ->
    printfn "[latest09] run-exn %s" ex.Message

let probe expr =
    let result = Js.Program.runPageScript ("(() => { try { return String(" + expr + "); } catch (e) { return 'ERR:' + (e && e.name) + ':' + (e && e.message); } })()")
    let text =
        if result.IsString then Js.Runtime.LegacyManagedRuntime.valueToString result
        elif result.IsUndefined then "undefined"
        else sprintf "bits=0x%X" (uint64 result.Bits)
    printfn "[latest09-probe] %s => %s" expr text

probe "typeof default_base"
probe "typeof window.default_base"
probe "window.default_base === default_base"
probe "default_base && typeof default_base._ModuleManager_initialize"
probe "default_base && typeof default_base.Kba"
probe "default_base && default_base.Kba && typeof default_base.Kba.then"
probe "typeof writeEmbed"
probe "default_base && typeof default_base.Zq"
probe "default_base && default_base.Zq && typeof default_base.Zq.mark"
probe "default_base && typeof default_base.C"
