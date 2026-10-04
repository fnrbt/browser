import sys,re,glob,os,bisect
log=open(sys.argv[1],errors='replace').read()
m=re.search(r'\[perfmap\] wrote .* to (\S+)',log)
maps=[m.group(1)] if m else []
# all "[perfmap] wrote" lines name the same file; use the last existing
syms=[]
for mp in set(re.findall(r'\[perfmap\] wrote .* to (\S+)',log)):
    if os.path.exists(mp):
        for l in open(mp,errors='replace'):
            p=l.split(' ',2)
            if len(p)==3:
                try: syms.append((int(p[0],16),int(p[1],16),p[2].strip()))
                except: pass
for m in re.finditer(r'compiled (\S+) \((\d+) bytes\) @ 0x([0-9A-Fa-f]+)',log):
    syms.append((int(m.group(3),16),int(m.group(2)),'C_'+m.group(1)))
syms.sort(); starts=[s[0] for s in syms]
def look(a):
    i=bisect.bisect_right(starts,a)-1
    if i>=0 and a<syms[i][0]+max(syms[i][1],1): return '%s+0x%x'%(syms[i][2],a-syms[i][0])
    return '?'
for line in log.splitlines():
    if '[gcfault]' in line and ('rip=' in line or 'frames' in line):
        for k,v in re.findall(r'(rip|ret|\[rsp\])=0x([0-9a-f]+)',line):
            print('  %s %s -> %s'%(k,v.lstrip('0'),look(int(v,16))))
import subprocess,tempfile
mc=re.search(r'\[gcfault\] code base=0x([0-9a-f]+) hex=([0-9a-f]+)',log)
mr=re.search(r'rip=0x([0-9a-f]+)',log)
if mc and mr:
    base=int(mc.group(1),16); code=bytes.fromhex(mc.group(2)); rip=int(mr.group(1),16)
    i=bisect.bisect_right(starts,rip)-1
    start=max(syms[i][0],base) if i>=0 else base
    if start==base: print('  (function start before dump window; disassembly may be misaligned)')
    with tempfile.NamedTemporaryFile(suffix='.bin',delete=False) as f: f.write(code[start-base:]); fn=f.name
    out=subprocess.run(['objdump','-D','-b','binary','-mi386:x86-64','-Mintel','--adjust-vma=0x%x'%start,fn],capture_output=True,text=True).stdout
    lines=[l for l in out.splitlines() if re.match(r'\s+[0-9a-f]+:',l)]
    k=[n for n,l in enumerate(lines) if int(l.split(':')[0],16)==rip]
    k=k[0] if k else len(lines)-1
    n=int(os.environ.get('DIS','40'))
    for l in lines[max(0,k-n):k+1]: print('   '+l)
