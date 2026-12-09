// A sampling profiler for JIT code without perf_event (perf_event_paranoid=4 on this machine).
// LD_PRELOAD=libgcsample.so: SIGPROF every GCSAMPLE_US microseconds of process CPU time records the
// interrupted instruction pointer; at exit the histogram goes to $GCSAMPLE_OUT.rips ("rip count") and the
// pages around the hottest instruction pointers to $GCSAMPLE_OUT.mem ("addr hex..." per 4 KiB page), so
// tools/gcsample/report.py can name the function (JS_PERFMAP=1) and annotate its disassembly.
// GCSAMPLE_STACKS=1 also walks the saved-rbp chain (JIT frames are rbp-linked) up to STACK_DEPTH
// return addresses per sample, read with process_vm_readv so a bad link cannot fault, and writes
// them to <out>.stacks ("rip ret1 ret2 ..." per sample) for inclusive costs (stacks.py).
// <out>.maps is /proc/self/maps at exit. GCSAMPLE_FLUSH_MS=n rewrites .rips and .maps every n ms (a killed process keeps its profile; .mem only at exit). GCSAMPLE_PID=1 appends the process id to the output prefix (child processes inherit LD_PRELOAD).
// Build: gcc -O1 -shared -fPIC -o libgcsample.so gcsample.c -ldl -lpthread
#define _GNU_SOURCE
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <stdint.h>
#include <string.h>
#include <sys/time.h>
#include <ucontext.h>
#include <fcntl.h>
#include <unistd.h>
#include <pthread.h>
#include <sys/uio.h>

