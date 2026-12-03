"""Private entry from heavy.sh. The launcher PID execs into the actual job.
Its watchdog stays in the same private process group, so it can kill surviving
members even after the leader has exited, without ever targeting a reused PGID.
"""
import os
import resource
import select
import signal
import sys


owner, seconds = map(int, sys.argv[1:3])
try:
    owner_fd = os.pidfd_open(owner)
except ProcessLookupError:
    sys.exit(125)
# Verify *after* pinning identity; an already-reparented job must not start.
if os.getppid() != owner:
    sys.exit(125)
leader_fd = os.pidfd_open(os.getpid())
if os.getpgrp() != os.getpid():
    os.setpgid(0, 0)
if os.fork() == 0:
    try:
        # No reply pipe, admission lease, or other launcher FD remains open in
        # the watchdog. Both pidfds are non-inheritable in the exec branch.
        end = resource.getrlimit(resource.RLIMIT_NOFILE)[0]
        lo, hi = sorted((owner_fd, leader_fd))
        os.closerange(0, lo)
        os.closerange(lo + 1, hi)
        os.closerange(hi + 1, end)
        poll = select.poll()
        poll.register(owner_fd, select.POLLIN)
        poll.register(leader_fd, select.POLLIN)
        poll.poll(seconds * 1000)
    finally:
        # Death, deadline, and watcher setup failure are all terminal.
        os.killpg(0, signal.SIGKILL)
    os._exit(125)
os.execvp(sys.argv[3], sys.argv[3:])
