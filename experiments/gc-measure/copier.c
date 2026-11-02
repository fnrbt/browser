// Reference copier for docs/GC-RENDERING-MEASUREMENT.md: a plain Cheney copy of an object
// mix like the VM's (header + 32-bit slots, a root mask, strings), compiled with -O2. It is
// what a hand-tuned copier could reach on this machine, not a collector of this project.
//   gcc -O2 -o copier copier.c && ./copier <live-MB> <repeats>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <time.h>
typedef uint32_t u32;
#define TAG_AGG 10
#define TAG_STR 1
#define TAG_FWD 7
static uint8_t *from, *to; static size_t space;
static inline u32 hdr(u32 tag, u32 n) { return tag | 0x4200u | (n << 16); }
static inline size_t objsize(uint8_t *p) {
  u32 h = *(u32 *)p;
  if ((h & 255) == TAG_STR) return (4 + (size_t)(h >> 8) * 2 + 7) & ~(size_t)7;
  return (4 + (size_t)(h >> 16) * 4 + 7) & ~(size_t)7;
}
static size_t freep;
static inline void forward(u32 *slot) {
  u32 v = *slot;
  if (v == 0 || (v & 7)) return;
  uint8_t *p = from + v;
  u32 h = *(u32 *)p;
  if ((h & 255) == TAG_FWD) { *slot = ((u32 *)p)[1]; return; }
  size_t n = objsize(p);
  memcpy(to + freep, p, n);
  *(u32 *)p = TAG_FWD; ((u32 *)p)[1] = (u32)freep;
  *slot = (u32)freep; freep += n;
}
static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1e3 + t.tv_nsec / 1e6; }
int main(int argc, char **argv) {
  size_t live = (size_t)atol(argv[1]) * 1048576; int reps = atoi(argv[2]);
  space = live * 2 + (1 << 20);
  from = mmap(0, space, 3, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
  to = mmap(0, space, 3, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
  // Linked records of 6 to 40 slots (mask: every other one a reference) and strings, shuffled
  // links so the copy is not sequential by accident: each record points at earlier objects.
  size_t at = 8; u32 prev = 0; u32 seed = 12345; size_t objs = 0;
  while (at < live) {
    seed = seed * 1103515245u + 12345u;
    if ((seed >> 16) % 4 == 0) {
      u32 chars = 8 + (seed >> 20) % 60;
      *(u32 *)(from + at) = TAG_STR | (chars << 8);
      size_t n = (4 + chars * 2 + 7) & ~(size_t)7;
      memset(from + at + 4, 'x', n - 4); at += n;
    } else {
      u32 slots = 3 + (seed >> 22) % 12;
      *(u32 *)(from + at) = hdr(TAG_AGG, slots + 1);
      ((u32 *)(from + at))[1] = 0x55555555u;
      for (u32 i = 0; i < slots; i++) {
        u32 r = 0;
        if (i % 2 == 0 && at > 64) { seed = seed * 1103515245u + 12345u; r = i == 0 ? prev : 0; }
        ((u32 *)(from + at))[2 + i] = r;
      }
      prev = (u32)at;
      at += (8 + slots * 4 + 7) & ~(size_t)7;
    }
    objs++;
  }
  // Records linked only by `prev` would leave the strings dead: every object is a root here.
  u32 *roots = malloc(objs * 4); size_t ri = 0;
  for (size_t p = 8; p < at; p += objsize(from + p)) roots[ri++] = (u32)p;
  // Random root order, so reference chasing touches memory as a real object graph does.
  for (size_t i = ri - 1; i > 0; i--) { seed = seed * 1103515245u + 12345u; size_t j = ((uint64_t)seed * 65536 + (seed >> 8)) % (i + 1); u32 t = roots[i]; roots[i] = roots[j]; roots[j] = t; }
  for (int rep = 0; rep < reps; rep++) {
    double t0 = now();
    freep = 8;
    for (size_t i = 0; i < ri; i++) forward(&roots[i]);
    for (size_t p = 8; p < freep;) {
      u32 h = *(u32 *)(to + p); size_t n = objsize(to + p);
      if ((h & 255) == TAG_AGG) {
        u32 fields = (h >> 16) - 1, mask = ((u32 *)(to + p))[1];
        for (u32 i = 0; i < fields && i < 32; i++) if (mask >> i & 1) forward(&((u32 *)(to + p))[2 + i]);
      }
      p += n;
    }
    double ms = now() - t0;
    printf("live=%zu objs=%zu ms=%.2f MBs=%.0f\n", freep, ri, ms, freep / 1048576.0 / ms * 1000);
    uint8_t *t = from; from = to; to = t;
  }
  return 0;
}