#define MAXS 4000000
static uint64_t *samples; static volatile uint64_t nsamples;
// GCSAMPLE_WINDOW set: samples are recorded only while gcsample_window(1) is in effect (a program
// that knows its phases opens and closes the window; app/src/EngineAttribution.fs does it by mark id).
static volatile int window_open = 1;
void gcsample_window(int open) { window_open = open; }
#define STACK_DEPTH 24
#define MAXSTK 400000
static uint64_t *stacks; static volatile uint64_t nstacks; static pid_t self_pid;
static int read_word(uint64_t addr, uint64_t *out) {
    struct iovec local = { out, 8 }, remote = { (void *)addr, 8 };
    return process_vm_readv(self_pid, &local, 1, &remote, 1, 0) == 8;
}
static void on_prof(int sig, siginfo_t *info, void *uctx) {
    (void)sig; (void)info;
    if (!window_open) return;
    ucontext_t *uc = (ucontext_t *)uctx;
    uint64_t n = nsamples;
    if (n < MAXS) { samples[n] = (uint64_t)uc->uc_mcontext.gregs[REG_RIP]; nsamples = n + 1; }
    if (stacks) {
        uint64_t k = nstacks;
        if (k < MAXSTK) {
            uint64_t *row = stacks + k * (STACK_DEPTH + 1);
            uint64_t rsp = (uint64_t)uc->uc_mcontext.gregs[REG_RSP];
            uint64_t rbp = (uint64_t)uc->uc_mcontext.gregs[REG_RBP];
            int depth = 0;
            row[1] = (uint64_t)uc->uc_mcontext.gregs[REG_RIP]; depth = 1;
            while (depth < STACK_DEPTH && rbp > rsp && rbp - rsp < (1ULL << 30) && (rbp & 7) == 0) {
                uint64_t next, ret;
                if (!read_word(rbp, &next) || !read_word(rbp + 8, &ret)) break;
                if (ret < 4096) break;
                row[1 + depth++] = ret;
                if (next <= rbp) break;
                rbp = next;
            }
            row[0] = (uint64_t)depth;
            nstacks = k + 1;
        }
    }
}
static void dump(int final);
static void *flusher(void *arg);
static int cmp(const void *a, const void *b) { uint64_t x = *(const uint64_t *)a, y = *(const uint64_t *)b; return x < y ? -1 : x > y; }
__attribute__((constructor)) static void start(void) {
    const char *us = getenv("GCSAMPLE_US"); if (!getenv("GCSAMPLE_OUT")) return;
    samples = malloc(sizeof(uint64_t) * MAXS);
    self_pid = getpid();
    if (getenv("GCSAMPLE_STACKS")) stacks = calloc((size_t)MAXSTK * (STACK_DEPTH + 1), sizeof(uint64_t));
    if (getenv("GCSAMPLE_WINDOW")) window_open = 0;
    struct sigaction sa; memset(&sa, 0, sizeof sa);
    sa.sa_sigaction = on_prof; sa.sa_flags = SA_SIGINFO | SA_RESTART; sigemptyset(&sa.sa_mask);
    sigaction(SIGPROF, &sa, NULL);
    struct itimerval it; long u = us ? atol(us) : 500;
    it.it_interval.tv_sec = 0; it.it_interval.tv_usec = u; it.it_value = it.it_interval;
    setitimer(ITIMER_PROF, &it, NULL);
    const char *flush = getenv("GCSAMPLE_FLUSH_MS");
    if (flush) {
        // the flusher's own CPU time is sampled too; it is outside JIT code and reported apart
        pthread_t t; pthread_create(&t, NULL, flusher, (void *)atol(flush)); pthread_detach(t);
    }
}
// GCSAMPLE_FLUSH_MS=n: rewrite the profile every n ms from a thread, for a process that is killed
// (SIGKILL) and never runs its destructor, such as the browser's document worker.
static void *flusher(void *arg) {
    long ms = (long)arg;
    for (;;) { usleep(ms * 1000); dump(0); }
    return NULL;
}
__attribute__((destructor)) static void finish(void) { dump(1); }
static void dump(int final) {
    const char *out = getenv("GCSAMPLE_OUT"); if (!out || !samples) return;
    // GCSAMPLE_PID=1: one profile per process (<out>.<pid>.rips), for runs that start child processes.
    static char outPid[1000];
    if (getenv("GCSAMPLE_PID")) { snprintf(outPid, sizeof outPid, "%s.%d", out, (int)getpid()); out = outPid; }
    if (final) { struct itimerval off; memset(&off, 0, sizeof off); setitimer(ITIMER_PROF, &off, NULL); }
    // A copy: the signal handler keeps appending while a flush sorts.
    uint64_t n = nsamples;
    uint64_t *copy = malloc(sizeof(uint64_t) * (n ? n : 1)); if (!copy) return;
    memcpy(copy, samples, sizeof(uint64_t) * n);
    qsort(copy, n, sizeof(uint64_t), cmp);
    uint64_t *samples = copy;
    char path[1024]; snprintf(path, sizeof path, "%s.rips", out);
    FILE *f = fopen(path, "w"); if (!f) { free(copy); return; }
    uint64_t *pages = malloc(sizeof(uint64_t) * 4096); size_t np = 0;
    for (uint64_t i = 0; i < n;) {
        uint64_t j = i; while (j < n && samples[j] == samples[i]) j++;
        fprintf(f, "%llx %llu\n", (unsigned long long)samples[i], (unsigned long long)(j - i));
        uint64_t pg = samples[i] & ~0xfffULL; int seen = 0;
        for (size_t k = 0; k < np; k++) if (pages[k] == pg) { seen = 1; break; }
        if (!seen && np < 4000) pages[np++] = pg;
        i = j;
    }
    fclose(f);
    if (stacks) {
        snprintf(path, sizeof path, "%s.stacks", out);
        FILE *sf = fopen(path, "w");
        if (sf) {
            uint64_t m = nstacks;
            for (uint64_t k = 0; k < m; k++) {
                uint64_t *row = stacks + k * (STACK_DEPTH + 1);
                for (uint64_t d = 0; d < row[0]; d++) fprintf(sf, d ? " %llx" : "%llx", (unsigned long long)row[1 + d]);
                fputc('\n', sf);
            }
            fclose(sf);
        }
    }
    // the mappings (<out>.maps), to place samples outside JIT code in a library; written before the
    // slow page dump, which a process killed at exit does not finish
    snprintf(path, sizeof path, "%s.maps", out);
    FILE *src = fopen("/proc/self/maps", "r"), *dst = fopen(path, "w");
    if (src && dst) { char line[4096]; while (fgets(line, sizeof line, src)) fputs(line, dst); }
    if (src) fclose(src);
    if (dst) fclose(dst);
    // a periodic flush stops here: the page dump is large; the final one writes it
    if (!final) { free(copy); free(pages); return; }
    snprintf(path, sizeof path, "%s.mem", out);
    f = fopen(path, "w"); if (!f) { free(copy); free(pages); return; }
    // every sampled page and the 15 before and after it (functions are tens of KB), where readable
    // (pread on /proc/self/mem fails with EIO on a page that is not mapped, where a plain read would fault)
    int mem = open("/proc/self/mem", O_RDONLY); static unsigned char buf[4096];
    for (size_t k = 0; k < np; k++) for (int d = -15; d <= 15; d++) {
        uint64_t a = pages[k] + (int64_t)d * 4096;
        if (mem < 0 || pread(mem, buf, 4096, (off_t)a) != 4096) continue;
        fprintf(f, "%llx ", (unsigned long long)a);
        for (int b = 0; b < 4096; b++) fprintf(f, "%02x", buf[b]);
        fputc('\n', f);
    }
    fclose(f);
    free(copy); free(pages);
    fprintf(stderr, "[gcsample] %llu samples to %s.rips / .mem\n", (unsigned long long)n, out);
}
