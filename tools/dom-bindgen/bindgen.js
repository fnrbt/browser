// Generates the F# DOM bindings from WebIDL (docs/DOM-BINDINGS-DESIGN.md).
//
//   node tools/dom-bindgen/bindgen.js        (after `npm ci` in tools/dom-bindgen)
//
// Input: every Window-exposed definition of @webref/idl (pinned in package.json) and the
// hand-written implementation modules engine/dom/<Name>.fs (module Browser.DomImpl.<Name>,
// one per interface or mixin). A member is bound only when its implementation module defines
// it, at the top level and not private (a writable attribute needs both accessors):
//   attribute x    get_x / set_x
//   operation f    f
//   constructor    construct
//   static op f    static_f   (on the interface object; no receiver)
//   stringifier    toString   (an anonymous `stringifier;`; a stringifier attribute's toString
//                  is its getter)
//   receiver       is : DomNode -> bool  (inherited from the nearest ancestor that has one), or,
//                  for an interface whose objects are not nodes, receiver : JsValue -> T option
//                  (its members take the T; arguments and results of the interface are JsValue)
//   static operation f   static_f  (no receiver)
// A member marked [CEReactions] runs in Reactions.scope (an element queue pushed and its
// reactions run when the member returns).
// Event handler IDL attributes (EventHandler, OnErrorEventHandler, OnBeforeUnloadEventHandler) of
// an emitted interface and its mixins are bound to one shared implementation (Events.fs), for the
// specifications in `handlerSpecs`. The interfaces in `dictionaryEvents` are Event and its
// subclasses whose constructor converts its init dictionary (WebIDL dictionary conversion,
// generated) and whose attributes of the same name as a dictionary member read the converted
// member (Events.field), unless their module implements them. A [Global] interface (Window) has
// its members on the global object.
// A function whose first parameter is named `ctx` receives the world's VmDom.Context.
// Members of a mixin come from the interface's module first, then the mixin's.
// An overloaded operation's implementation takes the arguments array and picks the overload.
//
// Output (never edited by hand): engine/dom/Generated/<spec>.g.fs, and
// engine/dom/Generated/sources.txt, the ordered F# sources the engine image compiles.
'use strict';
const fs = require('fs');
const path = require('path');
const { parse } = require('webidl2');

const repo = path.resolve(__dirname, '..', '..');
const domDir = path.join(repo, 'engine', 'dom');
const outDir = path.join(domDir, 'Generated');
const idlDir = path.join(__dirname, 'node_modules', '@webref', 'idl');

// ---- IDL -------------------------------------------------------------------------------------

const exposedOn = (def) => {
  const ext = (def.extAttrs || []).find(a => a.name === 'Exposed');
  if (!ext || !ext.rhs) return null;
  if (ext.rhs.type === '*') return ['*'];
  return Array.isArray(ext.rhs.value) ? ext.rhs.value.map(v => v.value) : [ext.rhs.value];
};
const onWindow = (list) => !list || list.includes('Window') || list.includes('*');
const hasExt = (def, name) => (def.extAttrs || []).some(a => a.name === name);

const interfaces = new Map();  // name -> { name, spec, inherit, members: [], ctors: [], mixin: false }
const mixins = new Map();
const dictionaries = new Map();  // name -> { inherit, members: [] }
const includes = [];

function entry(map, name, spec, mixin) {
  let e = map.get(name);
  if (!e) { e = { name, spec, inherit: null, members: [], ctors: [], mixin, exposed: null }; map.set(name, e); }
  return e;
}

