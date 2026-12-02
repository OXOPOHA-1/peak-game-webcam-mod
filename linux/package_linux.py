"""Builds dist/PEAK-Webcam-Linux-<version>.tar.gz: the self-extracting PEAK-Webcam-Setup-Linux-<version>.run plus
README-LINUX.md. The only version source is <Version> in plugin/PeakWebcam.csproj; it is stamped into the staged
install_backend.py together with the protocol, so the installer and its manifest can never disagree."""
import argparse
import base64
import hashlib
import io
import json
from pathlib import Path
import re
import shutil
import sys
import tarfile
import xml.etree.ElementTree as ElementTree
import zipfile

ROOT = Path(__file__).resolve().parent.parent
HELPERS = ("bridge.py", "ffmpeg_child.py", "install_backend.py", "install_gui.py", "verify_payload.py", "VALIDATION.md")
MARKER = b"\n__PWC_PAYLOAD__\n"
HEADER = '''#!/bin/sh
set -eu
umask 077
python=${PWC_PYTHON:-python3}
if ! command -v "$python" >/dev/null 2>&1; then
  echo "Install python3, python3-tk and ffmpeg on Ubuntu, then run this installer again."
  exit 2
fi
work=$(mktemp -d "${TMPDIR:-/tmp}/peak-webcam-setup.XXXXXXXX")
trap 'rm -rf "$work"' EXIT HUP INT TERM
"$python" -B -c '
import base64,hashlib,io,pathlib,sys,zipfile
data=pathlib.Path(sys.argv[1]).read_bytes().split(b"\\n__PWC_PAYLOAD__\\n",1)[1]
blob=base64.b64decode(data,validate=False)
assert hashlib.sha256(blob).hexdigest()=="DIGEST", "Damaged installer"
root=pathlib.Path(sys.argv[2]).resolve()
with zipfile.ZipFile(io.BytesIO(blob)) as archive:
 for item in archive.infolist():
  name=pathlib.PurePosixPath(item.filename)
  assert not name.is_absolute() and ".." not in name.parts and item.file_size<4000000
 archive.extractall(root)
' "$0" "$work"
if [ "${1:-}" = "--check" ]; then
  "$python" -B "$work/verify_payload.py"
  exit $?
fi
"$python" -B "$work/install_gui.py"
exit $?
__PWC_PAYLOAD__
'''


def fail(message):
    raise SystemExit("package_linux: " + message)


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def project_version(root=ROOT):
    project = ElementTree.parse(str(root/"plugin/PeakWebcam.csproj"))
    versions = [node.text.strip() for node in project.iter("Version") if node.text and node.text.strip()]
    if len(versions) != 1 or not re.fullmatch(r"\d+\.\d+\.\d+", versions[0]):
        fail("plugin/PeakWebcam.csproj must contain exactly one <Version>x.y.z</Version>")
    return versions[0]


def release_input(name, root=ROOT):
    pins = json.loads((root/"tools/release-inputs.json").read_text(encoding="utf-8"))
    path = root/pins[name]["path"]
    if not path.is_file() or sha256(path.read_bytes()) != pins[name]["sha256"]:
        fail(str(path) + " is missing or differs from its pin in tools/release-inputs.json")
    return path


def stamp(text, name, value):
    pattern = re.compile(r"^%s = .*$" % name, re.M)
    if len(pattern.findall(text)) != 1:
        fail("install_backend.py must define %s exactly once" % name)
    return pattern.sub(lambda match: "%s = %s" % (name, value), text)


def plugin_bytes(path):
    data = Path(path).read_bytes()
    # A PEAK Webcam DLL is recognised by this byte string; other installers rely on it too.
    if not data.startswith(b"MZ") or b"black.peak.webcam" not in data:
        fail(str(path) + " is not a PEAK Webcam plugin DLL")
    return data


