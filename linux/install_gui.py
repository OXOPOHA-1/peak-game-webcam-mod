import os
from pathlib import Path
import queue
import shutil
import subprocess
import sys
import threading

PACKAGE = Path(__file__).resolve().parent


def bootstrap_tk():
    try:
        import tkinter
        return
    except ImportError:
        from install_backend import T
        message = T("Для графического установщика нужны python3-tk и ffmpeg. Установить компоненты Ubuntu?",
                    "The graphical installer needs python3-tk and ffmpeg. Install the Ubuntu components?",
                    "Для графічного встановлювача потрібні python3-tk і ffmpeg. Встановити компоненти Ubuntu?")
        zenity = shutil.which("zenity")
        pkexec = shutil.which("pkexec")
        apt = shutil.which("apt-get")
        if zenity and pkexec and apt and subprocess.call([zenity,"--question","--title=PEAK Webcam","--text="+message]) == 0:
            code = subprocess.call([pkexec, apt, "install", "-y", "python3-tk", "ffmpeg"])
            if code == 0:
                os.execv(sys.executable, [sys.executable,"-B",str(__file__)])
        text = T("Нужны python3-tk и ffmpeg. В Ubuntu: sudo apt install python3-tk ffmpeg",
                 "python3-tk and ffmpeg are required. On Ubuntu: sudo apt install python3-tk ffmpeg",
                 "Потрібні python3-tk і ffmpeg. В Ubuntu: sudo apt install python3-tk ffmpeg")
        if zenity:
            subprocess.call([zenity,"--error","--title=PEAK Webcam","--text="+text])
        print(text)
        raise SystemExit(2)


def package_build():
    import json
    return json.loads((PACKAGE/"linux-manifest.json").read_text(encoding="utf-8")).get("build", "")


