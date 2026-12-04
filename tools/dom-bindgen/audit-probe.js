// The DOM audit, part 1: the Window-exposed surface of the core web platform specs from
// @webref/idl, and a probe page that logs which interfaces and members exist.
//   node audit-probe.js <out-dir>     writes surface.json, audit.html, audit.js
// Serve <out-dir>, browse audit.html with BROWSER_PAGE_CONSOLE=1 WASM_PAGE_TRACE=3, keep the
// log, then: node audit-report.js <out-dir> <log>.
const fs = require('fs');
const path = require('path');
const { parse } = require('webidl2');

const SPECS = `dom html cssom cssom-view uievents geometry hr-time selection-api url encoding fetch xhr
console intersection-observer resize-observer pointerevents touch-events requestidlecallback performance-timeline
user-timing navigation-timing resource-timing paint-timing web-animations FileAPI streams compression webcrypto websockets
IndexedDB storage css-animations css-transitions css-font-loading css-conditional css-typed-om clipboard-apis permissions
fullscreen input-events page-lifecycle scheduling-apis trusted-types referrer-policy beacon mediaqueries-5 css-view-transitions
web-share notifications geolocation screen-orientation visual-viewport largest-contentful-paint event-timing
cookiestore`.split(/\s+/).filter(Boolean);

const dir = path.join(__dirname, 'node_modules', '@webref', 'idl');
const outDir = path.resolve(process.argv[2] || '.');
fs.mkdirSync(outDir, { recursive: true });
const ifaces = new Map();   // name -> {kind, inherit, members: Map(name -> {static, kind}), exposedWindow, legacyNoInterfaceObject, global, spec}
const mixins = new Map();
const includes = [];
const missingSpecs = [];

const exposedOn = (def) => {
  const ext = (def.extAttrs || []).find(a => a.name === 'Exposed');
  if (!ext) return null;
  const rhs = ext.rhs;
  if (!rhs) return null;
  const values = Array.isArray(rhs.value) ? rhs.value.map(v => v.value) : [rhs.value];
  return values;
};
const hasExt = (def, name) => (def.extAttrs || []).some(a => a.name === name);

for (const spec of SPECS) {
  const file = path.join(dir, spec + '.idl');
  if (!fs.existsSync(file)) { missingSpecs.push(spec); continue; }
  const ast = parse(fs.readFileSync(file, 'utf8'));
  for (const def of ast) {
    if (def.type === 'includes') { includes.push([def.target, def.includes]); continue; }
    if (def.type === 'interface mixin') {
      let m = mixins.get(def.name);
      if (!m) { m = { members: new Map(), spec }; mixins.set(def.name, m); }
      addMembers(m, def, spec);
      continue;
    }
    if (def.type !== 'interface' && def.type !== 'namespace' && def.type !== 'callback interface') continue;
    if (def.type === 'callback interface' && !def.members.some(x => x.type === 'const')) continue;
    let i = ifaces.get(def.name);
    if (!i) {
      i = { kind: def.type, inherit: null, members: new Map(), exposed: null, legacyNoInterfaceObject: false, global: false, spec };
      ifaces.set(def.name, i);
    }
    if (!def.partial) {
      i.kind = def.type;
      i.inherit = def.inheritance || null;
      i.exposed = exposedOn(def);
      i.legacyNoInterfaceObject = hasExt(def, 'LegacyNoInterfaceObject');
      i.global = hasExt(def, 'Global');
      i.spec = spec;
      i.legacyWindowAlias = (def.extAttrs || []).find(a => a.name === 'LegacyWindowAlias');
    }
    const partialExposed = def.partial ? exposedOn(def) : null;
    if (partialExposed && !partialExposed.includes('Window') && !partialExposed.includes('*')) continue;
    addMembers(i, def, spec);
  }
}

function addMembers(target, def, spec) {
  for (const m of def.members) {
    if (!m.name) {
      // iterable / maplike / setlike / stringifier
      if (m.type === 'iterable') for (const n of (m.async ? ['entries', 'keys', 'values'] : ['entries', 'forEach', 'keys', 'values'])) add(target, n, false, 'iterable', spec);
      if (m.type === 'maplike') for (const n of ['entries', 'forEach', 'get', 'has', 'keys', 'values', 'size'].concat(m.readonly ? [] : ['set', 'delete', 'clear'])) add(target, n, false, 'maplike', spec);
      if (m.type === 'setlike') for (const n of ['entries', 'forEach', 'has', 'keys', 'values', 'size'].concat(m.readonly ? [] : ['add', 'delete', 'clear'])) add(target, n, false, 'setlike', spec);
      if (m.type === 'operation' && m.special === 'stringifier') add(target, 'toString', false, 'operation', spec);
      continue;
    }
    if (m.type === 'constructor') continue;
    const ex = exposedOn(m);
    if (ex && !ex.includes('Window') && !ex.includes('*')) continue;
    const isStatic = m.special === 'static' || def.type === 'namespace' || m.type === 'const' && false;
    add(target, m.name, isStatic, m.type === 'attribute' && m.special === 'stringifier' ? 'attribute' : m.type, spec);
    if (m.special === 'stringifier' && m.type === 'attribute') add(target, 'toString', false, 'operation', spec);
    if (m.type === 'const') add(target, m.name, true, 'const', spec);   // constants live on both
  }
}
function add(target, name, isStatic, kind, spec) {
  const key = (isStatic ? 'static ' : '') + name;
  if (!target.members.has(key)) target.members.set(key, { name, static: isStatic, kind, spec });
}

