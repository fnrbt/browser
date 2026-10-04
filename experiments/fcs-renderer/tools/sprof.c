// LD_PRELOAD sampling profiler: SIGPROF every 1 ms of process CPU time; records RIP and up to
// 3 return addresses up the RBP chain. Samples are written to $SPROF_OUT at exit.
#define _GNU_SOURCE
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/time.h>
#include <ucontext.h>
#include <unistd.h>
#include <fcntl.h>
#include <stdint.h>
#define MAXS 400000
#define DEPTH 5
#include <time.h>
static uint64_t (*samples)[DEPTH];
static volatile long nsamp;
static uint64_t lo_addr = 0, hi_addr = 0; // optional: only walk frames when rip in [lo,hi)
static void handler(int sig, siginfo_t *si, void *uc_) {
    ucontext_t *uc = (ucontext_t *)uc_;
    long i = __sync_fetch_and_add(&nsamp, 1);
    if (i >= MAXS) return;
    uint64_t rip = uc->uc_mcontext.gregs[REG_RIP];
    uint64_t rbp = uc->uc_mcontext.gregs[REG_RBP];
    uint64_t rsp = uc->uc_mcontext.gregs[REG_RSP];
    samples[i][0] = rip;
    for (int d = 1; d < DEPTH; d++) samples[i][d] = 0;
    struct timespec ts; clock_gettime(CLOCK_MONOTONIC, &ts);
    samples[i][4] = (uint64_t)ts.tv_sec * 1000000000ull + ts.tv_nsec;
    if (getenv("SPROF_NOWALK")) return;
    // walk only if rip is outside of mapped-file code? we cannot know cheaply; use sanity on rbp.
    for (int d = 1; d < 4; d++) {
        if (rbp < rsp || rbp > rsp + (1u << 20) || (rbp & 7)) break;
        uint64_t *f = (uint64_t *)rbp;
        samples[i][d] = f[1];
        uint64_t next = f[0];
        if (next <= rbp) break;
        rbp = next;
    }
}
static void dump(void) {
    struct itimerval z = {0};
    setitimer(ITIMER_PROF, &z, 0);
    const char *out = getenv("SPROF_OUT");
    if (!out || nsamp < 50) return;
    FILE *f = fopen(out, "w");
    if (!f) return;
    long n = nsamp < MAXS ? nsamp : MAXS;
    for (long i = 0; i < n; i++) {
        fprintf(f, "%lx %lx %lx %lx %lu\n", samples[i][0], samples[i][1], samples[i][2], samples[i][3], samples[i][4]);
    }
    fclose(f);
}
__attribute__((constructor)) static void init(void) {
    if (!getenv("SPROF_OUT")) return;
    samples = calloc(MAXS, sizeof(*samples));
    struct sigaction sa;
    memset(&sa, 0, sizeof sa);
    sa.sa_sigaction = handler;
    sa.sa_flags = SA_SIGINFO | SA_RESTART;
    sigaction(SIGPROF, &sa, 0);
    struct itimerval it = {{0, 1000}, {0, 1000}};
    setitimer(ITIMER_PROF, &it, 0);
    atexit(dump);
}
