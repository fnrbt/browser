#define _GNU_SOURCE
#include "rbt_media.h"

#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/resource.h>
#include <sys/stat.h>
#include <unistd.h>

/* Native callers inherit descriptor 3. Process.Start cannot remap a descriptor
 * at spawn; borrow its sealed memfd without clearing CLOEXEC in the browser.
 * No path, URL or media data is accepted on the command line or pipes. */
static int mail_fd(int argc, char **argv)
{
    if (argc == 1) return 3;
    if (argc != 3 || strcmp(argv[1], "--parent-fd")) return -1;
    char *end;
    long n = strtol(argv[2], &end, 10);
    if (*end || n < 3 || n > INT_MAX) return -1;
    char path[64];
    snprintf(path, sizeof(path), "/proc/%ld/fd/%ld", (long)getppid(), n);
    return open(path, O_RDWR | O_CLOEXEC | O_NONBLOCK);
}

static int cap(int resource, rlim_t maximum)
{
    struct rlimit lim;
    if (getrlimit(resource, &lim)) return -1;
    if (lim.rlim_cur > maximum) lim.rlim_cur = maximum;
    lim.rlim_max = lim.rlim_cur;
    return setrlimit(resource, &lim);
}

static uint8_t signal_byte;

static int receive(void)
{
    ssize_t n;
    do n = read(STDIN_FILENO, &signal_byte, 1); while (n < 0 && errno == EINTR);
    return n == 1 ? 0 : -1;
}

static int acknowledge(void)
{
    ssize_t n;
    do n = write(STDOUT_FILENO, &signal_byte, 1); while (n < 0 && errno == EINTR);
    return n == 1 ? 0 : -1;
}

static int exchange(void)
{
    return acknowledge() || receive();
}

int main(int argc, char **argv)
{
    int fd = mail_fd(argc, argv);
    struct stat st;
    if (fd < 0 || fstat(fd, &st) || !S_ISREG(st.st_mode) ||
        st.st_size < RBT_MEDIA_INPUT_OFFSET ||
        st.st_size > RBT_MEDIA_INPUT_OFFSET + RBT_MEDIA_INPUT_MAX) return 2;
    int seals = fcntl(fd, F_GET_SEALS);
    if (seals < 0 || !(seals & F_SEAL_SHRINK)) return 2;
    if (cap(RLIMIT_AS, 1536u * 1024 * 1024) || cap(RLIMIT_CPU, 45) ||
        cap(RLIMIT_NOFILE, 64) || cap(RLIMIT_CORE, 0)) return 2;
    size_t size = (size_t)st.st_size;
    struct rbt_media_header *h = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    close(fd);
    if (h == MAP_FAILED) return 2;
    if (size > RBT_MEDIA_INPUT_OFFSET &&
        mprotect((uint8_t *)h + RBT_MEDIA_INPUT_OFFSET, size - RBT_MEDIA_INPUT_OFFSET, PROT_READ)) return 2;
    while (!receive()) {
        if (h->op == RBT_OPEN && (h->flags & RBT_DIRECT) &&
            cap(RLIMIT_AS, 768u * 1024 * 1024)) return 2;
        rbt_media_step_stream(h, size, exchange);
        if (acknowledge()) break;
    }
    munmap(h, size);
    return 0;
}