for (const file of fs.readdirSync(idlDir).filter(f => f.endsWith('.idl')).sort()) {
  const spec = file.slice(0, -4);
  let ast;
  try { ast = parse(fs.readFileSync(path.join(idlDir, file), 'utf8')); } catch (e) { continue; }
  for (const def of ast) {
    if (def.type === 'includes') { includes.push([def.target, def.includes]); continue; }
    if (def.type === 'dictionary') {
      let d = dictionaries.get(def.name);
      if (!d) { d = { inherit: null, members: [] }; dictionaries.set(def.name, d); }
      if (!def.partial) d.inherit = def.inheritance || null;
      for (const m of def.members) d.members.push(Object.assign(m, { spec }));
      continue;
    }
    const isMixin = def.type === 'interface mixin';
    if (!isMixin && def.type !== 'interface') continue;
    if (def.partial && !onWindow(exposedOn(def))) continue;
    const e = entry(isMixin ? mixins : interfaces, def.name, spec, isMixin);
    if (!def.partial) { e.spec = spec; e.inherit = def.inheritance || null; e.exposed = exposedOn(def); e.extAttrs = def.extAttrs; }
    for (const m of def.members) {
      if (!onWindow(exposedOn(m))) continue;
      if (m.type === 'constructor') { e.ctors.push(m); continue; }
      e.members.push(Object.assign(m, { from: def.name, spec }));
    }
  }
}
for (const [target, mixin] of includes) {
  const t = interfaces.get(target), m = mixins.get(mixin);
  if (t && m) t.includes = (t.includes || []).concat([mixin]);
}

// ---- implementation modules -------------------------------------------------------------------

