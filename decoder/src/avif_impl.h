#ifndef AVIF_IMPL_H
#define AVIF_IMPL_H

#include <stddef.h>

int avif_decode(const unsigned char *data, size_t len, unsigned char **rgba, int *w, int *h);
void avif_free(unsigned char *rgba);

#endif