for (const [target, mixin] of includes) {
  const i = ifaces.get(target), m = mixins.get(mixin);
  if (!i || !m) continue;
  for (const [k, v] of m.members) if (!i.members.has(k)) i.members.set(k, Object.assign({}, v, { mixin }));
}

const windowExposed = (name) => {
  const i = ifaces.get(name);
  if (!i) return false;
  if (!i.exposed) return i.kind === 'callback interface' || true;
  return i.exposed.includes('Window') || i.exposed.includes('*');
};

const out = {};
for (const [name, i] of ifaces) {
  if (!windowExposed(name)) continue;
  out[name] = {
    kind: i.kind, inherit: i.inherit, global: i.global, noInterfaceObject: i.legacyNoInterfaceObject, spec: i.spec,
    members: [...i.members.values()].map(m => [m.name, m.static ? 1 : 0, m.kind])
  };
}
fs.writeFileSync(path.join(outDir, 'surface.json'), JSON.stringify(out));
console.error('specs missing:', missingSpecs.join(' ') || 'none');
console.error('interfaces:', Object.keys(out).length, 'members:', Object.values(out).reduce((a, i) => a + i.members.length, 0));

// The probe page: the surface inline, and a script that logs one line per interface.
const probe = `
(function(){
var S=${JSON.stringify(out)};
var samples={};
function sample(name,f){try{var v=f();if(v!=null)samples[name]=v}catch(e){}}
var d=document;
sample('Window',function(){return window});sample('Document',function(){return d});sample('HTMLDocument',function(){return d});
sample('Node',function(){return d.body});sample('Element',function(){return d.body});sample('HTMLElement',function(){return d.body});
sample('HTMLBodyElement',function(){return d.body});sample('HTMLHtmlElement',function(){return d.documentElement});sample('HTMLHeadElement',function(){return d.head});
var tags={HTMLDivElement:'div',HTMLAnchorElement:'a',HTMLInputElement:'input',HTMLButtonElement:'button',HTMLFormElement:'form',HTMLSelectElement:'select',
HTMLOptionElement:'option',HTMLTextAreaElement:'textarea',HTMLImageElement:'img',HTMLCanvasElement:'canvas',HTMLScriptElement:'script',HTMLStyleElement:'style',
HTMLLinkElement:'link',HTMLMetaElement:'meta',HTMLIFrameElement:'iframe',HTMLVideoElement:'video',HTMLAudioElement:'audio',HTMLMediaElement:'video',HTMLTemplateElement:'template',
HTMLSpanElement:'span',HTMLParagraphElement:'p',HTMLUListElement:'ul',HTMLOListElement:'ol',HTMLLIElement:'li',HTMLTableElement:'table',HTMLTableRowElement:'tr',
HTMLTableCellElement:'td',HTMLTableSectionElement:'tbody',HTMLLabelElement:'label',HTMLDialogElement:'dialog',HTMLDetailsElement:'details',HTMLSlotElement:'slot',
HTMLHeadingElement:'h1',HTMLPreElement:'pre',HTMLBRElement:'br',HTMLHRElement:'hr',HTMLFieldSetElement:'fieldset',HTMLLegendElement:'legend',HTMLProgressElement:'progress',
HTMLOutputElement:'output',HTMLSourceElement:'source',HTMLPictureElement:'picture',HTMLTitleElement:'title',HTMLBaseElement:'base',HTMLDataListElement:'datalist'};
for(var t in tags)(function(t,tag){sample(t,function(){return d.createElement(tag)})})(t,tags[t]);
sample('Text',function(){return d.createTextNode('x')});sample('CharacterData',function(){return d.createTextNode('x')});
sample('Comment',function(){return d.createComment('x')});sample('DocumentFragment',function(){return d.createDocumentFragment()});
sample('Attr',function(){var e=d.createElement('p');e.setAttribute('a','b');return e.attributes[0]});
sample('NamedNodeMap',function(){return d.body.attributes});sample('DOMTokenList',function(){return d.body.classList});
sample('CSSStyleDeclaration',function(){return d.body.style});sample('NodeList',function(){return d.querySelectorAll('*')});
sample('HTMLCollection',function(){return d.getElementsByTagName('*')});sample('DOMStringMap',function(){return d.body.dataset});
sample('Location',function(){return location});sample('History',function(){return history});sample('Navigator',function(){return navigator});
sample('Screen',function(){return screen});sample('Storage',function(){return localStorage});sample('Performance',function(){return performance});
sample('Event',function(){return new Event('x')});sample('CustomEvent',function(){return new CustomEvent('x')});
sample('MouseEvent',function(){return new MouseEvent('click')});sample('KeyboardEvent',function(){return new KeyboardEvent('keydown')});
sample('UIEvent',function(){return new UIEvent('x')});sample('FocusEvent',function(){return new FocusEvent('focus')});
sample('InputEvent',function(){return new InputEvent('input')});sample('PointerEvent',function(){return new PointerEvent('pointerdown')});
sample('EventTarget',function(){return new EventTarget()});sample('AbortController',function(){return new AbortController()});
sample('AbortSignal',function(){return new AbortController().signal});sample('URL',function(){return new URL('http://a/b?c=d')});
sample('URLSearchParams',function(){return new URLSearchParams('a=b')});sample('Headers',function(){return new Headers()});
sample('Request',function(){return new Request('http://a/')});sample('Response',function(){return new Response('x')});
sample('XMLHttpRequest',function(){return new XMLHttpRequest()});sample('Blob',function(){return new Blob(['x'])});
sample('FormData',function(){return new FormData()});sample('DOMRect',function(){return d.body.getBoundingClientRect()});
sample('DOMRectReadOnly',function(){return d.body.getBoundingClientRect()});sample('Range',function(){return d.createRange()});
sample('Selection',function(){return getSelection()});sample('MutationObserver',function(){return new MutationObserver(function(){})});
sample('TreeWalker',function(){return d.createTreeWalker(d.body)});sample('DOMImplementation',function(){return d.implementation});
sample('DOMParser',function(){return new DOMParser()});sample('TextEncoder',function(){return new TextEncoder()});sample('TextDecoder',function(){return new TextDecoder()});
sample('MediaQueryList',function(){return matchMedia('(min-width:1px)')});sample('CSSStyleSheet',function(){return d.styleSheets[0]});
sample('StyleSheetList',function(){return d.styleSheets});sample('ShadowRoot',function(){return d.createElement('div').attachShadow({mode:'open'})});
sample('CanvasRenderingContext2D',function(){return d.createElement('canvas').getContext('2d')});
var lines=[],totalI=0,missI=0,totalM=0,missM=0;
var names=Object.keys(S).sort();
for(var k=0;k<names.length;k++){
  var n=names[k],I=S[n];totalI++;
  var obj;
  if(I.global) obj=globalThis;
  else { try{obj=globalThis[n]}catch(e){obj=undefined} }
  var present=I.kind==='namespace'?(obj!=null&&typeof obj==='object'):(typeof obj==='function');
  if(I.noInterfaceObject||I.global)present=true;
  var s=samples[n];
  var miss=[],instOnly=[];
  for(var j=0;j<I.members.length;j++){
    var m=I.members[j],name=m[0],st=m[1];totalM++;
    var ok=false;
    try{
      if(I.global) ok=name in globalThis;
      else if(I.kind==='namespace') ok=obj!=null&&name in obj;
      else if(st) ok=typeof obj==='function'&&name in obj;
      else ok=typeof obj==='function'&&obj.prototype!=null&&name in obj.prototype;
    }catch(e){ok=false}
    if(!ok){
      var onInst=false;try{onInst=s!=null&&!st&&name in Object(s)}catch(e){}
      if(onInst)instOnly.push(name);else{miss.push((st?'static ':'')+name);missM++}
    }
  }
  if(!present)missI++;
  if(!present||miss.length||instOnly.length)
    lines.push('AUDIT '+I.spec+' '+n+(present?'':' [NO-INTERFACE'+(s!=null?', instance exists':'')+']')+' total='+I.members.length+' missing='+miss.length+(miss.length?' : '+miss.join(','):'')+(instOnly.length?' | instance-only: '+instOnly.join(','):''));
}
lines.push('AUDIT-SUMMARY interfaces='+totalI+' missing-interfaces='+missI+' members='+totalM+' missing-members='+missM);
for(var q=0;q<lines.length;q++)console.log(lines[q]);
d.body.textContent='audit done: '+lines[lines.length-1];
})();
`;
fs.writeFileSync(path.join(outDir, 'audit.js'), probe);
fs.writeFileSync(path.join(outDir, 'audit.html'), '<!doctype html><html><head><title>audit</title><style>p{}</style></head><body><p>auditing</p><script src="audit.js"></script></body></html>');
