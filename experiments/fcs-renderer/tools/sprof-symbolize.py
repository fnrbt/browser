#!/usr/bin/env python3
# usage: sym.py samples.txt symbols.txt [topN]
import sys,bisect,collections
syms=[]
for l in open(sys.argv[2],errors='replace'):
    p=l.rstrip('\n').split(' ',2)
    if len(p)==3:
        try: syms.append((int(p[0],16),int(p[1],16),p[2]))
        except: pass
syms.sort(); starts=[s[0] for s in syms]
lo=min(starts) if starts else 0
def look(a):
    i=bisect.bisect_right(starts,a)-1
    if i<0: return None
    addr,size,name=syms[i]
    lim = size if size>0 else ((syms[i+1][0]-addr) if i+1<len(syms) else 1<<20)
    if name=='BLOCK_END' : return None
    if a<addr+max(lim,1): return name
    return None
top=int(sys.argv[3]) if len(sys.argv)>3 else 40
import os
win=None
if os.path.exists(sys.argv[2]+'.run'):
    win=[int(x) for x in open(sys.argv[2]+'.run').read().split()]
self_=collections.Counter(); incl=collections.Counter(); pairs=collections.Counter(); n=0
for l in open(sys.argv[1]):
    q=l.split()
    if not q: continue
    ts=int(q[4]) if len(q)>4 else 0
    if win and not (win[0]<=ts<=win[1]): continue
    p=[int(x,16) for x in q[:4]]
    n+=1
    names=[look(a) for a in p]
    s=names[0] or ('<native/managed>')
    self_[s]+=1
    callers=[x for x in names[1:] if x]
    pairs[(s, callers[0] if callers else '-')]+=1
    for x in set([s]+callers): incl[x]+=1
print('samples',n)
print('--- self')
for k,v in self_.most_common(top): print('%6.2f%% %6d  %s'%(100.0*v/n,v,k))
print('--- self <- first symbolized caller')
for (k,c),v in pairs.most_common(top): print('%6.2f%% %6d  %s  <-  %s'%(100.0*v/n,v,k,c))
