"""Native Ubuntu installer backend. No Wine/Proton commands run during install."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import zipfile

from bridge import private_json, read_json, write_json

# Stamped by package_linux.py from plugin/PeakWebcam.csproj; the unstamped source accepts no package.
VERSION = "dev"
PROTOCOL = 0
LAUNCH_OPTIONS = 'WINEDLLOVERRIDES="winhttp=n,b" %command%'
REQUIRED = ("bridge.py", "ffmpeg_child.py", "BepInExPack_PEAK.zip", "payload/PeakWebcam.dll", "payload/default.cfg")
LANGUAGES = ("ru", "en", "uk")


def detect_language(environ=None):
    """PEAK_WEBCAM_LANG (ru|en|uk) wins; otherwise the first two letters of LC_ALL / LC_MESSAGES / LANG pick
    Russian (ru) or Ukrainian (uk), and anything else means English."""
    environ = os.environ if environ is None else environ
    forced = environ.get("PEAK_WEBCAM_LANG", "").strip().lower()
    if forced in LANGUAGES:
        return forced
    code = (environ.get("LC_ALL") or environ.get("LC_MESSAGES") or environ.get("LANG") or "")[:2].lower()
    return code if code in ("ru", "uk") else "en"


language = detect_language()


def set_language(code):
    """For tests; the installer itself picks the language once, on import."""
    global language
    language = code if code in LANGUAGES else "en"


def T(ru, en, uk):
    """The text for the current language. Every user-visible message goes through here."""
    return ru if language == "ru" else uk if language == "uk" else en


def known_builds():
    """Builds that circulated before 0.5.0, so the installer can name what it replaces."""
    return {"9874fbaa": "0.4.1", "54140773": "0.4.2 Linux",
            "af2bb907": T("0.4.3 из PEAK Director", "0.4.3 from PEAK Director", "0.4.3 з PEAK Director"),
            "c009655b": T("0.4.3 Linux из PEAK Director", "0.4.3 Linux from PEAK Director", "0.4.3 Linux з PEAK Director"),
            "b6a0f9e1": "0.4.3", "8cd9bfa3": "0.4.3 Linux"}


def director_warning():
    return T("Найден PEAK Director. Его установщик может снова заменить вебкамеры своей сборкой — "
             "после него сверьте код сборки в игре: F4 → Связь.",
             "PEAK Director found. Its installer may replace the webcam mod with its own build again — "
             "after running it, check the build code in the game: F4 → Connection.",
             "Знайдено PEAK Director. Його встановлювач може знову замінити вебкамери своєю збіркою — "
             "після нього звірте код збірки у грі: F4 → Зв'язок.")


def find_games(home=None):
    home = Path(home or Path.home())
    roots = [home/".local/share/Steam", home/".steam/steam", home/".steam/root",
             home/".var/app/com.valvesoftware.Steam/.local/share/Steam",
             home/".var/app/com.valvesoftware.Steam/data/Steam"]
    games = []
    for root in roots:
        libraries = [root]
        vdf = root/"steamapps/libraryfolders.vdf"
        if vdf.is_file():
            for match in re.finditer(r'"path"\s+"([^"]+)"', vdf.read_text(errors="replace")):
                libraries.append(Path(match[1].replace("\\\\", "\\")))
        for library in libraries:
            path = library/"steamapps/common/PEAK"
            if (path/"PEAK.exe").is_file():
                resolved = str(path.resolve())
                if resolved not in games:
                    games.append(resolved)
    return games


def target_game(text):
    path = Path(os.path.expandvars(str(text).strip().strip('"'))).expanduser()
    if path.name.lower() == "peak.exe":
        path = path.parent
    path = path.resolve()
    if not (path/"PEAK.exe").is_file() or not (path/"PEAK_Data/Managed/Assembly-CSharp.dll").is_file():
        raise ValueError(T("Выберите папку PEAK с файлами PEAK.exe и PEAK_Data (Windows-версия игры для Proton).",
                           "Choose the PEAK folder that contains PEAK.exe and PEAK_Data (the Windows version of the game, for Proton).",
                           "Виберіть теку PEAK з файлами PEAK.exe і PEAK_Data (Windows-версія гри для Proton)."))
    return path


def peak_running(proc=Path("/proc")):
    if not proc.is_dir():
        return False
    for entry in proc.iterdir():
        if not entry.name.isdigit():
            continue
        try:
            if hasattr(os, "getuid") and entry.stat().st_uid != os.getuid():
                continue
            command = (entry/"cmdline").read_bytes().replace(b"\0", b" ")
            if re.search(rb"(?:[/\\\s])PEAK\.exe(?:[\s\"]|$)", command, re.I):
                return True
        except OSError:
            continue
    return False


def ffmpeg_status():
    binary = shutil.which("ffmpeg")
    if not binary:
        return None, T("Не установлен нативный ffmpeg.", "Native ffmpeg is not installed.", "Нативний ffmpeg не встановлено.")
    try:
        result = subprocess.run([binary,"-hide_banner","-encoders"], capture_output=True, text=True, timeout=10)
        if "libx264" not in result.stdout:
            return None, T("Установленный ffmpeg не содержит кодировщик libx264.", "The installed ffmpeg has no libx264 encoder.",
                           "Встановлений ffmpeg не має кодувальника libx264.")
        result = subprocess.run([binary,"-hide_banner","-devices"], capture_output=True, text=True, timeout=10)
        if "video4linux2" not in result.stdout:
            return None, T("Установленный ffmpeg не поддерживает V4L2.", "The installed ffmpeg does not support V4L2.",
                           "Встановлений ffmpeg не підтримує V4L2.")
    except (OSError, subprocess.SubprocessError) as error:
        return None, str(error)
    return binary, T("ffmpeg и libx264 доступны", "ffmpeg and libx264 are available", "ffmpeg і libx264 доступні")


def safe_under(root, relative):
    relative = str(relative).replace("\\", "/")
    if relative.startswith("/") or ":" in relative or any(p in ("", ".", "..") for p in relative.split("/")):
        raise ValueError(T("Небезопасный путь в комплекте: ", "Unsafe path in the package: ", "Небезпечний шлях у комплекті: ") + relative)
    root = Path(root).resolve()
    result = (root/relative).resolve()
    if os.path.commonpath([str(root), str(result)]) != str(root):
        raise ValueError(T("Путь выходит из папки установки", "The path leads outside the install folder", "Шлях виходить за межі теки встановлення"))
    return result


def desktop_quote(text):
    text = str(text).replace("%", "%%")
    for char in ("\\", '"', "`", "$"):
        text = text.replace(char, "\\" + char)
    return '"' + text + '"'


def atomic_write(path, data, mode=0o644):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, temp = tempfile.mkstemp(prefix=".pwc-", dir=str(path.parent))
    try:
        with os.fdopen(fd, "wb") as output:
            output.write(data)
            output.flush()
            os.fsync(output.fileno())
        os.chmod(temp, mode)
        os.replace(temp, path)
    finally:
        if os.path.exists(temp):
            os.unlink(temp)


def build_code(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()[:8]


def verify_package(package):
    """Checks that the package belongs to this installer (version, protocol, build code) and is intact."""
    package = Path(package).resolve()
    manifest = json.loads((package/"linux-manifest.json").read_text(encoding="utf-8"))
    if manifest.get("version") != VERSION or manifest.get("protocol") != PROTOCOL:
        raise ValueError(T("Комплект %s (протокол %s) не подходит к установщику %s. Скачайте архив заново.",
                           "Package %s (protocol %s) does not match installer %s. Download the archive again.",
                           "Комплект %s (протокол %s) не підходить до встановлювача %s. Завантажте архів ще раз.")
                         % (manifest.get("version"), manifest.get("protocol"), VERSION))
    listed = set()
    for item in manifest["files"]:
        path = safe_under(package, item["path"])
        if not path.is_file() or hashlib.sha256(path.read_bytes()).hexdigest() != item["sha256"]:
            raise ValueError(T("Повреждён файл комплекта: ", "A package file is damaged: ", "Пошкоджено файл комплекту: ") + item["path"])
        listed.add(item["path"])
    missing = [name for name in REQUIRED if name not in listed]
    if missing:
        raise ValueError(T("В комплекте нет файлов: ", "The package is missing files: ", "У комплекті бракує файлів: ") + ", ".join(missing))
    if manifest.get("build") != build_code(package/"payload/PeakWebcam.dll"):
        raise ValueError(T("Код сборки в комплекте не совпадает с файлом мода. Скачайте архив заново.",
                           "The build code in the package does not match the mod file. Download the archive again.",
                           "Код збірки в комплекті не збігається з файлом мода. Завантажте архів ще раз."))
    return manifest


def director_present(game):
    game = Path(game)
    return any((game/name).exists() for name in ("PeakDirector", "PeakDirectorClient", "BepInEx/plugins/PeakDirector"))


def describe(folder, package_build):
    """('Installed now: … → After install: …', PEAK Director warning or '') for the GUI; ('', '') for a non-game folder."""
    try:
        game = target_game(folder)
    except (ValueError, OSError):
        return "", ""
    current = game/"BepInEx/plugins/PeakWebcam/PeakWebcam.dll"
    director = director_present(game)
    if current.is_file():
        code = build_code(current)
        maybe_director = T("возможно, из PEAK Director", "possibly from PEAK Director", "можливо, з PEAK Director") if director else ""
        label = T("эта же сборка", "same build", "та сама збірка") if code == package_build else known_builds().get(code, maybe_director)
        now = T("сборка ", "build ", "збірка ") + code + (" (" + label + ")" if label else "")
    elif Path(str(current) + ".disabled").is_file():
        now = T("мод отключён PEAK Director", "mod disabled by PEAK Director", "мод вимкнув PEAK Director")
    else:
        now = T("мода нет", "no mod", "мода немає")
    line = T("Сейчас установлено: %s → Будет: %s · %s", "Installed now: %s → After install: %s · %s", "Зараз встановлено: %s → Буде: %s · %s")
    return line % (now, VERSION, package_build), director_warning() if director else ""


def apply(actions, backup, progress):
    """Writes (path, bytes | None = delete, mode) actions after saving every old file to backup; restores all on failure."""
    backup.mkdir(parents=True, exist_ok=True)
    previous = []
    applied = []
    for index, (path, data, mode) in enumerate(actions):
        if path.is_symlink():
            raise ValueError(T("Путь установки является ссылкой: ", "The install path is a symlink: ", "Шлях встановлення — це посилання: ") + str(path))
        old = path.read_bytes() if path.exists() else None
        old_mode = path.stat().st_mode & 0o777 if path.exists() else mode
        previous.append((path, old, old_mode))
        if old is not None:
            (backup/(str(index) + "-" + path.name)).write_bytes(old)
    try:
        for index, (path, data, mode) in enumerate(actions):
            progress((T("Удаление: ", "Removing: ", "Видалення: ") if data is None else T("Установка: ", "Installing: ", "Встановлення: ")) + path.name)
            if data is None:
                path.unlink()
            else:
                atomic_write(path, data, mode)
            applied.append(index)
    except Exception:
        for index in reversed(applied):
            path, data, mode = previous[index]
            if data is None:
                path.unlink(missing_ok=True)
            else:
                atomic_write(path, data, mode)
        raise


def install(package, folder, home=None, progress=lambda text: None, fixture=False):
    package = Path(package).resolve()
    game = target_game(folder)
    home = Path(home or Path.home()).resolve()
    if not fixture and (sys.platform != "linux" or peak_running()):
        raise ValueError(T("Установку нужно запускать в Linux при закрытой PEAK.", "Run the installer on Linux with PEAK closed.",
                           "Встановлення треба запускати в Linux, коли PEAK закрита."))
    native_ffmpeg = None
    if not fixture:
        native_ffmpeg, issue = ffmpeg_status()
        if not native_ffmpeg:
            raise ValueError(issue + T(" Установите компоненты Ubuntu.", " Install the Ubuntu components.", " Встановіть компоненти Ubuntu."))
    progress(T("Проверка файлов…", "Checking files…", "Перевірка файлів…"))
    manifest = verify_package(package)
    if (game/"BepInEx/core/BepInEx.Core.dll").exists() and not (game/"BepInEx/core/BepInEx.dll").exists():
        raise ValueError(T("Обнаружен BepInEx 6. Комплект рассчитан на BepInEx 5 и Mono-версию PEAK.",
                           "BepInEx 6 detected. This package is made for BepInEx 5 and the Mono version of PEAK.",
                           "Виявлено BepInEx 6. Комплект розраховано на BepInEx 5 і Mono-версію PEAK."))
    helper = home/".local/share/peak-webcam-linux"
    registry = home/".config/peak-webcam-linux/games.json"
    config = game/"BepInEx/config/black.peak.webcam.cfg"
    plugin = game/"BepInEx/plugins/PeakWebcam"
    actions = []
    existing_loader = (game/"BepInEx/core/BepInEx.dll").is_file()
    with zipfile.ZipFile(package/"BepInExPack_PEAK.zip") as archive:
        anchors = [n for n in archive.namelist() if n.replace("\\", "/").endswith("BepInEx/core/BepInEx.dll")]
        if len(anchors) != 1:
            raise ValueError(T("Некорректный архив BepInEx", "Invalid BepInEx archive", "Некоректний архів BepInEx"))
        prefix = anchors[0].replace("\\", "/")[:-len("BepInEx/core/BepInEx.dll")]
        for info in archive.infolist():
            name = info.filename.replace("\\", "/")
            if info.is_dir() or not name.startswith(prefix):
                continue
            relative = name[len(prefix):]
            dest = safe_under(game, relative)
            if dest.exists():
                if not existing_loader and relative in ("winhttp.dll", "doorstop_config.ini") and dest.read_bytes() != archive.read(info):
                    raise ValueError(T("В игре уже установлен другой ", "The game already has a different ", "У грі вже є інший ") + relative)
                continue
            actions.append((dest, archive.read(info), 0o644))
    # Retire only known duplicate filenames, preserving their contents in the backup.
    plugins = game/"BepInEx/plugins"
    if plugins.is_dir():
        for duplicate in plugins.rglob("PeakWebcam.dll"):
            if duplicate.resolve() != (plugin/"PeakWebcam.dll").resolve():
                safe_under(game, duplicate.relative_to(game))
                actions.append((duplicate, None, 0o644))
    actions.append((plugin/"PeakWebcam.dll", (package/"payload/PeakWebcam.dll").read_bytes(), 0o644))
    if not config.exists():
        actions.append((config, (package/"payload/default.cfg").read_bytes(), 0o644))
    for name in ("bridge.py", "ffmpeg_child.py"):
        actions.append((helper/name, (package/name).read_bytes(), 0o700))
    games = []
    if registry.is_file():
        games = json.loads(registry.read_text()).get("games", [])
    games = list(dict.fromkeys(games + [str(game)]))
    actions.append((registry, json.dumps({"games": games, "ffmpeg": native_ffmpeg}).encode(), 0o600))
    python = "/usr/bin/python3" if Path("/usr/bin/python3").exists() else sys.executable
    command = " ".join(desktop_quote(x) for x in (python, "-B", helper/"bridge.py", "--registry", registry))
    desktop = ("[Desktop Entry]\nType=Application\nName=PEAK Webcam Media\nComment=Local camera service for PEAK Proton\n"
               "Exec=" + command + "\nIcon=camera-web\nTerminal=false\nX-GNOME-Autostart-enabled=true\n").encode()
    actions.append((home/".config/autostart/peak-webcam-media.desktop", desktop, 0o644))
    actions.append((home/".local/share/applications/peak-webcam-media.desktop", desktop, 0o644))
    backup = game/"BepInEx/webcam-backups"/("linux-" + time.strftime("%Y%m%d-%H%M%S") + "-" + os.urandom(3).hex())
    if config.exists():
        backup.mkdir(parents=True)
        (backup/"preserved-config.cfg").write_bytes(config.read_bytes())
    apply(actions, backup, progress)
    return {"game": str(game), "helper": str(helper), "registry": str(registry), "backup": str(backup),
            "launch_options": LAUNCH_OPTIONS, "version": manifest["version"], "build": manifest["build"]}


def uninstall(folder, home=None, progress=lambda text: None, fixture=False):
    """Removes the mod from one game. Settings, BepInEx, logs and other mods stay; the media service and its
    autostart entry go once no registered game is left."""
    game = target_game(folder)
    home = Path(home or Path.home()).resolve()
    if not fixture and peak_running():
        raise ValueError(T("Закройте PEAK перед удалением мода.", "Close PEAK before removing the mod.", "Закрийте PEAK перед видаленням мода."))
    plugin = game/"BepInEx/plugins/PeakWebcam"
    actions = [(path, None, 0o644) for path in (plugin/"PeakWebcam.dll", plugin/"linux-bridge.session.json") if path.is_file()]
    plugins = game/"BepInEx/plugins"
    if plugins.is_dir():
        actions += [(path, None, 0o644) for path in plugins.rglob("PeakWebcam.dll") if path.parent != plugin]
    if not actions:
        raise ValueError(T("PEAK Webcam в этой папке не найден — удалять нечего.", "PEAK Webcam was not found in this folder — nothing to remove.",
                           "PEAK Webcam у цій теці не знайдено — видаляти нічого."))
    registry = home/".config/peak-webcam-linux/games.json"
    if registry.is_file():
        data = json.loads(registry.read_text())
        games = [entry for entry in data.get("games", []) if Path(entry) != game]
        if games:
            actions.append((registry, json.dumps({"games": games, "ffmpeg": data.get("ffmpeg")}).encode(), 0o600))
        else:
            helper = home/".local/share/peak-webcam-linux"
            for path in (registry, helper/"bridge.py", helper/"ffmpeg_child.py",
                         home/".config/autostart/peak-webcam-media.desktop", home/".local/share/applications/peak-webcam-media.desktop"):
                if path.is_file():
                    actions.append((path, None, 0o644))
    backup = game/"BepInEx/webcam-backups"/("linux-uninstall-" + time.strftime("%Y%m%d-%H%M%S") + "-" + os.urandom(3).hex())
    apply(actions, backup, progress)
    return {"game": str(game), "backup": str(backup), "removed": [str(path) for path, _, _ in actions]}


def start_service(result):
    helper = Path(result["helper"])
    registry = Path(result["registry"])
    state = Path.home()/".local/state/peak-webcam-linux"
    state.mkdir(parents=True, exist_ok=True)
    with (state/"startup.log").open("ab") as output:
        subprocess.Popen([sys.executable,"-B",str(helper/"bridge.py"),"--registry",str(registry)],
                         stdin=subprocess.DEVNULL, stdout=output, stderr=output, start_new_session=True)
    descriptor = Path(result["game"])/"BepInEx/plugins/PeakWebcam/linux-bridge.session.json"
    for _ in range(50):
        if descriptor.is_file():
            try:
                info = json.loads(descriptor.read_text())
                with socket.create_connection(("127.0.0.1", info["port"]), timeout=1) as connection:
                    write_json(connection, {"protocol": 1, "token": info["token"], "command": "ping"})
                    if read_json(connection).get("ok"):
                        return True
            except (OSError, ValueError, KeyError, EOFError):
                pass
        time.sleep(.2)
    return False
