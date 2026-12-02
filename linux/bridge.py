"""Authenticated loopback-only native media service for PEAK under Proton.

Only four fixed media operations are reconstructed from the plugin arguments.
No shell commands, arbitrary ffmpeg options, files or network inputs are exposed.
"""
import argparse
import ctypes
import hashlib
import hmac
import json
import logging
import logging.handlers
import os
from pathlib import Path
import re
import secrets
import shlex
import shutil
import signal
import socket
import socketserver
import stat
import struct
import subprocess
import sys
import threading
import time
import uuid

MAX_PACKET = 65536
MAX_JSON = 16384
MAX_JOBS = 36
LOG = logging.getLogger("peak-webcam")


def exact(connection, count):
    parts = bytearray()
    while len(parts) < count:
        chunk = connection.recv(count - len(parts))
        if not chunk:
            raise EOFError("connection closed")
        parts.extend(chunk)
    return bytes(parts)


def read_json(connection):
    size = struct.unpack("<I", exact(connection, 4))[0]
    if size < 2 or size > MAX_JSON:
        raise ValueError("invalid request length")
    result = json.loads(exact(connection, size).decode("utf-8"))
    if not isinstance(result, dict):
        raise ValueError("request must be an object")
    return result


def write_json(connection, value):
    data = json.dumps(value, ensure_ascii=True, separators=(",", ":")).encode()
    if len(data) > MAX_JSON:
        raise ValueError("response too large")
    connection.sendall(struct.pack("<I", len(data)) + data)


def option(tokens, name, default=None):
    indices = [i for i, token in enumerate(tokens) if token == name]
    if not indices:
        return default
    if len(indices) != 1 or indices[0] + 1 >= len(tokens):
        raise ValueError("ambiguous option: " + name)
    return tokens[indices[0] + 1]


def number(value, low, high):
    if not isinstance(value, str) or not re.fullmatch(r"[0-9]{1,5}", value):
        raise ValueError("invalid numeric parameter")
    value = int(value)
    if not low <= value <= high:
        raise ValueError("media parameter outside limits")
    return value


def dimensions(value, maximum=480):
    match = re.fullmatch(r"([0-9]+)x([0-9]+)", value or "")
    if not match:
        raise ValueError("invalid dimensions")
    width, height = (number(x, 64, maximum) for x in match.groups())
    if width % 2 or height % 2:
        raise ValueError("odd video dimensions")
    return width, height


def camera_device(value):
    if not value.startswith("video="):
        raise ValueError("invalid camera source")
    path = value[6:]
    if not (re.fullmatch(r"/dev/video[0-9]+", path) or path.startswith("/dev/v4l/by-id/")):
        raise ValueError("only V4L2 camera paths are allowed")
    real = os.path.realpath(path)
    if not re.fullmatch(r"/dev/video[0-9]+", real):
        raise ValueError("camera path escaped /dev/video*")
    info = os.stat(real)
    if not stat.S_ISCHR(info.st_mode):
        raise ValueError("camera is not a character device")
    return real


# Drop-only decimation the plugin prepends to the capture filter. Only the step
# varies; it is re-validated and re-formatted, never passed through.
SELECT = (r"select='isnan\(prev_selected_t\)\+gte\(t-prev_selected_t\\,([0-9]\.[0-9]{1,4})\)"
          r"\+lt\(t\\,prev_selected_t\)',")


def decimation(step_text):
    if step_text is None:
        return ""
    step = float(step_text)
    if not 0.03 <= step <= 0.95:
        raise ValueError("decimation step outside limits")
    step_text = ("%.4f" % step).rstrip("0").rstrip(".")
    return "select='isnan(prev_selected_t)+gte(t-prev_selected_t\\,%s)+lt(t\\,prev_selected_t)'," % step_text


