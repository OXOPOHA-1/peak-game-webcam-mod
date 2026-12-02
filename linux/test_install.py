"""Packages the Linux installer from fixtures, then installs, upgrades, rolls back and uninstalls it on inert game
folders. Set PWC_LINUX_ARCHIVE=<dist/PEAK-Webcam-Linux-x.y.z.tar.gz> to also verify a real release archive."""
import base64
import configparser
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tarfile
import tempfile
import unittest
import zipfile

import install_backend as source_backend
import package_linux

ROOT = Path(__file__).resolve().parent.parent


def load_backend(folder, name):
    spec = importlib.util.spec_from_file_location(name, str(Path(folder)/"install_backend.py"))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def run_payload(run_path):
    header, encoded = Path(run_path).read_bytes().split(package_linux.MARKER, 1)
    blob = base64.b64decode(encoded)
    return header, blob


def make_game(root, name="Steam Library/PEAK"):
    game = Path(root)/name
    (game/"PEAK_Data/Managed").mkdir(parents=True)
    (game/"PEAK.exe").write_text("inert fixture")
    (game/"PEAK_Data/Managed/Assembly-CSharp.dll").write_text("inert fixture")
    (game/"BepInEx/plugins/OtherMod").mkdir(parents=True)
    (game/"BepInEx/plugins/OtherMod/keep.txt").write_text("user mod")
    return game


def snapshot(root):
    return {str(p.relative_to(root)): p.read_bytes() for p in Path(root).rglob("*") if p.is_file() and "webcam-backups" not in p.parts}