def build(version=None, protocol=3, dll=None, windows_dll=None, bepinex=None, out=None, work=None, force=False):
    version = version or project_version()
    if not re.fullmatch(r"\d+\.\d+\.\d+", version):
        fail("version must be x.y.z")
    source = ROOT/"linux"
    out = Path(out or ROOT/"dist")
    work = Path(work or ROOT/"build")
    archive_path = out/("PEAK-Webcam-Linux-%s.tar.gz" % version)
    if archive_path.exists() and not force:
        fail(str(archive_path) + " already exists; bump <Version> or pass --force for a local rebuild")
    plugin = plugin_bytes(dll or ROOT/"build/linux-plugin/PeakWebcam.dll")
    build_code = sha256(plugin)[:8]
    windows_code = sha256(plugin_bytes(windows_dll or ROOT/"build/plugin/PeakWebcam.dll"))[:8]
    bepinex = Path(bepinex) if bepinex else release_input("BepInExPack_PEAK.zip")

    stage = work/("linux-stage-" + version)
    if stage.exists():
        shutil.rmtree(stage)
    (stage/"payload").mkdir(parents=True)
    for name in HELPERS:
        shutil.copy2(source/name, stage/name)
    backend = (source/"install_backend.py").read_text(encoding="utf-8")
    backend = stamp(stamp(backend, "VERSION", json.dumps(version)), "PROTOCOL", str(int(protocol)))
    (stage/"install_backend.py").write_text(backend, encoding="utf-8", newline="\n")
    readme = (source/"README-LINUX.md").read_text(encoding="utf-8")
    readme = readme.replace("@VERSION@", version).replace("@BUILD@", build_code).replace("@WINDOWS_BUILD@", windows_code)
    left = re.search(r"@[A-Z_]+@", readme)
    if left:
        fail("README-LINUX.md has an unknown placeholder " + left.group(0))
    (stage/"README-LINUX.md").write_text(readme, encoding="utf-8", newline="\n")
    shutil.copy2(source/"default.cfg", stage/"payload/default.cfg")
    (stage/"payload/PeakWebcam.dll").write_bytes(plugin)
    shutil.copy2(bepinex, stage/"BepInExPack_PEAK.zip")
    files = [{"path": path.relative_to(stage).as_posix(), "sha256": sha256(path.read_bytes())}
             for path in sorted(stage.rglob("*")) if path.is_file()]
    manifest = {"version": version, "protocol": int(protocol), "build": build_code, "files": files}
    (stage/"linux-manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")

    data = io.BytesIO()
    with zipfile.ZipFile(data, "w", zipfile.ZIP_DEFLATED) as archive:
        for path in sorted(stage.rglob("*")):
            if path.is_file():
                archive.write(path, path.relative_to(stage).as_posix())
    blob = data.getvalue()
    run_path = work/("PEAK-Webcam-Setup-Linux-%s.run" % version)
    run_path.write_bytes(HEADER.replace("DIGEST", sha256(blob)).encode() + base64.encodebytes(blob))
    out.mkdir(parents=True, exist_ok=True)
    with tarfile.open(str(archive_path), "w:gz") as tar:
        info = tar.gettarinfo(str(run_path), run_path.name)
        info.mode = 0o755
        with run_path.open("rb") as stream:
            tar.addfile(info, stream)
        tar.add(str(stage/"README-LINUX.md"), arcname="README-LINUX.md")
    digest = sha256(archive_path.read_bytes())
    archive_path.with_name(archive_path.name + ".sha256").write_text(digest + "  " + archive_path.name + "\n", encoding="ascii")
    return {"version": version, "protocol": int(protocol), "build": build_code, "windowsBuild": windows_code,
            "archive": str(archive_path), "bytes": archive_path.stat().st_size, "sha256": digest,
            "run": str(run_path), "stage": str(stage)}


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", help="override the csproj version (tests only)")
    parser.add_argument("--protocol", type=int, default=3)
    parser.add_argument("--dll", help="Linux/Proton PeakWebcam.dll (default build/linux-plugin)")
    parser.add_argument("--windows-dll", help="Windows PeakWebcam.dll, read for its build code (default build/plugin)")
    parser.add_argument("--bepinex", help="BepInExPack_PEAK.zip (default: pinned package/BepInExPack_PEAK.zip)")
    parser.add_argument("--out", help="output folder (default dist)")
    parser.add_argument("--work", help="staging folder (default build)")
    parser.add_argument("--force", action="store_true", help="overwrite an existing archive of this version")
    args = parser.parse_args(argv)
    result = build(args.version, args.protocol, args.dll, args.windows_dll, args.bepinex, args.out, args.work, args.force)
    json.dump(result, sys.stdout, indent=2)
    print()


if __name__ == "__main__":
    main()