def make_plan(arguments, validate_device=camera_device):
    if not isinstance(arguments, str) or len(arguments) > 12000 or "\0" in arguments:
        raise ValueError("invalid media arguments")
    tokens = shlex.split(arguments)
    if tokens == ["-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy"]:
        return "catalog", []
    if not tokens or tokens[-1] != "pipe:1":
        raise ValueError("media output must be a pipe")
    first_format = tokens[tokens.index("-f") + 1] if "-f" in tokens else ""
    source = option(tokens, "-i")
    base = ["-hide_banner", "-loglevel", "error", "-nostdin"]
    if first_format in ("dshow", "lavfi"):
        pattern = "(?:" + SELECT + r")?crop=min\(iw\\,ih\):min\(iw\\,ih\),scale=([0-9]+):([0-9]+):flags=bilinear(,hflip)?(,vflip)?"
        match = re.fullmatch(pattern, option(tokens, "-vf") or "")
        if not match:
            raise ValueError("unsupported camera transform")
        select = decimation(match[1])
        width, height = dimensions(match[2] + "x" + match[3])
        if width != height:
            raise ValueError("camera output must be square")
        if first_format == "lavfi":
            synthetic = re.fullmatch(r"testsrc2=size=([0-9]+)x([0-9]+):rate=([0-9]+)", source or "")
            if not synthetic:
                raise ValueError("only the bounded diagnostic source is allowed")
            number(synthetic[1], 64, 1920)
            number(synthetic[2], 64, 1080)
            number(synthetic[3], 1, 60)
            input_args = ["-re", "-f", "lavfi", "-i", source]
        else:
            path = validate_device(source or "")
            input_args = ["-f", "video4linux2", "-thread_queue_size", "4"]
            mode = option(tokens, "-video_size")
            if mode:
                cw, ch = dimensions(mode, 1920)
                if ch > 1080:
                    raise ValueError("capture height limit")
                fps = number(option(tokens, "-framerate"), 1, 30)
                input_args += ["-video_size", "%dx%d" % (cw, ch), "-framerate", str(fps)]
            input_args += ["-i", path]
        filters = select + "crop=min(iw\\,ih):min(iw\\,ih),scale=%d:%d:flags=bilinear" % (width, height)
        filters += (",hflip" if match[4] else "") + (",vflip" if match[5] else "")
        return "capture", base + ["-filter_threads", "1"] + input_args + [
            "-an", "-vf", filters, "-threads", "1", "-vsync", "0", "-pix_fmt", "rgba",
            "-flush_packets", "1", "-f", "rawvideo", "pipe:1"]
    if first_format == "rawvideo" and source == "pipe:0" and option(tokens, "-c:v") == "libx264":
        width, height = dimensions(option(tokens, "-video_size"))
        fps = number(option(tokens, "-framerate"), 1, 30)
        rate_text = option(tokens, "-b:v") or ""
        if not rate_text.endswith("k"):
            raise ValueError("invalid bitrate")
        bitrate = number(rate_text[:-1], 32, 600)
        return "encode", base + ["-f", "rawvideo", "-pixel_format", "rgba", "-video_size", "%dx%d" % (width, height),
            "-framerate", str(fps), "-i", "pipe:0", "-an", "-c:v", "libx264", "-preset", "veryfast", "-tune", "zerolatency",
            "-threads", "1", "-profile:v", "baseline", "-pix_fmt", "yuv420p", "-b:v", str(bitrate)+"k",
            "-maxrate", str(bitrate)+"k", "-bufsize", str(bitrate)+"k", "-g", str(fps), "-keyint_min", str(fps),
            "-sc_threshold", "0", "-bf", "0", "-x264-params", "aud=1:repeat-headers=1:rc-lookahead=0",
            "-flush_packets", "1", "-f", "h264", "pipe:1"]
    if first_format == "h264" and source == "pipe:0":
        # 0.5.0 decoders flip in ffmpeg so frames arrive bottom-up (Unity texture order).
        match = re.fullmatch(r"scale=([0-9]+):([0-9]+)(,vflip)?", option(tokens, "-vf") or "")
        if not match:
            raise ValueError("invalid decoder dimensions")
        width, height = dimensions(match[1]+"x"+match[2])
        flip = ",vflip" if match[3] else ""
        fps = number(option(tokens, "-r"), 1, 30)
        return "decode", base + ["-threads", "1", "-flags", "low_delay", "-probesize", "32", "-analyzeduration", "1",
            "-max_pixels", "262144", "-f", "h264", "-r", str(fps), "-i", "pipe:0", "-an", "-vf", "scale=%d:%d%s" % (width, height, flip),
            "-filter_threads", "1", "-threads", "1", "-vsync", "0", "-pix_fmt", "rgba", "-flush_packets", "1", "-f", "rawvideo", "pipe:1"]
    raise ValueError("unsupported media operation")