class PackagedInstall(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        base = Path(cls.temp.name)
        cls.dll = base/"linux/PeakWebcam.dll"
        cls.windows_dll = base/"windows/PeakWebcam.dll"
        for path, tag in ((cls.dll, b"linux"), (cls.windows_dll, b"windows")):
            path.parent.mkdir()
            path.write_bytes(b"MZ fixture black.peak.webcam " + tag)
        cls.bepinex = base/"BepInExPack_PEAK.zip"
        with zipfile.ZipFile(cls.bepinex, "w") as archive:
            for name in ("BepInEx/core/BepInEx.dll", "winhttp.dll", "doorstop_config.ini"):
                archive.writestr("BepInExPack_PEAK/" + name, "fixture " + name)
        cls.result = package_linux.build(protocol=3, dll=cls.dll, windows_dll=cls.windows_dll, bepinex=cls.bepinex,
                                         out=base/"dist", work=base/"build")
        cls.stage = Path(cls.result["stage"])
        cls.backend = load_backend(cls.stage, "staged_backend")
        # The assertions below quote the Russian texts, whatever language this machine picks.
        cls.backend.set_language("ru")
        source_backend.set_language("ru")

    @classmethod
    def tearDownClass(cls):
        cls.temp.cleanup()

    def install(self, game, home, **options):
        return self.backend.install(self.stage, game, home=home, fixture=True, **options)

    def test_version_has_one_source(self):
        manifest = json.loads((self.stage/"linux-manifest.json").read_text(encoding="utf-8"))
        version = package_linux.project_version()
        self.assertEqual(manifest["version"], version)
        self.assertEqual(self.backend.VERSION, manifest["version"])
        self.assertEqual(self.backend.PROTOCOL, manifest["protocol"])
        self.assertEqual(manifest["protocol"], 3)
        self.assertEqual(manifest["build"], hashlib.sha256(self.dll.read_bytes()).hexdigest()[:8])
        self.assertEqual(self.backend.verify_package(self.stage)["build"], manifest["build"])
        self.assertEqual(source_backend.VERSION, "dev")
        with self.assertRaises(ValueError):
            source_backend.verify_package(self.stage)
        stamped = (self.stage/"install_backend.py").read_text(encoding="utf-8")
        self.assertEqual(stamped.count('VERSION = "%s"' % version), 1)

    def test_fresh_and_upgrade(self):
        with tempfile.TemporaryDirectory() as tmp:
            game = make_game(tmp)
            home = Path(tmp)/"home"
            result = self.install(game, home)
            for item in ("winhttp.dll", "doorstop_config.ini", "BepInEx/core/BepInEx.dll", "BepInEx/plugins/PeakWebcam/PeakWebcam.dll"):
                self.assertTrue((game/item).is_file(), item)
            self.assertTrue((home/".config/autostart/peak-webcam-media.desktop").is_file())
            self.assertEqual(result["build"], self.result["build"])
            config = game/"BepInEx/config/black.peak.webcam.cfg"
            self.assertEqual(config.read_bytes(), (ROOT/"package/default.cfg").read_bytes())
            config.write_text(config.read_text()+"\n# user settings\n")
            before = config.read_bytes()
            (game/"BepInEx/plugins/OldWebcam").mkdir()
            (game/"BepInEx/plugins/OldWebcam/PeakWebcam.dll").write_bytes(b"old duplicate")
            self.install(game, home)
            self.assertEqual(config.read_bytes(), before)
            self.assertFalse((game/"BepInEx/plugins/OldWebcam/PeakWebcam.dll").exists())
            registry = json.loads((home/".config/peak-webcam-linux/games.json").read_text())
            self.assertEqual(registry["games"], [str(game.resolve())])
            self.assertIn("winhttp=n,b", result["launch_options"])

    def test_rollback(self):
        with tempfile.TemporaryDirectory() as tmp:
            game = make_game(tmp)
            home = Path(tmp)/"home"
            self.install(game, home)
            plugin = game/"BepInEx/plugins/PeakWebcam/PeakWebcam.dll"
            plugin.write_bytes(b"old plugin fixture")
            before = snapshot(tmp)
            def fail(message):
                if message.endswith("ffmpeg_child.py"):
                    raise OSError("injected write failure")
            with self.assertRaises(OSError):
                self.install(game, home, progress=fail)
            self.assertEqual(snapshot(tmp), before)

    def test_uninstall_keeps_settings_loader_logs_and_other_mods(self):
        with tempfile.TemporaryDirectory() as tmp:
            game = make_game(tmp)
            other = make_game(tmp, "Other Library/PEAK")
            home = Path(tmp)/"home"
            self.install(game, home)
            self.install(other, home)
            logs = game/"BepInEx/plugins/PeakWebcam/logs/session-1.log"
            logs.parent.mkdir()
            logs.write_text("session")
            (game/"BepInEx/plugins/PeakWebcam/linux-bridge.session.json").write_text("{}")
            config = game/"BepInEx/config/black.peak.webcam.cfg"
            settings = config.read_bytes()
            result = self.backend.uninstall(game, home=home, fixture=True)
            self.assertFalse((game/"BepInEx/plugins/PeakWebcam/PeakWebcam.dll").exists())
            self.assertFalse((game/"BepInEx/plugins/PeakWebcam/linux-bridge.session.json").exists())
            self.assertEqual(config.read_bytes(), settings)
            self.assertTrue((game/"BepInEx/core/BepInEx.dll").is_file())
            self.assertEqual(logs.read_text(), "session")
            self.assertEqual((game/"BepInEx/plugins/OtherMod/keep.txt").read_text(), "user mod")
            self.assertTrue(any(Path(result["backup"]).iterdir()))
            registry = json.loads((home/".config/peak-webcam-linux/games.json").read_text())
            self.assertEqual(registry["games"], [str(other.resolve())])
            self.assertTrue((home/".local/share/peak-webcam-linux/bridge.py").is_file())
            self.backend.uninstall(other, home=home, fixture=True)
            for path in (".config/peak-webcam-linux/games.json", ".local/share/peak-webcam-linux/bridge.py",
                         ".config/autostart/peak-webcam-media.desktop", ".local/share/applications/peak-webcam-media.desktop"):
                self.assertFalse((home/path).exists(), path)
            before = snapshot(tmp)
            with self.assertRaises(ValueError):
                self.backend.uninstall(game, home=home, fixture=True)
            self.assertEqual(snapshot(tmp), before)

    def test_describe_names_installed_build_and_director(self):
        build = self.result["build"]
        with tempfile.TemporaryDirectory() as tmp:
            game = make_game(tmp)
            home = Path(tmp)/"home"
            self.assertEqual(self.backend.describe(Path(tmp)/"absent", build), ("", ""))
            line, warning = self.backend.describe(game, build)
            self.assertEqual(line, "Сейчас установлено: мода нет → Будет: %s · %s" % (self.backend.VERSION, build))
            self.assertEqual(warning, "")
            self.install(game, home)
            self.assertIn("(эта же сборка)", self.backend.describe(game, build)[0])
            (game/"BepInEx/plugins/PeakWebcam/PeakWebcam.dll").write_bytes(b"other build")
            (game/"PeakDirector").mkdir()
            line, warning = self.backend.describe(game, build)
            self.assertIn("(возможно, из PEAK Director)", line)
            self.assertEqual(warning, self.backend.director_warning())

    def test_english_messages_have_no_cyrillic(self):
        build = self.result["build"]
        environments = ({"PEAK_WEBCAM_LANG": "uk", "LANG": "ru_RU.UTF-8"}, {"LC_ALL": "ru_RU.UTF-8", "LANG": "uk_UA.UTF-8"},
                        {"LC_MESSAGES": "uk_UA.UTF-8", "LANG": "ru_RU.UTF-8"}, {"LANG": "de_DE.UTF-8"}, {})
        self.assertEqual([self.backend.detect_language(environ) for environ in environments], ["uk", "ru", "uk", "en", "en"])
        self.backend.set_language("en")
        try:
            with tempfile.TemporaryDirectory() as tmp:
                game = make_game(tmp)
                home = Path(tmp)/"home"
                (game/"PeakDirector").mkdir()
                messages = list(self.backend.describe(game, build))
                self.assertIn("no mod", messages[0])
                for call in (lambda: self.backend.target_game(Path(tmp)/"not-a-game"),
                             lambda: self.backend.uninstall(game, home=home, fixture=True)):
                    with self.assertRaises(ValueError) as raised:
                        call()
                    messages.append(str(raised.exception))
                self.install(game, home, progress=messages.append)
                messages.append(self.backend.describe(game, build)[0])
                self.assertIn("(same build)", messages[-1])
            for message in messages:
                self.assertTrue(message)
                self.assertIsNone(re.search("[\u0400-\u04ff]", message), message)
        finally:
            self.backend.set_language("ru")

    def test_invalid_target_and_paths(self):
        with tempfile.TemporaryDirectory() as tmp:
            with self.assertRaises(ValueError):
                self.backend.target_game(Path(tmp)/"not-a-game")
            for path in ("../outside", "/absolute", "A:/outside", "a/../../outside"):
                with self.assertRaises(ValueError):
                    self.backend.safe_under(tmp, path)

    def test_damaged_package_is_rejected_before_changes(self):
        with tempfile.TemporaryDirectory() as tmp:
            copy = Path(tmp)/"package"
            import shutil
            shutil.copytree(self.stage, copy)
            (copy/"payload/default.cfg").write_bytes(b"corrupt")
            game = make_game(tmp)
            before = snapshot(game)
            with self.assertRaises(ValueError):
                self.backend.install(copy, game, home=Path(tmp)/"home", fixture=True)
            self.assertEqual(snapshot(game), before)

    def test_archive_and_run_payload(self):
        archive = Path(self.result["archive"])
        self.assertEqual(archive.name, "PEAK-Webcam-Linux-%s.tar.gz" % package_linux.project_version())
        sidecar = archive.with_name(archive.name + ".sha256").read_text().split()
        self.assertEqual(sidecar, [hashlib.sha256(archive.read_bytes()).hexdigest(), archive.name])
        with tarfile.open(str(archive)) as tar:
            members = {member.name: member for member in tar.getmembers()}
            run_name = "PEAK-Webcam-Setup-Linux-%s.run" % self.backend.VERSION
            self.assertEqual(set(members), {run_name, "README-LINUX.md"})
            self.assertEqual(members[run_name].mode & 0o777, 0o755)
            readme = tar.extractfile("README-LINUX.md").read().decode("utf-8")
            run = tar.extractfile(run_name).read()
        for token in (self.backend.VERSION, self.result["build"], self.result["windowsBuild"]):
            self.assertIn(token, readme)
        self.assertNotRegex(readme, r"@[A-Z_]+@")
        header, encoded = run.split(package_linux.MARKER, 1)
        blob = base64.b64decode(encoded)
        self.assertIn(hashlib.sha256(blob).hexdigest().encode(), header)
        with zipfile.ZipFile(io.BytesIO(blob)) as payload:
            names = set(payload.namelist())
            self.assertTrue({"bridge.py", "ffmpeg_child.py", "install_gui.py", "install_backend.py", "verify_payload.py",
                             "BepInExPack_PEAK.zip", "payload/PeakWebcam.dll", "payload/default.cfg", "README-LINUX.md"}.issubset(names))
            manifest = json.loads(payload.read("linux-manifest.json"))
            for item in manifest["files"]:
                self.assertEqual(hashlib.sha256(payload.read(item["path"])).hexdigest(), item["sha256"])
            self.assertEqual(payload.read("payload/default.cfg"), (ROOT/"package/default.cfg").read_bytes())
            with tempfile.TemporaryDirectory() as tmp:
                payload.extractall(tmp)
                check = subprocess.run([sys.executable, "-B", str(Path(tmp)/"verify_payload.py")], capture_output=True, text=True, encoding="utf-8",
                                       env=dict(os.environ, PYTHONIOENCODING="utf-8"))
                self.assertEqual(check.returncode, 0, check.stderr)
                self.assertIn("PASS", check.stdout)

    def test_product_default_is_shared_and_director_compatible(self):
        windows = (ROOT/"package/default.cfg").read_bytes()
        self.assertEqual((ROOT/"linux/default.cfg").read_bytes(), windows)
        cfg = configparser.ConfigParser()
        cfg.optionxform = str
        cfg.read_string(windows.decode("utf-8-sig"))
        self.assertEqual(cfg.get("Internal", "Schema"), "7")
        self.assertFalse(cfg.getboolean("Webcam", "Enabled"))
        self.assertEqual(cfg.get("Webcam", "DeviceName"), "")
        self.assertEqual(cfg.get("Webcam", "FfmpegPath"), "")
        self.assertEqual((cfg.get("Video", "Preset"), cfg.get("Video", "Size"), cfg.get("Webcam", "SendFps"), cfg.get("Webcam", "BitrateKbps")),
                         ("Auto", "320", "15", "300"))

    def test_refuses_overwrite_and_foreign_dll(self):
        base = Path(self.temp.name)
        with self.assertRaises(SystemExit):
            package_linux.build(protocol=3, dll=self.dll, windows_dll=self.windows_dll, bepinex=self.bepinex, out=base/"dist", work=base/"build2")
        foreign = base/"foreign.dll"
        foreign.write_bytes(b"MZ some other plugin")
        with self.assertRaises(SystemExit):
            package_linux.build(protocol=3, dll=foreign, windows_dll=self.windows_dll, bepinex=self.bepinex, out=base/"dist3", work=base/"build3")

    def test_gui_builds(self):
        try:
            import tkinter as tk
            root = tk.Tk()
        except Exception as error:
            self.skipTest("no Tk display: %s" % error)
        sys.path.insert(0, str(self.stage))
        try:
            gui = importlib.util.module_from_spec(importlib.util.spec_from_file_location("staged_gui", str(self.stage/"install_gui.py")))
            gui.__spec__.loader.exec_module(gui)
            with tempfile.TemporaryDirectory() as tmp:
                game = make_game(tmp)
                window = gui.build_window(root, self.backend, self.result["build"])
                self.assertIn(self.backend.VERSION, root.title())
                window["path"].set(str(game))
                for _ in range(100):
                    window["pump"]()
                    root.update()
                    if window["state"].get():
                        break
                    import time
                    time.sleep(0.02)
                self.assertIn("мода нет", window["state"].get())
                self.assertEqual(str(window["find_button"].cget("text")), "Найти игру")
                self.assertEqual(str(window["uninstall_button"].cget("text")), "Удалить мод")
        finally:
            sys.path.remove(str(self.stage))
            root.destroy()


@unittest.skipUnless(os.environ.get("PWC_LINUX_ARCHIVE"), "set PWC_LINUX_ARCHIVE to verify a real release archive")
class ReleaseArchive(unittest.TestCase):
    def test_release_archive_installs(self):
        archive = Path(os.environ["PWC_LINUX_ARCHIVE"])
        version = package_linux.project_version()
        self.assertEqual(archive.name, "PEAK-Webcam-Linux-%s.tar.gz" % version)
        with tarfile.open(str(archive)) as tar:
            run = tar.extractfile("PEAK-Webcam-Setup-Linux-%s.run" % version).read()
        header, encoded = run.split(package_linux.MARKER, 1)
        blob = base64.b64decode(encoded)
        self.assertIn(hashlib.sha256(blob).hexdigest().encode(), header)
        with tempfile.TemporaryDirectory() as tmp:
            package = Path(tmp)/"package"
            with zipfile.ZipFile(io.BytesIO(blob)) as payload:
                payload.extractall(package)
            backend = load_backend(package, "release_backend")
            manifest = backend.verify_package(package)
            self.assertEqual((manifest["version"], backend.VERSION, manifest["protocol"]), (version, version, backend.PROTOCOL))
            game = make_game(tmp)
            result = backend.install(package, game, home=Path(tmp)/"home", fixture=True)
            self.assertEqual(result["build"], hashlib.sha256((game/"BepInEx/plugins/PeakWebcam/PeakWebcam.dll").read_bytes()).hexdigest()[:8])
            self.assertTrue((game/"BepInEx/core/BepInEx.dll").is_file())
            backend.uninstall(game, home=Path(tmp)/"home", fixture=True)
            self.assertFalse((game/"BepInEx/plugins/PeakWebcam/PeakWebcam.dll").exists())


if __name__ == "__main__":
    unittest.main(verbosity=2)
