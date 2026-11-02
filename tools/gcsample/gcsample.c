// A sampling profiler for JIT code without perf_event (perf_event_paranoid=4 on this machine).
// LD_PRELOAD=libgcsample.so: SIGPROF every GCSAMPLE_US microseconds of process CPU time records the
// interrupted instruction pointer; at exit the histogram goes to $GCSAMPLE_OUT.rips ("rip count") and the
// pages around the hottest instruction pointers to $GCSAMPLE_OUT.mem ("addr hex..." per 4 KiB page), so
// tools/gcsample/report.py can name the function (JS_PERFMAP=1) and annotate its disassembly.
// Build: gcc -O1 -shared -fPIC -o libgcsample.so gcsample.c -ldl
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

#define MAXS 4000000
static uint64_t *samples; static volatile uint64_t nsamples;
static void on_prof(int sig, siginfo_t *info, void *uctx) {
    (void)sig; (void)info;
    ucontext_t *uc = (ucontext_t *)uctx;
    uint64_t n = nsamples;
    if (n < MAXS) { samples[n] = (uint64_t)uc->uc_mcontext.gregs[REG_RIP]; nsamples = n + 1; }
}
static int cmp(const void *a, const void *b) { uint64_t x = *(const uint64_t *)a, y = *(const uint64_t *)b; return x < y ? -1 : x > y; }
__attribute__((constructor)) static void start(void) {
    const char *us = getenv("GCSAMPLE_US"); if (!getenv("GCSAMPLE_OUT")) return;
    samples = malloc(sizeof(uint64_t) * MAXS);
    struct sigaction sa; memset(&sa, 0, sizeof sa);
    sa.sa_sigaction = on_prof; sa.sa_flags = SA_SIGINFO | SA_RESTART; sigemptyset(&sa.sa_mask);
    sigaction(SIGPROF, &sa, NULL);
    struct itimerval it; long u = us ? atol(us) : 500;
    it.it_interval.tv_sec = 0; it.it_interval.tv_usec = u; it.it_value = it.it_interval;
    setitimer(ITIMER_PROF, &it, NULL);
}
__attribute__((destructor)) static void finish(void) {
    const char *out = getenv("GCSAMPLE_OUT"); if (!out || !samples) return;
    struct itimerval off; memset(&off, 0, sizeof off); setitimer(ITIMER_PROF, &off, NULL);
    uint64_t n = nsamples; qsort(samples, n, sizeof(uint64_t), cmp);
    char path[1024]; snprintf(path, sizeof path, "%s.rips", out);
    FILE *f = fopen(path, "w"); if (!f) return;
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
    snprintf(path, sizeof path, "%s.mem", out);
    f = fopen(path, "w"); if (!f) return;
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
    fprintf(stderr, "[gcsample] %llu samples to %s.rips / .mem\n", (unsigned long long)n, out);
}
