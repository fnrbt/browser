#ifndef VID_PROTOCOL_H
#define VID_PROTOCOL_H

#include <stdint.h>

/*
 * Binary protocol for browser <-> video decoder.
 * Decoder is a dumb codec wrapper. All logic lives in F#.
 *
 * Request/response model (synchronous from decoder's perspective):
 * F# sends a command, decoder processes it, sends a response.
 */

/* Command ops (F# -> decoder), 16 bytes */
#define VID_OP_OPEN_FILE   1  /* Open local file: path follows header */
#define VID_OP_OPEN_STREAM 2  /* Open stream: data fd arrives via SCM_RIGHTS */
#define VID_OP_DECODE      3  /* Decode next frame into specified slot */
#define VID_OP_CLOSE       4  /* Close current source, free codec state */
#define VID_OP_DECODE_RAW  5  /* Decode raw frame: param=data_len, slot=target, reserved2=codec_id (264=H.264, 86=VP8). Frame data follows header (after path if path_len>0, but set path_len=0). */

/* Response types (decoder -> F#), 16 bytes */
#define VID_RESP_METADATA  1  /* Source opened: width/height/duration available */
#define VID_RESP_FRAME     2  /* Frame decoded into requested slot */
#define VID_RESP_EOF       3  /* No more frames */
#define VID_RESP_ERROR     4  /* Error occurred */
#define VID_RESP_WAIT      5  /* Live stream needs more bytes before it can progress */

/* Command header: 16 bytes, followed by path_len bytes for OPEN_FILE */
typedef struct __attribute__((packed)) {
    uint8_t  op;         /* VID_OP_* */
    uint8_t  slot;       /* target slot for DECODE */
    uint16_t reserved;
    uint32_t param;      /* reserved */
    uint32_t path_len;   /* byte count of path (OPEN_FILE only) */
    uint32_t reserved2;
} vid_cmd_t;

/* Response header: 16 bytes, followed by err_len bytes for ERROR */
typedef struct __attribute__((packed)) {
    uint8_t  resp;       /* VID_RESP_* */
    uint8_t  slot;       /* which slot was written (FRAME) */
    uint16_t width;
    uint16_t height;
    uint16_t err_len;    /* error message length (ERROR only) */
    int64_t  pts_us;     /* PTS in microseconds (FRAME, METADATA=duration) */
} vid_resp_t;

/* Per-slot header in frame pool memfd (16 bytes) */
typedef struct __attribute__((packed)) {
    uint16_t width;
    uint16_t height;
    uint32_t reserved;
    int64_t  pts_us;
} vid_slot_header_t;

/* Data buffer header (in data memfd for streaming, 16 bytes at offset 0) */
typedef struct __attribute__((packed)) {
    uint64_t write_offset;  /* bytes written so far (atomic, set by F#) */
    uint8_t  flags;         /* bit 0: done, bit 1: error */
    uint8_t  _pad[7];
} vid_data_header_t;

#define VID_DATA_FLAG_DONE   0x01
#define VID_DATA_FLAG_ERROR  0x02

#define VID_NUM_SLOTS     4
#define VID_SLOT_SIZE     (8 * 1024 * 1024)
#define VID_PIXEL_OFFSET  16
#define VID_DATA_OFFSET   16

_Static_assert(sizeof(vid_cmd_t) == 16, "vid_cmd_t must be 16 bytes");
_Static_assert(sizeof(vid_resp_t) == 16, "vid_resp_t must be 16 bytes");
_Static_assert(sizeof(vid_slot_header_t) == 16, "vid_slot_header_t must be 16 bytes");
_Static_assert(sizeof(vid_data_header_t) == 16, "vid_data_header_t must be 16 bytes");

#endif
