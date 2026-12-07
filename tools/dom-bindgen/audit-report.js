// The DOM audit, part 2: what the probe page found absent, restricted to what Chrome, Firefox
// and Safari all ship (@mdn/browser-compat-data), by specification.
//   node audit-report.js <out-dir> <browse log>     writes <out-dir>/gap-report.md
const bcd = require('@mdn/browser-compat-data');
const fs = require('fs');
const path = require('path');
const outDir = path.resolve(process.argv[2] || '.');
const lines = fs.readFileSync(process.argv[3], 'utf8').split('\n')
  .map(l => l.replace(/^.*?(AUDIT )/, '$1')).filter(l => l.startsWith('AUDIT '));
const S = JSON.parse(fs.readFileSync(path.join(outDir, 'surface.json'), 'utf8'));
const shipped = (c) => {
  if (!c || !c.__compat) return null;
  const s = c.__compat.support, st = c.__compat.status || {};
  if (st.deprecated) return false;
  const ok = (b) => { let v = s[b]; if (!v) return false; if (Array.isArray(v)) v = v[0]; return v.version_added && v.version_added !== 'preview' && !v.flags && !v.prefix && !v.alternative_name && v.version_removed == null; };
  return ok('chrome') && ok('firefox') && ok('safari');
};
let report = [], tot = { ifaceAll: 0, ifaceShipped: 0, ifaceMissing: 0, memShipped: 0, memMissing: 0 };
const bySpec = {};
for (const name of Object.keys(S)) {
  const api = bcd.api[name];
  const ifaceShipped = S[name].global || S[name].noInterfaceObject ? true : shipped(api);
  tot.ifaceAll++;
  if (!ifaceShipped) continue;
  tot.ifaceShipped++;
  const line = lines.find(l => l.startsWith('AUDIT ' + S[name].spec + ' ' + name + ' '));
  const noIface = line && line.includes('[NO-INTERFACE') && !line.includes('instance exists');
  const missing = line && line.includes(' : ') ? line.split(' : ')[1].split(' | ')[0].split(',') : [];
  const shippedMembers = S[name].members.filter(m => { const c = api && api[m[0]]; return shipped(c) === true; }).map(m => m[0]);
  const miss = [...new Set(missing.map(m => m.replace(/^static /, '')).filter(m => shippedMembers.includes(m)))];
  tot.memShipped += shippedMembers.length;
  tot.memMissing += noIface ? shippedMembers.length : miss.length;
  if (noIface) tot.ifaceMissing++;
  if (noIface || miss.length) {
    (bySpec[S[name].spec] ||= []).push({ name, noIface, n: noIface ? shippedMembers.length : miss.length, of: shippedMembers.length, miss: noIface ? [] : miss });
  }
}
let out = [`Shipped in Chrome+Firefox+Safari: ${tot.ifaceShipped} interfaces, ${tot.memShipped} members. Missing in this browser: ${tot.ifaceMissing} interfaces, ${tot.memMissing} members.`, ''];
const specs = Object.entries(bySpec).map(([s, a]) => [s, a, a.reduce((x, y) => x + y.n, 0)]).sort((a, b) => b[2] - a[2]);
for (const [spec, arr, n] of specs) {
  out.push(`## ${spec}: ${n} missing`);
  for (const e of arr.sort((a, b) => b.n - a.n)) out.push(`- ${e.name}${e.noIface ? ' (whole interface absent)' : ''}: ${e.n}/${e.of}${e.miss.length ? ' — ' + e.miss.join(', ') : ''}`);
  out.push('');
}
fs.writeFileSync(path.join(outDir, 'gap-report.md'), out.join('\n'));
console.log(out.slice(0, 2).join('\n'));
console.log(specs.map(([s, a, n]) => s + ':' + n).join('  '));