def devices(sysfs=Path("/sys/class/video4linux"), dev=Path("/dev")):
    found = []
    if not sysfs.is_dir():
        return found
    aliases = {}
    by_id = dev / "v4l/by-id"
    if by_id.is_dir():
        for entry in sorted(by_id.iterdir()):
            aliases.setdefault(os.path.realpath(str(entry)), str(entry))
    for entry in sorted(sysfs.iterdir()):
        if len(found) >= 64:
            break
        if not re.fullmatch(r"video[0-9]+", entry.name):
            continue
        path = dev / entry.name
        if not path.exists():
            continue
        try:
            name = (entry / "name").read_text().strip()
        except OSError:
            name = entry.name
        name = name.replace('"', "'").replace("\n", " ").replace("\r", " ")[:160]
        found.append((name + " (" + entry.name + ")", aliases.get(os.path.realpath(str(path)), str(path))))
    return found


def catalog_text():
    return "".join('[linux] "%s" (video)\n[linux] Alternative name "%s"\n' % row for row in devices()).encode("utf-8")


class Job:
    def __init__(self, owner, kind, args):
        self.id = uuid.uuid4().hex
        self.owner = owner
        self.kind = kind
        self.process = None
        self.finished = threading.Event()
        self.finished_at = 0.0
        self.closing = False
        self.quarantined = False
        self.lock = threading.Lock()
        if kind != "catalog":
            command = [owner.ffmpeg] + args
            options = dict(stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=0)
            if sys.platform == "linux":
                command = [sys.executable, str(Path(__file__).with_name("ffmpeg_child.py"))] + command
                options["start_new_session"] = True
            else:
                options["creationflags"] = getattr(subprocess, "CREATE_NO_WINDOW", 0) | getattr(subprocess, "BELOW_NORMAL_PRIORITY_CLASS", 0)
            self.process = subprocess.Popen(command, **options)

    @property
    def pid(self):
        return self.process.pid if self.process else 0

    def stop(self):
        with self.lock:
            self.closing = True
            if self.process is None:
                self.finished.set()
                self.finished_at = self.finished_at or time.monotonic()
                return True
            if self.process.poll() is None:
                try:
                    if sys.platform == "linux":
                        os.killpg(self.process.pid, signal.SIGKILL)
                    else:
                        self.process.kill()
                    self.process.wait(timeout=3)
                except (ProcessLookupError, subprocess.TimeoutExpired, OSError):
                    pass
            reaped = self.process.poll() is not None
            self.quarantined = not reaped
            if reaped:
                self.finished.set()
                self.finished_at = self.finished_at or time.monotonic()
            return reaped


