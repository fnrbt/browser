// Linux x86-64. Capture only the document worker, at 2 ms of process CPU.
// Each row: CLOCK_MONOTONIC ns, RIP, then up to 48 caller PCs (zero-padded).
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/syscall.h>
#include <sys/time.h>
#include <sys/uio.h>
#include <time.h>
#include <ucontext.h>
#include <unistd.h>

static int out;
static pid_t pid;

static void sample(int sig, siginfo_t *info, void *raw) {
    int saved = errno;
    const ucontext_t *ctx = raw;
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    uint64_t row[50] = {t.tv_sec * UINT64_C(1000000000) + t.tv_nsec, ctx->uc_mcontext.gregs[REG_RIP]};
    uintptr_t fp = ctx->uc_mcontext.gregs[REG_RBP], sp = ctx->uc_mcontext.gregs[REG_RSP];
    for (int i = 2; i < 50 && fp >= sp && fp - sp < 2097152 && !(fp & 7); ++i) {
        uintptr_t frame[2];
        struct iovec local = {frame, sizeof frame}, remote = {(void *)fp, sizeof frame};
        if (syscall(SYS_process_vm_readv, pid, &local, 1, &remote, 1, 0) != sizeof frame) break;
        row[i] = frame[1] ? frame[1] - 1 : 0;
        if (frame[0] <= fp) break;
        fp = frame[0];
    }
    if (write(out, row, sizeof row) != sizeof row) _exit(1);
    errno = saved;
}

__attribute__((constructor)) static void start(void) {
    const char *dir = getenv("TEXT_SAMPLE_DIR");
    if (!dir) return;
    int cmd = open("/proc/self/cmdline", O_RDONLY | O_CLOEXEC);
    if (cmd < 0) return;
    char args[4096];
    ssize_t n = read(cmd, args, sizeof args);
    close(cmd);
    const char worker[] = "\0--engine-document-worker";
    if (n <= 0 || !memmem(args, n, worker, sizeof worker)) return;
    char path[4096];
    pid = getpid();
    if (snprintf(path, sizeof path, "%s/%d.samples", dir, pid) >= sizeof path) _exit(1);
    out = open(path, O_CREAT | O_EXCL | O_WRONLY | O_APPEND | O_CLOEXEC, 0600);
    if (out < 0) _exit(1);
    struct sigaction sa = {.sa_sigaction = sample, .sa_flags = SA_SIGINFO | SA_RESTART};
    sigemptyset(&sa.sa_mask);
    struct itimerval interval = {{0, 2000}, {0, 2000}};
    if (sigaction(SIGPROF, &sa, NULL) || setitimer(ITIMER_PROF, &interval, NULL)) _exit(1);
}
