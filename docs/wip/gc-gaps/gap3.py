p='/home/dave/Dev/browser-suspend/js/Runtime/BuiltinRegistry.fs'
s=open(p).read()
def rep(old,new,count=1):
    global s
    c=s.count(old); assert c==count,(c,old[:100]); s=s.replace(old,new)
old='''                    // Array default stringification follows Array#join(",")
                    let a = Arr.open_ value
                    let len = Arr.length a
                    let strAddr = allocPtr()
'''
new='''                    // Array default stringification follows Array#join(",")
                    // Its length first: the string is allocated with its size
                    // (Str.create checks a long one against the heap and collects),
                    // not written at the allocation pointer as it grows.
                    let a0 = Arr.open_ value
                    let len = Arr.length a0
                    let mutable total = 0L
                    let mutable li = 0L
                    while li < len do
                        if li > 0L then total <- total + 1L
                        let elem = Arr.get a0 li
                        let elemTag = elem &&& 7
                        if elemTag = 1 then
                            let mutable n = int64 (decodeSmi elem)
                            if n = 0L then total <- total + 1L
                            else
                                if n < 0L then
                                    total <- total + 1L
                                    n <- 0L - n
                                while n > 0L do
                                    total <- total + 1L
                                    n <- n / 10L
                        elif elemTag = 5 then total <- total + 4L
                        elif elemTag = 4 then total <- total + 5L
                        elif elemTag = 0 && elem <> 0 then
                            let absElem = toAbsolute elem
                            let elemHeapTag = load8i absElem
                            if elemHeapTag = 1L then total <- total + Str.length absElem
                            elif elemHeapTag = 0L then
                                total <- total + callIndirect3 (load64i Js.QuoteLang.JsHeap.numFormatCellAddress) (Num.bits absElem) 0L 0L
                        li <- li + 1L
                    let strAddr = Str.create total
                    let a = Arr.open_ value
'''
rep(old,new)
# object growth (obj_set_prototype and the function-constructor variant): checked
rep('''                            let newAbs = allocPtr()
''','''                            let newAbs = allocBytes newObjSize
''',2)
# property-array growth
rep('''                        let newPropsAbs = allocPtr()
''','''                        let newPropsAbs = allocBytes newPropsBytes
''')
rep('''                            let newPropsAbs = allocPtr()
''','''                            let newPropsAbs = allocBytes newPropsBytes
''')
open(p,'w').write(s)

q='/home/dave/Dev/browser-suspend/compiler/QuoteLang/QuoteLang.fs'
t=open(q).read()
old='''/// Set allocation pointer, returns old value
let allocPtrSet (value: int64) : int64 = 0L
'''
assert t.count(old)==1
t=t.replace(old,old+'''
/// Allocate `bytes` (zero-filled, committed) and return the absolute address:
/// the checked allocation - collects when the nursery is full, and a block that
/// still does not fit throws RangeError (or ends the process). For a block of
/// unbounded size, which must not be written at allocPtr() unchecked.
let allocBytes (bytes: int64) : int64 = 0L
''')
open(q,'w').write(t)

c='/home/dave/Dev/browser-suspend/compiler/QuoteLang/Compile.fs'
u=open(c).read()
old='''    // heapBase() - get heap base register (R14)'''
assert u.count(old)==1
u=u.replace(old,'''    // allocBytes(n) - checked allocation of n bytes, returns the absolute address
    | Call(None, mi, [bytesExpr]) when mi.Name = "allocBytes" ->
        requireRawMemory mi.Name
        let (bytesImp, _, env') = compileExpr env bytesExpr
        (runtimeBuiltin "AllocBytes" [bytesImp], TInt64, env')

'''+old)
open(c,'w').write(u)
print("ok")