const impls = new Map();  // module name -> Map(function name -> { ctx })
for (const file of fs.existsSync(domDir) ? fs.readdirSync(domDir) : []) {
  if (!file.endsWith('.fs')) continue;
  const text = fs.readFileSync(path.join(domDir, file), 'utf8');
  const mod = /^module\s+Browser\.DomImpl\.(\w+)/m.exec(text);
  if (!mod) continue;
  const fns = new Map();
  // A name F# reserves is written ``name`` (IDBCursor's `continue`).
  const re = /^let\s+(?:rec\s+|inline\s+)?(?!private\b)(?:``)?([A-Za-z_]\w*)(?:``)?\s*(\(\s*ctx\b)?/gm;
  let m;
  while ((m = re.exec(text))) fns.set(m[1], { ctx: !!m[2] });
  impls.set(mod[1], { file, fns });
}

function inheritanceChain(name) {
  const chain = [];
  for (let n = name; n; n = interfaces.get(n) && interfaces.get(n).inherit) chain.push(n);
  return chain;
}
const hasReceiver = (name) => impls.has(name) && impls.get(name).fns.has('receiver');
const isNodeInterface = (name) => interfaces.has(name) && !hasReceiver(name) && inheritanceChain(name).includes('Node');

// The receiver / argument predicate of a node interface: the nearest `is` up the chain.
function predicateOf(name) {
  for (const n of inheritanceChain(name)) {
    const impl = impls.get(n);
    if (impl && impl.fns.has('is')) return `Browser.DomImpl.${n}.is`;
  }
  return 'Binding.anyNode';
}

function implFor(iface, member, fnName) {
  const own = impls.get(iface.name);
  if (own && own.fns.has(fnName)) return { mod: iface.name, ...own.fns.get(fnName) };
  if (member.from !== iface.name) {
    const mixin = impls.get(member.from);
    if (mixin && mixin.fns.has(fnName)) return { mod: member.from, ...mixin.fns.get(fnName) };
  }
  return null;
}

// ---- types ---------------------------------------------------------------------------------

const stringTypes = new Set(['DOMString', 'USVString', 'ByteString', 'CSSOMString']);
// USVString: lone surrogates become U+FFFD (WebIDL §3.2.11).
const stringConversion = (name) => name === 'USVString' ? 'Binding.toUSVString' : 'Binding.toDOMString';
const integerTypes = {  // name -> F# conversion; unsigned long and long long need int64
  'boolean': null,
  'byte': 'Binding.toByte', 'octet': 'Binding.toOctet',
  'short': 'Binding.toShort', 'unsigned short': 'Binding.toUnsignedShort',
  'long': 'Binding.toLong', 'unsigned long': 'Binding.toUnsignedLong',
  'long long': 'Binding.toLongLong', 'unsigned long long': 'Binding.toUnsignedLongLong',
};

// What an IDL type becomes: { fs: F# type, from: JsValue -> F# expression, to: F# -> JsValue }.
function typeOf(t, extAttrs) {
  const legacyNull = (extAttrs || []).some(a => a.name === 'LegacyNullToEmptyString') ||
    (t.extAttrs || []).some(a => a.name === 'LegacyNullToEmptyString');
  if (t.union || t.generic || t.idlType === 'any' || t.idlType === 'object') return jsValue();
  const name = t.idlType;
  let base;
  if (stringTypes.has(name)) {
    base = { fs: 'string', from: legacyNull ? 'Binding.toDOMStringLegacyNull' : stringConversion(name), to: 'JsInterop.ofString' };
  } else if (name === 'boolean') {
    base = { fs: 'bool', from: 'JsInterop.toBoolean', to: 'JsInterop.ofBoolean' };
  } else if (name in integerTypes) {
    const wide = /long( long)?$/.test(name) && name !== 'long';
    base = wide ? { fs: 'int64', from: integerTypes[name], to: 'Binding.ofInt64' }
                : { fs: 'int', from: integerTypes[name], to: 'JsInterop.ofInt' };
  } else if (name === 'double' || name === 'float') {
    base = { fs: 'float', from: 'Binding.toFiniteDouble', to: 'JsInterop.ofNumber' };
  } else if (name === 'unrestricted double' || name === 'unrestricted float') {
    base = { fs: 'float', from: 'JsInterop.toNumber', to: 'JsInterop.ofNumber' };
  } else if (name === 'undefined') {
    base = { fs: 'unit', from: null, to: null };
  } else if (isNodeInterface(name)) {
    base = { fs: 'DomNode', from: `Binding.toNode "${name}" ${predicateOf(name)}`, to: 'Binding.ofNode' };
  } else {
    return jsValue();
  }
  if (!t.nullable) return base;
  if (base.fs === 'DomNode') return { fs: 'DomNode option', from: `Binding.toNullableNode "${name}" ${predicateOf(name)}`, to: 'Binding.ofNodeOption' };
  if (base.fs === 'string') return { fs: 'string option', from: 'Binding.toNullableString', to: 'Binding.ofStringOption' };
  return { fs: `${base.fs} option`, from: `Binding.nullable (${base.from})`, to: `Binding.ofOption (${base.to})` };
}
const jsValue = () => ({ fs: 'JsValue', from: '', to: '' });

function defaultLiteral(arg, ty) {
  const d = arg.default;
  if (!d) return null;
  if (d.type === 'string') return JSON.stringify(d.value);
  if (d.type === 'boolean') return d.value ? 'true' : 'false';
  if (d.type === 'number') return ty.fs === 'float' ? (String(d.value).includes('.') ? d.value : d.value + '.0') : ty.fs === 'int64' ? d.value + 'L' : String(d.value);
  if (d.type === 'null') return 'None';
  return null;  // {} and [] defaults: the argument stays a JsValue
}

// The F# expression for argument i of an operation.
function argument(op, arg, i, fixed) {
  const at = fixed ? `a${i}` : `(Binding.arg args ${i})`;
  if (arg.variadic) {
    const ty = typeOf(arg.idlType, arg.extAttrs);
    return ty.from ? `(Binding.rest args ${i} |> List.map (${ty.from}))` : `(Binding.rest args ${i})`;
  }
  const ty = typeOf(arg.idlType, arg.extAttrs);
  const convert = (v) => ty.from ? `(${ty.from} ${v})` : v;
  if (!arg.optional) return convert(at);
  if (ty.fs === 'JsValue') return at;  // a union or dictionary: the implementation reads undefined itself
  const lit = defaultLiteral(arg, ty);
  if (lit !== null) return `(let v = ${at} in if Binding.isUndefined v then ${lit} else ${convert('v')})`;
  if (ty.fs === 'JsValue') return at;
  return `(let v = ${at} in if Binding.isUndefined v then None else Some ${convert('v')})`;
}

// ---- emit ----------------------------------------------------------------------------------

const fsString = (s) => JSON.stringify(s);
const ident = (n) => /^(type|class|module|namespace|open|function|default|base|member|override|abstract|end|done|to|of|in|do|as|val|use|new|null|select|global|const|fixed|include|process|pure|sealed|trait|virtual|params|parallel|component|atomic|break|checked|constraint|constructor|continue|eager|event|external|functor|method|mixin|object|protected|tailcall|elif|let|match|when|with|yield|rec|mutable|inline|assert|lazy|exception|extern|finally|fun|if|then|else|interface|internal|private|public|static|struct|upcast|downcast|void|while|for|try|and|or|not|begin)$/.test(n) ? '``' + n + '``' : n;

// ---- events ----------------------------------------------------------------------------------

const handlerTypes = new Set(['EventHandler', 'OnErrorEventHandler', 'OnBeforeUnloadEventHandler']);
// Specifications whose event handlers and event init dictionary members are bound: the shipped
// ones. Left out: incubations, and touch events (desktop browsers expose ontouchstart only on a
// touch device, and pages read its presence as one).
const handlerSpecs = new Set(['html', 'dom', 'uievents', 'pointerevents', 'pointerlock', 'css-animations',
  'css-transitions', 'selection-api', 'fullscreen', 'cssom-view', 'clipboard-apis', 'gamepad', 'xhr', 'websockets', 'FileAPI', 'IndexedDB']);
// Event and the subclasses constructed from their init dictionary (see the header).
const dictionaryEvents = new Set(['Event', 'CustomEvent', 'UIEvent', 'MouseEvent', 'PointerEvent', 'WheelEvent', 'DragEvent', 'ClipboardEvent',
  'KeyboardEvent', 'FocusEvent', 'InputEvent', 'CompositionEvent', 'ErrorEvent', 'PromiseRejectionEvent',
  'MessageEvent', 'HashChangeEvent', 'PopStateEvent', 'PageTransitionEvent', 'ProgressEvent', 'AnimationEvent',
  'TransitionEvent', 'SubmitEvent', 'CloseEvent', 'FormDataEvent', 'IDBVersionChangeEvent']);
const isHandler = (m) => m.type === 'attribute' && handlerTypes.has(m.idlType.idlType) && handlerSpecs.has(m.spec);

// The members of a dictionary and its ancestors, in WebIDL conversion order: ancestors first,
// each dictionary's members in lexicographic order.
function dictionaryMembers(name) {
  const levels = [];
  for (let n = name; n && dictionaries.has(n); n = dictionaries.get(n).inherit) levels.unshift(dictionaries.get(n));
  const byName = (a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0);
  return [].concat(...levels.map(l => l.members.filter(m => handlerSpecs.has(m.spec)).slice().sort(byName)));
}

function memberDefault(m) {
  const d = m.default;
  if (!d) return null;
  if (d.type === 'null') return 'JsInterop.nullValue ()';
  if (d.type === 'sequence') return 'JsInterop.newArray 0';
  if (d.type === 'dictionary') return 'JsInterop.newObject ()';
  if (d.type === 'string') return `JsInterop.ofString ${JSON.stringify(d.value)}`;
  if (d.type === 'boolean') return `JsInterop.ofBoolean ${d.value ? 'true' : 'false'}`;
  if (d.type === 'number') return `JsInterop.ofNumber ${Number(d.value).toFixed(1)}`;
  return null;
}

// The constructor of a dictionary event: converts the init dictionary into the event's fields.
function dictionaryEventConstructor(iface, ctor) {
  const name = iface.name;
  const dict = ctor.arguments[1] && ctor.arguments[1].idlType.idlType;
  const chain = inheritanceChain(name).filter(n => dictionaryEvents.has(n));
  const lines = [];
  lines.push(`Some (fun this args ->`);
  lines.push(`        Binding.requireArguments ${fsString(name)} "constructor" 1 args`);
  lines.push(`        let init = Binding.dictionary ${fsString(name)} (Binding.arg args 1)`);
  lines.push(`        let fields = JsInterop.newObject ()`);
  for (const m of dictionaryMembers(dict)) {
    const ty = typeOf(m.idlType, m.extAttrs);
    const conv = ty.from ? `${ty.to} (${ty.from} v)` : 'v';
    const dflt = memberDefault(m);
    lines.push(`        let v = Binding.dictionaryValue init ${fsString(m.name)}`);
    if (m.required) {
      lines.push(`        if Binding.isUndefined v then Binding.typeError<unit> ${fsString(`Failed to construct '${name}': required member ${m.name} is undefined.`)}`);
      lines.push(`        JsInterop.set fields ${fsString(m.name)} (${conv})`);
    } else if (dflt) {
      lines.push(`        JsInterop.set fields ${fsString(m.name)} (if Binding.isUndefined v then ${dflt} else ${conv})`);
    } else {
      lines.push(`        if not (Binding.isUndefined v) then JsInterop.set fields ${fsString(m.name)} (${conv})`);
    }
  }
  lines.push(`        Binding.constructed realm this (JsInterop.ofShared (Events.create [ ${chain.map(fsString).join('; ')} ] (Binding.toDOMString (Binding.arg args 0)) fields)))`);
  return { expr: lines.join('\n'), members: new Set(dictionaryMembers(dict).map(m => m.name)) };
}

function emitInterface(iface) {
  const name = iface.name;
  const out = [];
  const is = predicateOf(name);
  const recv = hasReceiver(name)
    ? `Binding.receiverOf ${fsString(name)} Browser.DomImpl.${name}.receiver this`
    : `Binding.receiver ${fsString(name)} ${is} this`;
  const ceReactions = (m, expr) => hasExt(m, 'CEReactions') ? `Reactions.scope (fun () -> ${expr})` : expr;
  const call = (impl, fnName, args) =>
    `Browser.DomImpl.${impl.mod}.${ident(fnName)} ${impl.ctx ? '(Types.world ()).Ctx ' : ''}${args.join(' ')}`;
  const ctorImpl = impls.get(name) && impls.get(name).fns.get('construct');
  const dictionaryEvent = dictionaryEvents.has(name) && iface.ctors.length > 0;
  const ctor = (ctorImpl || dictionaryEvent) && iface.ctors[0];
  let ctorExpr = 'None';
  let fieldMembers = new Set();
  if (ctorImpl && ctor) {
    const argExprs = ctor.arguments.map((a, i) => argument(ctor, a, i));
    const wrapCtor = isNodeInterface(name) ? 'Binding.ofNode' : 'JsInterop.ofShared';
    ctorExpr = `Some (fun this args -> Binding.constructed realm this (${wrapCtor} (${call({ mod: name, ...ctorImpl }, 'construct', argExprs.length ? argExprs : ['()'])})))`;
  } else if (dictionaryEvent) {
    const generated = dictionaryEventConstructor(iface, ctor);
    ctorExpr = generated.expr;
    fieldMembers = generated.members;
  }
  const ctorLength = ctor ? ctor.arguments.filter(a => !a.optional && !a.variadic).length : 0;
  const global = hasExt(iface, 'Global');
  out.push(`let install${name} (realm: Binding.Realm) (ctx: VmDom.Context) =`);
  out.push(`    let ${global ? 'prototype' : 'target'} = Binding.defineInterface realm ${fsString(name)} ${iface.inherit ? `(Some ${fsString(iface.inherit)})` : 'None'} ${ctorLength} (${ctorExpr})`);
  // A [Global] interface's members are properties of the global object itself.
  if (global) out.push(`    let target = realm.Global`, `    prototype |> ignore`);
  out.push(`    ctx |> ignore`);
  const members = iface.members.concat(...(iface.includes || []).map(m => mixins.get(m).members));
  const seen = new Set();
  let bound = 0;
  for (const m of members) {
    if (m.type === 'const') {
      const v = m.value.type === 'number' ? m.value.value : null;
      if (v === null) continue;
      out.push(`    Binding.constant realm target ${fsString(m.name)} (JsInterop.ofNumber ${Number(v).toFixed(1)})`);
      continue;
    }
    if (m.type === 'operation' && m.special === 'stringifier' && !m.name) {
      const impl = implFor(iface, m, 'toString');
      if (!impl || seen.has('stringifier')) continue;
      seen.add('stringifier');
      out.push(`    Binding.operation0 realm target "toString" 0 (fun this argc ->`, `        argc |> ignore`);
      out.push(`        JsInterop.ofString (${call(impl, 'toString', ['(' + recv + ')'])}))`);
      bound++;
      continue;
    }
    if (m.type === 'operation' && m.special === 'static' && m.name) {
      const impl = implFor(iface, m, 'static_' + m.name);
      if (!impl || seen.has('static ' + m.name)) continue;
      seen.add('static ' + m.name);
      const required = m.arguments.filter(a => !a.optional && !a.variadic).length;
      const ret = typeOf(m.idlType, m.extAttrs);
      const fixed = !m.arguments.some(a => a.variadic) && m.arguments.length <= 6;
      if (!fixed) throw new Error(`${name}.${m.name}: variadic static operations are not generated yet`);
      const argExprs = m.arguments.map((a, i) => argument(m, a, i, true));
      const value = call(impl, 'static_' + m.name, argExprs.length ? argExprs : ['()']);
      const params = m.arguments.map((_, i) => `a${i}`).join(' ');
      out.push(`    Binding.operation${m.arguments.length} realm (JsInterop.get ${global ? 'prototype' : 'target'} "constructor") ${fsString(m.name)} ${required} (fun _ argc ${params}${params ? ' ' : ''}->`);
      if (required > 0) out.push(`        Binding.requireArgumentCount ${fsString(name)} ${fsString(m.name)} ${required} argc`);
      else out.push(`        argc |> ignore`);
      if (ret.fs === 'unit') out.push(`        ${value}`, `        JsInterop.undefined ())`);
      else out.push(`        ${ret.to ? `${ret.to} (${value})` : value})`);
      bound++;
      continue;
    }
    if (!m.name || m.special === 'static' || seen.has(m.type + ' ' + m.name)) continue;
    if (m.type === 'attribute' && isHandler(m) && !implFor(iface, m, 'get_' + m.name)) {
      // The shared event handler implementation; the handler's name is the attribute's without "on".
      seen.add(m.type + ' ' + m.name);
      const handler = fsString(m.name.slice(2));
      out.push(`    Binding.attribute realm target ${fsString(m.name)}`);
      out.push(`        (fun this -> ignore (${recv}); Events.getHandler this ${handler})`);
      out.push(`        (Some (fun this value -> ignore (${recv}); Events.setHandler this ${handler} value))`);
      bound++;
      continue;
    }
    if (m.type === 'attribute') {
      const getter = implFor(iface, m, 'get_' + m.name);
      const setter = m.readonly ? null : implFor(iface, m, 'set_' + m.name);
      if (!getter && m.readonly && fieldMembers.has(m.name) && handlerSpecs.has(m.spec)) {
        // A dictionary event's attribute: the converted init member.
        seen.add(m.type + ' ' + m.name);
        out.push(`    Binding.attribute realm target ${fsString(m.name)}`);
        out.push(`        (fun this -> Events.field ${fsString(name)} this ${fsString(m.name)})`);
        out.push(`        None`);
        bound++;
        continue;
      }
      // A writable attribute is bound only whole: a getter alone would make assignments no-ops.
      if (!getter || (!m.readonly && !setter)) continue;
      seen.add(m.type + ' ' + m.name);
      const ty = typeOf(m.idlType, m.extAttrs);
      const value = call(getter, 'get_' + m.name, ['(' + recv + ')']);
      if (hasExt(m, 'LegacyUnforgeable') && !setter) {
        // An own accessor of every instance (Binding.applyUnforgeable), not on the prototype.
        out.push(`    Binding.unforgeableAttribute realm ${fsString(name)} ${fsString(m.name)}`);
        out.push(`        (fun this -> ${ty.to ? `${ty.to} (${value})` : value})`);
        bound++;
        continue;
      }
      out.push(`    Binding.attribute realm target ${fsString(m.name)}`);
      out.push(`        (fun this -> ${ty.to ? `${ty.to} (${value})` : value})`);
      if (setter) {
        const conv = ty.from ? `(${ty.from} value)` : 'value';
        out.push(`        (Some (fun this value -> ${ceReactions(m, call(setter, 'set_' + m.name, ['(' + recv + ')', conv]))}))`);
      } else if (m.readonly && hasExt(m, 'Replaceable')) {
        // [Replaceable] (WebIDL §3.7.9): an assignment defines an own data property in its place.
        out.push(`        (Some (fun this value -> Binding.defineValue realm this ${fsString(m.name)} value true true true))`);
      } else {
        out.push(`        None`);
      }
      if (m.special === 'stringifier') {
        seen.add('stringifier');
        out.push(`    Binding.operation0 realm target "toString" 0 (fun this argc ->`, `        argc |> ignore`);
        out.push(`        ${ty.to ? `${ty.to} (${value})` : value})`);
      }
      bound++;
    } else if (m.type === 'operation') {
      const impl = implFor(iface, m, m.name);
      if (!impl) continue;
      seen.add(m.type + ' ' + m.name);
      const ops = members.filter(o => o.type === 'operation' && o.name === m.name && o.special !== 'static');
      if (ops.length > 1) {
        // Overloads: the implementation takes the arguments array and picks the overload itself.
        const required = Math.min(...ops.map(o => o.arguments.filter(a => !a.optional && !a.variadic).length));
        out.push(`    Binding.operation realm target ${fsString(m.name)} ${required} (fun this args ->`);
        if (required > 0) out.push(`        Binding.requireArguments ${fsString(name)} ${fsString(m.name)} ${required} args`);
        out.push(`        ${ceReactions(m, call(impl, m.name, ['(' + recv + ')', 'args']))})`);
        bound++;
        continue;
      }
      const required = m.arguments.filter(a => !a.optional && !a.variadic).length;
      const ret = typeOf(m.idlType, m.extAttrs);
      // Without a variadic argument the callback takes the arguments themselves (no array).
      const fixed = !m.arguments.some(a => a.variadic) && m.arguments.length <= 6;
      const argExprs = m.arguments.map((a, i) => argument(m, a, i, fixed));
      const value = ceReactions(m, call(impl, m.name, ['(' + recv + ')'].concat(argExprs)));
      if (fixed) {
        const params = m.arguments.map((_, i) => `a${i}`).join(' ');
        out.push(`    Binding.operation${m.arguments.length} realm target ${fsString(m.name)} ${required} (fun this argc ${params}${params ? ' ' : ''}->`);
        if (required > 0) out.push(`        Binding.requireArgumentCount ${fsString(name)} ${fsString(m.name)} ${required} argc`);
        else out.push(`        argc |> ignore`);
      } else {
        out.push(`    Binding.operation realm target ${fsString(m.name)} ${required} (fun this args ->`);
        if (required > 0) out.push(`        Binding.requireArguments ${fsString(name)} ${fsString(m.name)} ${required} args`);
      }
      if (ret.fs === 'unit') out.push(`        ${value}`, `        JsInterop.undefined ())`);
      else out.push(`        ${ret.to ? `${ret.to} (${value})` : value})`);
      bound++;
    }
  }
  return { text: out.join('\n'), bound };
}

// Interfaces with an implementation module, parents first.
const emitted = [...interfaces.values()].filter(i => (impls.has(i.name) || dictionaryEvents.has(i.name)) && onWindow(i.exposed));
const depth = (i) => inheritanceChain(i.name).length;
emitted.sort((a, b) => depth(a) - depth(b) || a.name.localeCompare(b.name));

for (const [mod] of impls) {
  if (!interfaces.has(mod) && !mixins.has(mod)) console.warn(`warning: engine/dom module ${mod} names no interface or mixin`);
}

const bySpec = new Map();
for (const i of emitted) (bySpec.get(i.spec) || bySpec.set(i.spec, []).get(i.spec)).push(i);

fs.mkdirSync(outDir, { recursive: true });
for (const f of fs.readdirSync(outDir)) if (f.endsWith('.g.fs')) fs.unlinkSync(path.join(outDir, f));
const specModule = (spec) => spec.split(/[-_]/).map(s => s[0].toUpperCase() + s.slice(1)).join('');
const generated = [];
let total = 0;
// One install order across specs: a spec file may only use interfaces installed before it.
const specOrder = [...bySpec.keys()].sort((a, b) =>
  Math.min(...bySpec.get(a).map(depth)) - Math.min(...bySpec.get(b).map(depth)) || a.localeCompare(b));
for (const spec of specOrder) {
  const list = bySpec.get(spec);
  const parts = list.map(emitInterface);
  total += parts.reduce((n, p) => n + p.bound, 0);
  const text = [
    `// Generated by tools/dom-bindgen/bindgen.js from @webref/idl ${spec}.idl. Do not edit.`,
    `module Browser.DomBindings.${specModule(spec)}`,
    '',
    'open Browser',
    'open Browser.MutableDom',
    'open Browser.DomBindings',
    '',
    ...parts.map(p => p.text + '\n'),
    '/// Installs the interfaces of this specification, parents first.',
    'let install (realm: Binding.Realm) (ctx: VmDom.Context) =',
    ...list.map(i => `    install${i.name} realm ctx`),
    '',
  ].join('\n');
  const file = `${specModule(spec)}.g.fs`;
  fs.writeFileSync(path.join(outDir, file), text);
  generated.push({ file, module: specModule(spec) });
}

// Sources in compile order: helpers, implementation modules (mixins, then interfaces parents
// first), the generated bindings, the installer.
const mixinImpls = [...impls.keys()].filter(m => mixins.has(m)).sort();
const ifaceImpls = emitted.map(i => i.name).filter(n => impls.has(n));
// Support modules (not interfaces): what the implementation modules share, in dependency order.
const support = ['Types.fs', 'Attributes.fs', 'Observers.fs', 'Reactions.fs', 'Tree.fs', 'Selects.fs', 'FormOwner.fs', 'Collections.fs', 'CssomState.fs', 'EncodingIndexes.fs', 'Encodings.fs', 'Files.fs', 'Forms.fs', 'Events.fs', 'StructuredClone.fs', 'IndexedDb.fs', 'WebStorage.fs'];
// The names of the event handlers content attributes can set (without "on"): an element's
// (GlobalEventHandlers, DocumentAndElementEventHandlers) and those of the body and frameset
// elements that act on the window (WindowEventHandlers).
const handlerNames = (mixin) => !mixins.has(mixin) ? [] : [...new Set(mixins.get(mixin).members.filter(isHandler).map(m => m.name.slice(2)))];
const fsList = (names) => '[ ' + names.map(fsString).join('; ') + ' ]';
fs.writeFileSync(path.join(outDir, 'HandlerNames.g.fs'), [
  '// Generated by tools/dom-bindgen/bindgen.js from @webref/idl. Do not edit.',
  '/// The event handlers content attributes set, by name without "on".',
  'module Browser.DomBindings.HandlerNames',
  '',
  '/// GlobalEventHandlers and DocumentAndElementEventHandlers: the event handlers of elements.',
  `let element = ${fsList(handlerNames('GlobalEventHandlers').concat(handlerNames('DocumentAndElementEventHandlers')))}`,
  '',
  '/// WindowEventHandlers: those of the body and frameset elements, which act on the window.',
  `let window = ${fsList(handlerNames('WindowEventHandlers'))}`,
  ''].join('\n'));
const order = ['Binding.fs', 'Generated/HandlerNames.g.fs'].concat(support)
  .concat(mixinImpls.map(m => impls.get(m).file))
  .concat(ifaceImpls.map(m => impls.get(m).file))
  .concat(generated.map(g => 'Generated/' + g.file))
  .concat(['Generated/All.g.fs', 'DedicatedWorker.fs', 'FontLoading.fs', 'Install.fs']);
fs.writeFileSync(path.join(outDir, 'All.g.fs'), [
  '// Generated by tools/dom-bindgen/bindgen.js. Do not edit.',
  'module Browser.DomBindings.All',
  '',
  'open Browser',
  'open Browser.DomBindings',
  '',
  '/// Every generated interface, parents first across specifications (DragEvent, in HTML,',
  '/// extends MouseEvent, in UI Events).',
  'let install (realm: Binding.Realm) (ctx: VmDom.Context) =',
  ...(emitted.length ? emitted.map(i => `    ${specModule(i.spec)}.install${i.name} realm ctx`) : ['    ()']),
  ''].join('\n'));
fs.writeFileSync(path.join(outDir, 'sources.txt'), order.join('\n') + '\n');
console.log(`${emitted.length} interfaces, ${total} members bound: ${emitted.map(i => i.name).join(', ')}`);