def build_window(root, backend, build):
    """Creates every widget; returns the controls the caller (and the GUI smoke test) needs."""
    import tkinter as tk
    from tkinter import ttk, filedialog, messagebox
    T = backend.T

    root.title("PEAK Webcam %s · Linux / Proton" % backend.VERSION)
    root.geometry("820x640")
    root.minsize(720, 560)
    style = ttk.Style(root)
    style.theme_use("clam")
    style.configure("TFrame", background="#16202b")
    style.configure("TLabel", background="#16202b", foreground="#eff5fa", font=("sans", 10))
    style.configure("Title.TLabel", foreground="#39b9f1", font=("sans", 22, "bold"))
    style.configure("Muted.TLabel", foreground="#a4b4c3")
    style.configure("Warn.TLabel", foreground="#f5b841")
    style.configure("Status.TLabel", font=("sans", 11, "bold"))
    style.configure("TButton", padding=8)
    root.configure(background="#16202b")
    main_frame = ttk.Frame(root, padding=20)
    main_frame.pack(fill="both", expand=True)
    main_frame.columnconfigure(0, weight=1)
    main_frame.rowconfigure(8, weight=1)
    ttk.Label(main_frame, text="PEAK WEBCAM · LINUX", style="Title.TLabel").grid(row=0, column=0, sticky="w")
    ttk.Label(main_frame, text=T("Версия %s · сборка %s · Ubuntu + Steam/Proton. У всех игроков должна быть версия %s.",
                                 "Version %s · build %s · Ubuntu + Steam/Proton. All players need version %s.",
                                 "Версія %s · збірка %s · Ubuntu + Steam/Proton. У всіх гравців має бути версія %s.")
              % (backend.VERSION, build, backend.VERSION), style="Muted.TLabel", wraplength=760).grid(row=1, column=0, sticky="w", pady=(0, 12))
    path = tk.StringVar()
    row = ttk.Frame(main_frame)
    row.grid(row=2, column=0, sticky="ew")
    row.columnconfigure(0, weight=1)
    combo = ttk.Combobox(row, textvariable=path)
    combo.grid(row=0, column=0, sticky="ew", padx=(0, 8))
    def browse():
        chosen = filedialog.askdirectory(title=T("Папка PEAK с файлом PEAK.exe", "PEAK folder with PEAK.exe", "Тека PEAK з файлом PEAK.exe"))
        if chosen:
            path.set(chosen)
    browse_button = ttk.Button(row, text=T("Обзор…", "Browse…", "Огляд…"), command=browse)
    browse_button.grid(row=0, column=1)
    find_button = ttk.Button(row, text=T("Найти игру", "Find game", "Знайти гру"))
    find_button.grid(row=0, column=2, padx=(8, 0))
    ttk.Label(main_frame, text=T("В комплекте: мод, BepInEx для Proton и медиасервис Linux (камера через V4L2). "
                                 "Другие моды и настройки не трогаем. Камера открывается только когда вы её включите (F3).",
                                 "Included: the mod, BepInEx for Proton and the Linux media service (camera via V4L2). "
                                 "Other mods and settings are left alone. The camera only opens when you turn it on (F3).",
                                 "У комплекті: мод, BepInEx для Proton і медіасервіс Linux (камера через V4L2). "
                                 "Інші моди та налаштування не чіпаємо. Камера вмикається лише тоді, коли ви самі її ввімкнете (F3)."),
              wraplength=760).grid(row=3, column=0, sticky="w", pady=(12, 0))
    state = tk.StringVar()
    ttk.Label(main_frame, textvariable=state, wraplength=760).grid(row=4, column=0, sticky="w", pady=(6, 0))
    warning = tk.StringVar()
    ttk.Label(main_frame, textvariable=warning, style="Warn.TLabel", wraplength=760).grid(row=5, column=0, sticky="w")
    status = tk.StringVar(value=T("Выберите папку игры. PEAK должна быть закрыта.", "Choose the game folder. PEAK must be closed.",
                                  "Виберіть теку гри. PEAK має бути закрита."))
    ttk.Label(main_frame, textvariable=status, style="Status.TLabel", wraplength=760).grid(row=6, column=0, sticky="w", pady=(10, 4))
    progress = ttk.Progressbar(main_frame, mode="indeterminate")
    progress.grid(row=7, column=0, sticky="ew", pady=4)
    log = tk.Text(main_frame, height=6, background="#0e151d", foreground="#d5e9f4", wrap="word", state="disabled")
    log.grid(row=8, column=0, sticky="nsew", pady=8)
    launch = tk.StringVar(value=backend.LAUNCH_OPTIONS)
    ttk.Label(main_frame, text=T("После установки: Steam → PEAK → Свойства → Параметры запуска:",
                                 "After installing: Steam → PEAK → Properties → Launch Options:",
                                 "Після встановлення: Steam → PEAK → Властивості → Параметри запуску:")).grid(row=9, column=0, sticky="w")
    line = ttk.Frame(main_frame)
    line.grid(row=10, column=0, sticky="ew", pady=5)
    line.columnconfigure(0, weight=1)
    ttk.Entry(line, textvariable=launch, state="readonly").grid(row=0, column=0, sticky="ew")
    def copy():
        root.clipboard_clear()
        root.clipboard_append(launch.get())
        status.set(T("Строка скопирована. Вставьте её в параметры запуска PEAK в Steam.",
                     "Line copied. Paste it into the PEAK launch options in Steam.",
                     "Рядок скопійовано. Вставте його в параметри запуску PEAK у Steam."))
    ttk.Button(line, text=T("Скопировать", "Copy", "Скопіювати"), command=copy).grid(row=0, column=1, padx=(8, 0))
    ttk.Label(main_frame, text=T("Если у PEAK уже есть свои параметры запуска, объедините их со строкой выше.",
                                 "If PEAK already has launch options of its own, combine them with the line above.",
                                 "Якщо PEAK уже має власні параметри запуску, об'єднайте їх із рядком вище."),
              style="Muted.TLabel", wraplength=760).grid(row=11, column=0, sticky="w", pady=5)
    buttons = ttk.Frame(main_frame)
    buttons.grid(row=12, column=0, sticky="ew", pady=(8, 0))
    buttons.columnconfigure(1, weight=1)
    events = queue.Queue()
    busy = [False]

    def append(text):
        log.configure(state="normal")
        log.insert("end", text+"\n")
        log.see("end")
        log.configure(state="disabled")

    def refresh(*_):
        selected = path.get()
        threading.Thread(target=lambda: events.put(("state", backend.describe(selected, build))), daemon=True).start()

    def run(worker):
        busy[0] = True
        for button in (install_button, uninstall_button, browse_button, find_button):
            button.configure(state="disabled")
        progress.start(15)
        threading.Thread(target=worker, daemon=True).start()

    def install():
        if busy[0]:
            return
        selected = path.get()
        def worker():
            try:
                result = backend.install(PACKAGE, selected, progress=lambda text: events.put(("log", text)))
                ready = backend.start_service(result)
                service = (T("запущен.", "is running.", "запущено.") if ready else
                           T("не ответил; запустите ярлык PEAK Webcam Media.", "did not respond; start the PEAK Webcam Media shortcut.",
                             "не відповів; запустіть ярлик PEAK Webcam Media."))
                events.put(("done", T("Готово! PEAK Webcam %s установлен. Медиасервис %s\nОсталось добавить параметры запуска в Steam. "
                                      "Код сборки: %s — у всех Linux-игроков должен быть такой же (в игре он виден вверху меню F4).",
                                      "Done! PEAK Webcam %s is installed. The media service %s\nNow add the launch options in Steam. "
                                      "Build code: %s — every Linux player needs the same one (it is shown at the top of the F4 menu in the game).",
                                      "Готово! PEAK Webcam %s встановлено. Медіасервіс %s\nЗалишилося додати параметри запуску в Steam. "
                                      "Код збірки: %s — у всіх Linux-гравців має бути такий самий (у грі його видно вгорі меню F4).")
                            % (result["version"], service, result["build"])))
            except Exception as error:
                events.put(("error", str(error)))
        run(worker)

    def uninstall():
        if busy[0]:
            return
        if not messagebox.askyesno(T("Удалить мод", "Remove mod", "Видалити мод"),
                                   T("Удалить PEAK Webcam из этой папки игры?\n\nНастройки, BepInEx и другие моды останутся.",
                                     "Remove PEAK Webcam from this game folder?\n\nSettings, BepInEx and other mods will stay.",
                                     "Видалити PEAK Webcam із цієї теки гри?\n\nНалаштування, BepInEx та інші моди залишаться.")):
            return
        selected = path.get()
        def worker():
            try:
                result = backend.uninstall(selected, progress=lambda text: events.put(("log", text)))
                events.put(("done", T("PEAK Webcam удалён. Резервная копия: ", "PEAK Webcam removed. Backup: ",
                                      "PEAK Webcam видалено. Резервна копія: ") + result["backup"]))
            except Exception as error:
                events.put(("error", str(error)))
        run(worker)

    def dependencies():
        if busy[0]:
            return
        apt, pkexec = shutil.which("apt-get"), shutil.which("pkexec")
        if not apt or not pkexec:
            messagebox.showinfo(T("Зависимости", "Dependencies", "Залежності"),
                                T("Установите пакеты ffmpeg и python3-tk средствами своего дистрибутива.",
                                  "Install the ffmpeg and python3-tk packages with your distribution's package manager.",
                                  "Встановіть пакети ffmpeg і python3-tk засобами свого дистрибутива."))
            return
        if not messagebox.askyesno(T("Компоненты Ubuntu", "Ubuntu components", "Компоненти Ubuntu"),
                                   T("Установить ffmpeg и python3-tk из репозитория Ubuntu? Система запросит пароль администратора.",
                                     "Install ffmpeg and python3-tk from the Ubuntu repository? The system will ask for the administrator password.",
                                     "Встановити ffmpeg і python3-tk із репозиторію Ubuntu? Система запитає пароль адміністратора.")):
            return
        def worker():
            try:
                code = subprocess.call([pkexec,apt,"install","-y","ffmpeg","python3-tk"])
                events.put(("done" if code == 0 else "error",
                            T("Компоненты установлены. Теперь нажмите «Установить мод».", 'Components installed. Now click "Install mod".',
                              "Компоненти встановлено. Тепер натисніть «Встановити мод».") if code == 0 else
                            T("Установка компонентов отменена или завершилась ошибкой.", "Component installation was cancelled or failed.",
                              "Встановлення компонентів скасовано або воно завершилося помилкою.")))
            except Exception as error:
                events.put(("error", str(error)))
        run(worker)

    def find():
        find_button.configure(state="disabled")
        threading.Thread(target=lambda: events.put(("games", backend.find_games())), daemon=True).start()

    def close():
        if busy[0]:
            messagebox.showinfo(T("Установка", "Installation", "Встановлення"),
                                T("Дождитесь окончания текущей операции.", "Please wait for the current operation to finish.",
                                  "Дочекайтеся завершення поточної операції."))
        else:
            root.destroy()

    uninstall_button = ttk.Button(buttons, text=T("Удалить мод", "Remove mod", "Видалити мод"), command=uninstall)
    uninstall_button.grid(row=0, column=0, sticky="w")
    ttk.Button(buttons, text=T("Компоненты Ubuntu", "Ubuntu components", "Компоненти Ubuntu"), command=dependencies).grid(row=0, column=2, padx=5)
    install_button = ttk.Button(buttons, text=T("Установить мод", "Install mod", "Встановити мод"), command=install)
    install_button.grid(row=0, column=3, padx=5)
    ttk.Button(buttons, text=T("Закрыть", "Close", "Закрити"), command=close).grid(row=0, column=4, padx=(5, 0))
    find_button.configure(command=find)
    root.protocol("WM_DELETE_WINDOW", close)
    path.trace_add("write", refresh)

    def pump():
        while True:
            try:
                kind, message = events.get_nowait()
            except queue.Empty:
                break
            if kind == "games":
                combo.configure(values=message)
                find_button.configure(state="normal" if not busy[0] else "disabled")
                if message and not path.get():
                    path.set(message[0])
                elif not message:
                    status.set(T("PEAK не найдена автоматически. Нажмите «Обзор…» и выберите папку с PEAK.exe.",
                                 'PEAK was not found automatically. Click "Browse…" and choose the folder with PEAK.exe.',
                                 "PEAK не знайдено автоматично. Натисніть «Огляд…» і виберіть теку з PEAK.exe."))
                continue
            if kind == "state":
                state.set(message[0])
                warning.set(message[1])
                continue
            status.set(message)
            append(message)
            if kind in ("done", "error"):
                busy[0] = False
                progress.stop()
                for button in (install_button, uninstall_button, browse_button, find_button):
                    button.configure(state="normal")
                refresh()
        root.after(100, pump)
    return {"path": path, "state": state, "warning": warning, "status": status, "find": find, "pump": pump,
            "install_button": install_button, "uninstall_button": uninstall_button, "find_button": find_button}


def main():
    if sys.platform != "linux":
        from install_backend import T
        raise SystemExit(T("Запускайте Linux-установщик нативно в Ubuntu, не через Wine.",
                           "Run the Linux installer natively on Ubuntu, not through Wine.",
                           "Запускайте Linux-встановлювач нативно в Ubuntu, а не через Wine."))
    bootstrap_tk()
    import tkinter as tk
    import install_backend as backend
    root = tk.Tk()
    window = build_window(root, backend, package_build())
    window["find"]()
    root.after(100, window["pump"])
    root.mainloop()


if __name__ == "__main__":
    main()
