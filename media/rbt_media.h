#ifndef RBT_MEDIA_H
#define RBT_MEDIA_H

#include <stddef.h>
#include <stdint.h>

/* One decoder per process. Little endian, one outstanding request. The host
 * owns the header and output until it signals the worker, then waits for an
 * acknowledgement before reading either. Keep the input bytes in place from
 * OPEN through RESET. IMAGE and OPEN replace any previous session. */
#define RBT_MEDIA_MAGIC 0x314d4252u
#define RBT_MEDIA_OUTPUT_OFFSET 4096u
#define RBT_MEDIA_OUTPUT_SIZE (64u * 1024 * 1024)
#define RBT_MEDIA_INPUT_OFFSET (RBT_MEDIA_OUTPUT_OFFSET + RBT_MEDIA_OUTPUT_SIZE)
#define RBT_MEDIA_INPUT_MAX (256u * 1024 * 1024)

enum rbt_media_op {
    RBT_IMAGE = 1, RBT_OPEN, RBT_NEXT, RBT_SEEK, RBT_RESET
};
enum rbt_media_tracks { RBT_VIDEO = 1, RBT_AUDIO = 2 };
enum rbt_media_flags {
    RBT_DIRECT = 4, RBT_MORE_INPUT = 8, RBT_PREMULTIPLY = 16
};
enum rbt_media_status {
    RBT_OK = 0, RBT_BGRA = 1, RBT_PCM = 2, RBT_EOF = 3,
    RBT_NEED_INPUT = 4,
    RBT_BAD_REQUEST = -1, RBT_BAD_MEDIA = -2, RBT_LIMIT = -3,
    RBT_BAD_STATE = -4, RBT_SEEK_FAILED = -5
};

struct rbt_media_header {
    uint32_t magic, op, input_bytes, flags; /* requested tracks, 0 = both */
    int64_t seek_us;                       /* absolute position for SEEK */
    uint32_t reserved[2];

    int32_t status;
    uint32_t output_bytes; /* packed BGRA (straight unless PREMULTIPLY) or stereo S16LE 48000 Hz */
    uint32_t width, height, tracks, sample_frames;
    int64_t pts_us, duration_us;           /* duration is -1 if unknown */
    uint32_t fps_num, fps_den, source_width, source_height;
};
_Static_assert(sizeof(struct rbt_media_header) == 88,
               "media header layout");

/* OPEN and SEEK return OK; pull one frame or sample block per NEXT until EOF.
 * IMAGE returns a single BGRA result without needing NEXT or RESET. */
void rbt_media_step(void *mapping, size_t size);

/* For append-only streaming set MORE_INPUT at OPEN. When AVIO runs out it
 * publishes NEED_INPUT and calls exchange to acknowledge the current request
 * and wait for the next signal (0 = success). Keep the same op, append bytes,
 * update input_bytes and clear MORE_INPUT at final input. RESET can cancel
 * instead. Streaming sources are non-seekable. DIRECT enforces the browser's
 * short movie limits and scales video to fit 1920 pixels/edge and 2073600 px. */
void rbt_media_step_stream(void *mapping, size_t size, int (*exchange)(void));

#endif
