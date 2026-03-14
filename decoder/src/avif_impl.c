#include <avif/avif.h>
#include <stdlib.h>
#include <string.h>

int avif_decode(const unsigned char *data, size_t len, unsigned char **rgba, int *w, int *h) {
    avifImage *image = avifImageCreateEmpty();
    if (!image) return -1;

    avifDecoder *decoder = avifDecoderCreate();
    if (!decoder) {
        avifImageDestroy(image);
        return -1;
    }

    avifResult result = avifDecoderSetIOMemory(decoder, data, len);
    if (result != AVIF_RESULT_OK) {
        avifDecoderDestroy(decoder);
        avifImageDestroy(image);
        return -1;
    }

    result = avifDecoderParse(decoder);
    if (result != AVIF_RESULT_OK) {
        avifDecoderDestroy(decoder);
        avifImageDestroy(image);
        return -1;
    }

    result = avifDecoderNextImage(decoder);
    if (result != AVIF_RESULT_OK) {
        avifDecoderDestroy(decoder);
        avifImageDestroy(image);
        return -1;
    }

    avifRGBImage rgb;
    memset(&rgb, 0, sizeof(rgb));
    avifRGBImageSetDefaults(&rgb, decoder->image);
    rgb.depth = 8;
    rgb.format = AVIF_RGB_FORMAT_RGBA;
    avifRGBImageAllocatePixels(&rgb);

    result = avifImageYUVToRGB(decoder->image, &rgb);
    if (result != AVIF_RESULT_OK) {
        avifRGBImageFreePixels(&rgb);
        avifDecoderDestroy(decoder);
        avifImageDestroy(image);
        return -1;
    }

    *w = (int)rgb.width;
    *h = (int)rgb.height;
    size_t pixel_bytes = (size_t)rgb.width * (size_t)rgb.height * 4;
    *rgba = (unsigned char *)malloc(pixel_bytes);
    if (!*rgba) {
        avifRGBImageFreePixels(&rgb);
        avifDecoderDestroy(decoder);
        avifImageDestroy(image);
        return -1;
    }
    memcpy(*rgba, rgb.pixels, pixel_bytes);

    avifRGBImageFreePixels(&rgb);
    avifDecoderDestroy(decoder);
    avifImageDestroy(image);
    return 0;
}

void avif_free(unsigned char *rgba) {
    free(rgba);
}