class MediaServer(socketserver.ThreadingMixIn, socketserver.TCPServer):
    allow_reuse_address = False
    daemon_threads = True

    def __init__(self, ffmpeg, token=None):
        self.ffmpeg = str(Path(ffmpeg).resolve())
        self.token = token or secrets.token_hex(32)
        self.jobs = {}
        self.jobs_lock = threading.Lock()
        self.handlers = threading.BoundedSemaphore(64)
        super().__init__(("127.0.0.1", 0), Handler)

    def process_request(self, request, address):
        if not self.handlers.acquire(blocking=False):
            request.close()
            return
        try:
            super().process_request(request, address)
        except Exception:
            self.handlers.release()
            raise

    def process_request_thread(self, request, address):
        try:
            super().process_request_thread(request, address)
        finally:
            self.handlers.release()

    def create_job(self, arguments):
        kind, args = make_plan(arguments)
        with self.jobs_lock:
            for key in list(self.jobs):
                job = self.jobs[key]
                if job.finished_at and time.monotonic() - job.finished_at > 30:
                    del self.jobs[key]
            completed = sorted((j for j in self.jobs.values() if j.finished_at), key=lambda j: j.finished_at)
            while len(self.jobs) >= 128 and completed:
                del self.jobs[completed.pop(0).id]
            if sum(not j.finished.is_set() for j in self.jobs.values()) >= MAX_JOBS:
                raise ValueError("Linux media process limit reached")
            if any(j.quarantined and not j.finished.is_set() for j in self.jobs.values()):
                raise ValueError("A previous native media process is still stopping")
            job = Job(self, kind, args)
            self.jobs[job.id] = job
        return job

    def stop_job(self, identifier):
        with self.jobs_lock:
            job = self.jobs.get(identifier)
        return job.stop() if job else True

    def stop_all(self):
        with self.jobs_lock:
            jobs = list(self.jobs.values())
        for job in jobs:
            job.stop()

    def descriptor(self):
        return {"protocol": 1, "port": self.server_address[1], "token": self.token, "service": "PEAK Webcam Linux 0.6.0"}


class Handler(socketserver.BaseRequestHandler):
    def handle(self):
        connection = self.request
        connection.settimeout(5)
        job = None
        send_lock = threading.Lock()
        streaming = False
        try:
            message = read_json(connection)
            supplied = message.get("token", "")
            if message.get("protocol") != 1 or not isinstance(supplied, str) or not hmac.compare_digest(supplied, self.server.token):
                write_json(connection, {"ok": False, "error": "Authentication failed"})
                return
            command = message.get("command")
            if command == "ping":
                write_json(connection, {"ok": True, "protocol": 1})
                return
            if command == "stop":
                identifier = message.get("job", "")
                if not isinstance(identifier, str) or not re.fullmatch(r"[0-9a-f]{32}", identifier):
                    raise ValueError("invalid job identifier")
                write_json(connection, {"ok": True, "reaped": self.server.stop_job(identifier)})
                return
            if command != "start":
                raise ValueError("unsupported bridge command")
            job = self.server.create_job(message.get("args"))
            write_json(connection, {"ok": True, "job": job.id, "pid": job.pid})
            streaming = True
            connection.settimeout(None)

            def send(kind, data):
                if len(data) > MAX_PACKET:
                    raise ValueError("media packet too large")
                with send_lock:
                    connection.sendall(bytes([kind]) + struct.pack("<I", len(data)) + data)

            if job.kind == "catalog":
                text = catalog_text()
                for offset in range(0, len(text), MAX_PACKET):
                    send(2, text[offset:offset+MAX_PACKET])
                send(3, struct.pack("<i", 0))
                return

            def pump(pipe, kind):
                try:
                    while True:
                        data = pipe.read(MAX_PACKET if kind == 1 else 4096)
                        if not data:
                            break
                        send(kind, data)
                except (OSError, ValueError):
                    job.stop()

            out = threading.Thread(target=pump, args=(job.process.stdout, 1), daemon=True)
            err = threading.Thread(target=pump, args=(job.process.stderr, 2), daemon=True)
            out.start()
            err.start()

            def finish():
                code = job.process.wait()
                out.join(3)
                err.join(3)
                try:
                    send(3, struct.pack("<i", code))
                    connection.shutdown(socket.SHUT_RDWR)
                except OSError:
                    pass
                job.finished.set()
                job.finished_at = time.monotonic()

            threading.Thread(target=finish, daemon=True).start()
            while True:
                header = exact(connection, 5)
                kind, size = header[0], struct.unpack("<I", header[1:])[0]
                if size > MAX_PACKET:
                    raise ValueError("input packet too large")
                data = exact(connection, size)
                if kind == 10 and size:
                    offset = 0
                    while offset < len(data):
                        written = job.process.stdin.write(data[offset:])
                        if not written:
                            raise OSError("native media input closed")
                        offset += written
                    job.process.stdin.flush()
                elif kind == 11 and not size:
                    job.process.stdin.close()
                else:
                    raise ValueError("unsupported input packet")
        except (EOFError, OSError) as error:
            if not streaming:
                try:
                    write_json(connection, {"ok": False, "error": str(error)})
                except OSError:
                    pass
        except (ValueError, KeyError, json.JSONDecodeError) as error:
            if not streaming:
                try:
                    write_json(connection, {"ok": False, "error": str(error)})
                except OSError:
                    pass
        finally:
            if job is not None:
                if not job.stop():
                    LOG.error("Native process did not exit after cancellation, pid=%s", job.pid)
                if job.process:
                    for pipe in (job.process.stdin, job.process.stdout, job.process.stderr):
                        try:
                            pipe.close()
                        except (OSError, ValueError):
                            pass


