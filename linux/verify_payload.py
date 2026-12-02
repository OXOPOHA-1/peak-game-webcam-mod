"""`PEAK-Webcam-Setup-Linux-*.run --check`: verifies the extracted payload without installing anything."""
from pathlib import Path

import install_backend as backend

manifest = backend.verify_package(Path(__file__).resolve().parent)
print("PASS: Linux installer payload %s · %s (protocol %s); all file hashes match" % (manifest["version"], manifest["build"], manifest["protocol"]))
