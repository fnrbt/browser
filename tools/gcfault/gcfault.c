// SIGSEGV reporter for the GC trap mode (JS_GC_POISON=2, see CLAUDE.md).
//
// With JS_GC_POISON=2 the collector makes the evacuated semispace inaccessible, so
// the first read or write through a pointer the collector did not update faults at
// the instruction that holds it. This handler prints where: the faulting address,
// the instruction pointer, the registers and the return addresses up the frame
// chain, then hands the signal to the handler that was installed before (the .NET
// runtime's), which ends the process as it would have without us.
// tools/gc-fault-symbolize.sh maps the addresses to JIT symbols (JS_PERFMAP=1).
//
// Build: gcc -O1 -shared -fPIC -o libgcfault.so gcfault.c   (tools/gc-trap.sh does it)
#define _GNU_SOURCE
#include <signal.h>
#include <stdlib.h>
#include <stdint.h>
#include <string.h>
#include <unistd.h>
#include <ucontext.h>
#include <sys/mman.h>

static struct sigaction previous;
static volatile int reported;
static uint64_t heap_lo, heap_hi, ctx_addr, gc_count_addr;

static void put(const char *s) { ssize_t r = write(2, s, strlen(s)); (void)r; }
static void hex(const char *label, uint64_t v) {
    char buf[64]; int n = 0;
    while (label[n]) { buf[n] = label[n]; n++; }
    buf[n++] = '0'; buf[n++] = 'x';
    for (int i = 60; i >= 0; i -= 4) buf[n++] = "0123456789abcdef"[(v >> i) & 15];
    buf[n++] = ' ';
    ssize_t r = write(2, buf, n); (void)r;
}
// Readable without faulting? (msync on the page: ENOMEM when unmapped.)
static int readable(uint64_t a) {
    uint64_t page = a & ~0xfffULL;
    if (page == 0) return 0;
    return msync((void *)page, 4096, MS_ASYNC) == 0;
}

