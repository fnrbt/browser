# Architecture Rules

## COMPILE/RUNTIME SEPARATION — NAMES ARE OPAQUE

**ALL names are opaque to the compiler.** The compiler MUST NOT inspect, match, or branch on:

- Property names (e.g. "call", "apply", "bind", "toString")
- Variable names (e.g. "Object", "Array", "Math", "Promise")
- Method names
- Global names
- ANY string identifier to decide what code to emit

Names are meaningless to the compiler. The compiler emits generic IR for property access, function calls, and variable lookup. It does not know and must not care what any name resolves to at runtime.

### Wrong (DO NOT DO THIS)
- `| ECall(EProperty(obj, "call"), args) ->` — matching a property name
- `| ECall(EProperty(EVar "Object", "keys"), args) ->` — matching a global + property name
- `| EVar "Math" ->` — matching a variable name
- Any pattern that inspects a string to decide compilation behavior

### Right
- Implement behavior in runtime (builtins, prelude JS code calling `__` builtins)
- Let the existing generic method dispatch in the compiler handle it
- The compiler emits the same IR regardless of what the name is

### When adding new JS features
1. Define the behavior in runtime (builtins, prelude JS code calling `__` builtins)
2. The existing generic compiler codegen handles it automatically
3. NEVER add special-case pattern matches in the compiler for specific names

DO NOT KILL THE VM - always run everything IN THE BACKGROUND with TIME AND MEMORY LIMITS. YOU KEEP KILLING THE VM

## NO ABI

We do NOT follow any ABI (SysV, Windows, etc.). We have our own calling convention inside JIT code. The ONLY boundary that matters is jumping into JIT from managed (.NET) code and returning back. At that boundary we must preserve whatever registers .NET expects to survive a function call — but that's just "don't clobber the caller's registers", not "follow an ABI". Inside JIT code, we use our own conventions. Never reference or reason about "the ABI" — just think about what the managed caller needs preserved.
