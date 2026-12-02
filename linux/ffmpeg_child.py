"""Linux child entrypoint: bind ffmpeg lifetime to its creating bridge thread."""
import ctypes
import os
import signal
import sys

# Same intent as the Windows job's BELOW_NORMAL priority class: under CPU contention
# the game (running under Proton) wins over webcam encode/decode.
NICENESS = 5

if __name__ == "__main__":
    if sys.platform != "linux" or len(sys.argv) < 2:
        raise SystemExit(2)
    parent = os.getppid()
    libc = ctypes.CDLL(None, use_errno=True)
    if libc.prctl(1, signal.SIGKILL, 0, 0, 0) != 0:  # PR_SET_PDEATHSIG
        raise OSError(ctypes.get_errno(), "Could not bind ffmpeg lifetime")
    if os.getppid() != parent:
        raise SystemExit(3)
    try:
        os.nice(NICENESS)
    except OSError:
        pass
    os.execv(sys.argv[1], sys.argv[1:])