static int getenv_args;
static int retcode_frame;
static void on_segv(int sig, siginfo_t *info, void *uctx) {
    ucontext_t *uc = (ucontext_t *)uctx;
    greg_t *g = uc->uc_mcontext.gregs;
    uint64_t addr = (uint64_t)info->si_addr;
    // The .NET runtime turns a fault in managed code into NullReferenceException;
    // only a fault inside the JS heap range (or the first one of any kind once,
    // for a crash that is not a stale pointer) is ours to report.
    int in_heap = heap_hi != 0 && addr >= heap_lo && addr < heap_hi;
    if (in_heap || !reported) {
        reported = 1;
        put(in_heap ? "[gcfault] STALE HEAP ACCESS " : "[gcfault] fault ");
        hex("addr=", addr); hex("rip=", g[REG_RIP]); hex("rsp=", g[REG_RSP]); hex("rbp=", g[REG_RBP]);
        put("\n[gcfault] regs ");
        hex("rax=", g[REG_RAX]); hex("rbx=", g[REG_RBX]); hex("rcx=", g[REG_RCX]); hex("rdx=", g[REG_RDX]);
        hex("rsi=", g[REG_RSI]); hex("rdi=", g[REG_RDI]); hex("r8=", g[REG_R8]); hex("r9=", g[REG_R9]);
        hex("r10=", g[REG_R10]); hex("r11=", g[REG_R11]); hex("r12=", g[REG_R12]); hex("r13=", g[REG_R13]);
        hex("r14=", g[REG_R14]); hex("r15=", g[REG_R15]);
        if (ctx_addr && readable(ctx_addr)) {
            uint64_t *c = (uint64_t *)ctx_addr;
            put("\n[gcfault] ctx ");
            hex("allocPtr=", c[0]); hex("allocEnd=", c[1]); hex("heapBase=", c[6]);
            hex("youngFrom=", c[8]); hex("youngTo=", c[9]); hex("youngSize=", c[10]);
            hex("handlerChain=", c[14]); hex("rootFrames=", c[49]);
            if (gc_count_addr) hex("collections=", *(uint64_t *)gc_count_addr);
        }
        put("\n[gcfault] frames ");
        uint64_t rbp = g[REG_RBP], rsp = g[REG_RSP];
        // The word at rsp is a return address when the fault is in a leaf prologue.
        if (readable(rsp)) hex("[rsp]=", *(uint64_t *)rsp);
        for (int i = 0; i < 24; i++) {
            if (rbp < rsp || (rbp & 7) || !readable(rbp) || !readable(rbp + 8)) break;
            hex("ret=", *(uint64_t *)(rbp + 8));
            // The first stack-passed arguments of that frame (builtins take theirs there).
            if (getenv_args && readable(rbp + 16) && readable(rbp + 40)) {
                put("args{"); for (int k = 2; k < 6; k++) hex("", ((uint64_t *)rbp)[k]); put("} ");
            }
            uint64_t next = *(uint64_t *)rbp;
            if (next <= rbp) break;
            rbp = next;
        }
        put("\n");
        // GCFAULT_RETCODE=<n>: also the code before the return address of frame n
        // (the caller of a faulting builtin: JIT code that has no symbol).
        if (retcode_frame > 0) {
            uint64_t fp = g[REG_RBP];
            for (int i = 1; i < retcode_frame && readable(fp); i++) fp = *(uint64_t *)fp;
            if (readable(fp) && readable(fp + 8)) {
                uint64_t ret = *(uint64_t *)(fp + 8);
                uint64_t from = ret - 1536, to = ret + 64;
                if (readable(from) && readable(to)) {
                    put("[gcfault] retcode "); hex("ret=", ret); hex("base=", from); put("hex=");
                    char out[2 * 1600 + 2]; int n = 0;
                    for (uint64_t a = from; a < to; a++) {
                        unsigned char b = *(unsigned char *)a;
                        out[n++] = "0123456789abcdef"[b >> 4]; out[n++] = "0123456789abcdef"[b & 15];
                    }
                    out[n++] = '\n';
                    ssize_t r = write(2, out, n); (void)r;
                }
            }
        }
        // The code leading up to the fault (for tools/gc-fault-symbolize.py, which
        // disassembles from the start of the enclosing function).
        uint64_t rip = g[REG_RIP];
        uint64_t from = rip > 2048 ? rip - 2048 : 0, to = rip + 32;
        if (readable(from) && readable(to)) {
            put("[gcfault] code "); hex("base=", from); put("hex=");
            char out[2 * 2080 + 2]; int n = 0;
            for (uint64_t a = from; a < to; a++) {
                unsigned char b = *(unsigned char *)a;
                out[n++] = "0123456789abcdef"[b >> 4]; out[n++] = "0123456789abcdef"[b & 15];
            }
            out[n++] = '\n';
            ssize_t r = write(2, out, n); (void)r;
        }
    }
    if (previous.sa_flags & SA_SIGINFO) {
        if (previous.sa_sigaction) { previous.sa_sigaction(sig, info, uctx); return; }
    } else if (previous.sa_handler != SIG_DFL && previous.sa_handler != SIG_IGN) {
        previous.sa_handler(sig); return;
    }
    signal(sig, SIG_DFL);
}

// Called once by the engine (Js.Runtime.Heap) when JS_GC_FAULT_LIB names this library.
int gcfault_install(uint64_t lo, uint64_t hi, uint64_t ctx, uint64_t gc_count) {
    getenv_args = getenv("GCFAULT_ARGS") != 0;
    retcode_frame = getenv("GCFAULT_RETCODE") ? atoi(getenv("GCFAULT_RETCODE")) : 0;
    ctx_addr = ctx; gc_count_addr = gc_count;
    static char altstack[1 << 16];
    stack_t ss = { .ss_sp = altstack, .ss_size = sizeof altstack, .ss_flags = 0 };
    heap_lo = lo; heap_hi = hi;
    struct sigaction sa;
    memset(&sa, 0, sizeof sa);
    sa.sa_sigaction = on_segv;
    sa.sa_flags = SA_SIGINFO | SA_ONSTACK | SA_NODEFER;
    sigemptyset(&sa.sa_mask);
    (void)ss; // the runtime's own alternate stack stays in place
    return sigaction(SIGSEGV, &sa, &previous);
}
