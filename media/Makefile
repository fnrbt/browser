CC ?= cc
CFLAGS ?= -O2 -Wall -Wextra
AV_LIBS := libavformat libavcodec libswscale libswresample libavutil
AV_CFLAGS ?= $(shell pkg-config --cflags $(AV_LIBS) 2>/dev/null)
AV_LDLIBS ?= $(shell pkg-config --libs $(AV_LIBS) 2>/dev/null || echo -lavformat -lavcodec -lswscale -lswresample -lavutil)

rbt-media: linux.c rbt_media.c rbt_media.h
	$(CC) -std=c11 $(CPPFLAGS) $(AV_CFLAGS) $(CFLAGS) $(LDFLAGS) -o $@ linux.c rbt_media.c $(AV_LDLIBS) -lm $(LDLIBS)

.PHONY: available bootstrap test clean
bootstrap:
	MAKE='$(MAKE)' AV_LIBS='$(AV_LIBS)' ./bootstrap.sh
available:
	@printf '%s\n' $(foreach lib,$(AV_LIBS),'#include <$(lib)/$(patsubst lib%,%,$(lib)).h>') 'int main(void) { return 0; }' | $(CC) -std=c11 $(CPPFLAGS) $(AV_CFLAGS) $(LDFLAGS) -x c - -o /dev/null $(AV_LDLIBS) -lm $(LDLIBS)

test: rbt-media
	python3 test_media.py ./rbt-media

clean:
	$(RM) rbt-media