def private_json(path, value):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_name(path.name + ".tmp-" + secrets.token_hex(4))
    fd = os.open(str(temp), os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as output:
        json.dump(value, output)
        output.flush()
        os.fsync(output.fileno())
    os.replace(str(temp), str(path))
    if sys.platform == "linux" and path.stat().st_mode & 0o077:
        path.unlink()
        raise PermissionError("The media descriptor requires a filesystem supporting private Unix permissions")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--registry", type=Path)
    parser.add_argument("--session", type=Path)
    parser.add_argument("--ffmpeg")
    parser.add_argument("--test-windows", action="store_true")
    args = parser.parse_args()
    if sys.platform != "linux" and not args.test_windows:
        parser.error("This service is for native Linux. Proton loads only the plugin DLL.")
    if not args.ffmpeg and args.registry and args.registry.is_file():
        args.ffmpeg = json.loads(args.registry.read_text()).get("ffmpeg")
    args.ffmpeg = args.ffmpeg or shutil.which("ffmpeg")
    if not args.ffmpeg or not Path(args.ffmpeg).is_file():
        parser.error("Native ffmpeg is missing. Install the Ubuntu ffmpeg package.")
    if args.registry is None and args.session is None:
        parser.error("A registry or test session file is required")
    lock_file = None
    if sys.platform == "linux":
        import fcntl
        state = Path(os.environ.get("XDG_STATE_HOME", str(Path.home()/".local/state"))) / "peak-webcam-linux"
        state.mkdir(parents=True, exist_ok=True)
        lock_file = (state/"bridge.lock").open("w")
        try:
            fcntl.flock(lock_file, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            return 0
        handler = logging.handlers.RotatingFileHandler(str(state/"bridge.log"), maxBytes=2*1024*1024, backupCount=2)
        LOG.addHandler(handler)
        LOG.setLevel(logging.INFO)
    with MediaServer(args.ffmpeg) as server:
        paths = set()
        stopping = threading.Event()

        def publish():
            while not stopping.is_set():
                current = []
                if args.session:
                    current.append(args.session)
                if args.registry and args.registry.is_file():
                    try:
                        registry = json.loads(args.registry.read_text(encoding="utf-8"))
                        for folder in registry.get("games", [])[:16]:
                            plugin = Path(folder)/"BepInEx/plugins/PeakWebcam"
                            if plugin.is_dir():
                                current.append(plugin/"linux-bridge.session.json")
                    except (OSError, ValueError):
                        LOG.exception("Could not read game registry")
                for path in current:
                    if path not in paths or not path.is_file():
                        try:
                            private_json(path, server.descriptor())
                            paths.add(path)
                        except OSError:
                            LOG.exception("Could not publish media endpoint")
                stopping.wait(2)

        def stop(*_):
            stopping.set()
            threading.Thread(target=server.shutdown, daemon=True).start()

        signal.signal(signal.SIGINT, stop)
        signal.signal(signal.SIGTERM, stop)
        publisher = threading.Thread(target=publish, daemon=True)
        publisher.start()
        try:
            server.serve_forever(poll_interval=0.2)
        finally:
            stopping.set()
            server.stop_all()
            publisher.join(3)
            for path in paths:
                try:
                    if json.loads(path.read_text()).get("token") == server.token:
                        path.unlink()
                except (OSError, ValueError):
                    pass
    if lock_file:
        lock_file.close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
