# Fallback installer for PEAK Webcam (the main one is PEAK-Webcam-Setup-*.exe).
#   Install.cmd                          — install or update
#   install.ps1 -GamePath "...\PEAK"     — point at the game folder by hand
#   install.ps1 -Uninstall               — remove the mod (settings, BepInEx and other mods stay)
param([string]$GamePath,[switch]$Uninstall)
$ErrorActionPreference = 'Stop'
# Picks the text for the Windows display language: Russian, Ukrainian, otherwise English.
# PEAK_WEBCAM_LANG=ru|en|uk overrides it, the same as in the Linux installer.
function T([string]$ru,[string]$en,[string]$uk) {
    $lang = if ($env:PEAK_WEBCAM_LANG -match '^(ru|en|uk)$') { $env:PEAK_WEBCAM_LANG } else { (Get-UICulture).TwoLetterISOLanguageName }
    switch ($lang) { 'ru' { return $ru } 'uk' { return $uk } default { return $en } }
}
$root = $PSScriptRoot
$pluginFiles = @('PeakWebcam.dll','ffmpeg.exe','ffmpeg.LICENSE','README.md','VALIDATION.md','THIRD-PARTY.md')

function Find-Peak {
    if ($GamePath) { return [IO.Path]::GetFullPath($GamePath.Trim('"')) }
    $roots = [Collections.Generic.List[string]]::new()
    foreach ($key in @('HKCU:\Software\Valve\Steam','HKLM:\SOFTWARE\WOW6432Node\Valve\Steam')) {
        $item = Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue
        if ($item.SteamPath) { $roots.Add($item.SteamPath) }
        if ($item.InstallPath) { $roots.Add($item.InstallPath) }
    }
    foreach ($p in @($env:ProgramFiles,${env:ProgramFiles(x86)})) { if ($p) { $roots.Add([IO.Path]::Combine($p,'Steam')) } }
    $candidates = [Collections.Generic.List[string]]::new()
    foreach ($steam in $roots) {
        $candidates.Add([IO.Path]::Combine($steam,'steamapps\common\PEAK'))
        $vdf = [IO.Path]::Combine($steam,'steamapps\libraryfolders.vdf')
        if ([IO.File]::Exists($vdf)) {
            foreach ($m in [regex]::Matches([IO.File]::ReadAllText($vdf),'"path"\s+"([^"]+)"')) {
                $library = $m.Groups[1].Value.Replace('\\','\')
                $candidates.Add([IO.Path]::Combine($library,'steamapps\common\PEAK'))
            }
        }
    }
    foreach ($folder in $candidates) { if ([IO.File]::Exists([IO.Path]::Combine($folder,'PEAK.exe'))) { return [IO.Path]::GetFullPath($folder) } }
    return $null
}
function Get-BuildCode([string]$Path) { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.Substring(0,8).ToLowerInvariant() }

try {
    $game = Find-Peak
    if (-not $game) { $game = Read-Host (T 'Папка PEAK не найдена. Вставьте путь к папке, где лежит PEAK.exe' 'PEAK folder not found. Paste the path to the folder that contains PEAK.exe' 'Теку PEAK не знайдено. Вставте шлях до теки, де лежить PEAK.exe') }
    $game = [IO.Path]::GetFullPath($game.Trim('"'))
    if (-not [IO.File]::Exists([IO.Path]::Combine($game,'PEAK.exe')) -or
        -not [IO.File]::Exists([IO.Path]::Combine($game,'PEAK_Data\Managed\Assembly-CSharp.dll'))) {
        throw (T "В папке $game нет PEAK. Укажите папку, где лежат PEAK.exe и PEAK_Data." "PEAK was not found in $game. Choose the folder that contains PEAK.exe and PEAK_Data." "У теці $game немає PEAK. Вкажіть теку, де лежать PEAK.exe і PEAK_Data.")
    }
    if (Get-Process -Name PEAK -ErrorAction SilentlyContinue) { throw (T 'Закройте PEAK и запустите установку снова. Установщик не закрывает игру сам.' 'Close PEAK and run the installer again. The installer does not close the game for you.' 'Закрийте PEAK і запустіть встановлення знову. Встановлювач сам гру не закриває.') }
    $plugins = Join-Path $game 'BepInEx\plugins'
    $targetDir = Join-Path $plugins 'PeakWebcam'
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'

    if ($Uninstall) {
        $backup = Join-Path $game ('BepInEx\webcam-backups\uninstall-'+$stamp)
        $removed = 0
        foreach ($name in $pluginFiles) {
            $path = Join-Path $targetDir $name
            if (-not (Test-Path -LiteralPath $path)) { continue }
            [IO.Directory]::CreateDirectory($backup) | Out-Null
            Copy-Item -LiteralPath $path -Destination (Join-Path $backup $name)
            Remove-Item -LiteralPath $path
            $removed++
        }
        if ($removed -eq 0) { Write-Output (T 'PEAK Webcam в этой папке не найден — удалять нечего.' 'PEAK Webcam was not found in this folder — nothing to remove.' 'PEAK Webcam у цій теці не знайдено — видаляти нічого.'); exit 0 }
        Write-Output (T "PEAK Webcam удалён (удалено файлов: $removed). Настройки, журналы, BepInEx и другие моды сохранены." "PEAK Webcam removed (files removed: $removed). Settings, logs, BepInEx and other mods are kept." "PEAK Webcam видалено (видалено файлів: $removed). Налаштування, журнали, BepInEx та інші моди збережено.")
        Write-Output (T "Резервная копия: $backup" "Backup: $backup" "Резервна копія: $backup")
        exit 0
    }

    $manifest = Get-Content -LiteralPath (Join-Path $root 'manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($file in $manifest.files) {
        if ($file.path -match '(^[\\/]|:|\.\.)') { throw (T 'Неверный путь в списке файлов комплекта.' 'Invalid path in the package file list.' 'Неправильний шлях у списку файлів комплекту.') }
        $path = Join-Path $root $file.path
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw (T "В комплекте нет файла $($file.path). Распакуйте архив заново целиком." "The package is missing the file $($file.path). Unpack the whole archive again." "У комплекті немає файлу $($file.path). Розпакуйте весь архів ще раз.") }
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $file.sha256) { throw (T "Файл $($file.path) повреждён. Скачайте и распакуйте архив заново." "The file $($file.path) is damaged. Download and unpack the archive again." "Файл $($file.path) пошкоджено. Завантажте й розпакуйте архів ще раз.") }
    }
    $build = Get-BuildCode (Join-Path $root 'payload\PeakWebcam.dll')
    if ($build -ne $manifest.build) { throw (T 'Код сборки в комплекте не совпадает с файлом мода. Скачайте архив заново.' 'The build code in the package does not match the mod file. Download the archive again.' 'Код збірки в комплекті не збігається з файлом мода. Завантажте архів ще раз.') }
    $current = Join-Path $targetDir 'PeakWebcam.dll'
    $now = if (Test-Path -LiteralPath $current) { (T 'сборка ' 'build ' 'збірка ')+(Get-BuildCode $current) } else { T 'мода нет' 'no mod' 'мода немає' }
    Write-Output (T "Сейчас установлено: $now → Будет: $($manifest.version) · $build" "Installed now: $now → After install: $($manifest.version) · $build" "Зараз встановлено: $now → Буде: $($manifest.version) · $build")
    if ((Test-Path -LiteralPath (Join-Path $game 'PeakDirector')) -or (Test-Path -LiteralPath (Join-Path $game 'PeakDirectorClient'))) {
        Write-Output (T 'Найден PEAK Director: его установщик может снова заменить вебкамеры своей сборкой — после него сверьте код сборки в игре (F4 → Связь).' 'PEAK Director found: its installer may replace the webcam mod with its own build again — after running it, check the build code in the game (F4 → Connection).' "Знайдено PEAK Director: його встановлювач може знову замінити вебкамери своєю збіркою — після нього звірте код збірки у грі (F4 → Зв'язок).")
    }

    $core = Join-Path $game 'BepInEx\core\BepInEx.dll'
    if (Test-Path -LiteralPath $core) {
        $version = [Reflection.AssemblyName]::GetAssemblyName($core).Version
        if ($version.Major -ne 5) { throw (T "Нужен BepInEx 5, а в игре установлен $version." "BepInEx 5 is required, but the game has $version installed." "Потрібен BepInEx 5, а у грі встановлено $version.") }
    }
    else {
        # The Thunderstore archive has a wrapper directory; strip exactly that prefix.
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $root 'BepInExPack_PEAK.zip'))
        try {
            $anchor = @($zip.Entries | Where-Object { $_.FullName.Replace('\','/').EndsWith('BepInEx/core/BepInEx.dll') })
            if ($anchor.Count -ne 1) { throw (T 'Архив BepInEx в комплекте повреждён.' 'The BepInEx archive in the package is damaged.' 'Архів BepInEx у комплекті пошкоджено.') }
            $full = $anchor[0].FullName.Replace('\','/')
            $prefix = $full.Substring(0,$full.Length-'BepInEx/core/BepInEx.dll'.Length)
            foreach ($entry in $zip.Entries) {
                $name = $entry.FullName.Replace('\','/')
                if (-not $name.StartsWith($prefix) -or $entry.Name -eq '') { continue }
                $relative = $name.Substring($prefix.Length)
                if ($relative -match '(^/|:|\.\.)') { throw (T 'Неверный путь в архиве BepInEx.' 'Invalid path in the BepInEx archive.' 'Неправильний шлях в архіві BepInEx.') }
                $target = [IO.Path]::GetFullPath([IO.Path]::Combine($game,$relative))
                if (-not $target.StartsWith($game.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)) { throw (T 'Путь из архива BepInEx выходит за папку игры.' 'A path in the BepInEx archive leads outside the game folder.' 'Шлях з архіву BepInEx виходить за межі теки гри.') }
                if ([IO.File]::Exists($target)) { continue }
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$target,$false)
            }
        } finally { $zip.Dispose() }
        if (-not (Test-Path -LiteralPath $core)) { throw (T 'BepInEx не установился. Проверьте права на папку игры.' 'BepInEx was not installed. Check the permissions on the game folder.' 'BepInEx не встановився. Перевірте права доступу до теки гри.') }
    }

    $backup = Join-Path $game ('BepInEx\webcam-backups\'+$stamp)
    [IO.Directory]::CreateDirectory($targetDir) | Out-Null
    [IO.Directory]::CreateDirectory($backup) | Out-Null
    # Only this mod's known duplicate DLLs are retired. Other plugins are untouched.
    foreach ($old in @(Get-ChildItem -LiteralPath $plugins -Filter 'PeakWebcam.dll' -Recurse -File)) {
        $relative = $old.FullName.Substring($plugins.Length+1)
        $saved = Join-Path $backup $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($saved)) | Out-Null
        Copy-Item -LiteralPath $old.FullName -Destination $saved
        if ($old.DirectoryName -ne $targetDir) { Remove-Item -LiteralPath $old.FullName }
    }
    foreach ($name in @('PeakWebcam.dll','ffmpeg.exe','ffmpeg.LICENSE')) {
        $target = Join-Path $targetDir $name
        if (Test-Path -LiteralPath $target) { Copy-Item -LiteralPath $target -Destination (Join-Path $backup $name) -Force }
        Copy-Item -LiteralPath (Join-Path $root ('payload\'+$name)) -Destination $target -Force
    }
    $configDir = Join-Path $game 'BepInEx\config'
    [IO.Directory]::CreateDirectory($configDir) | Out-Null
    $config = Join-Path $configDir 'black.peak.webcam.cfg'
    if (Test-Path -LiteralPath $config) {
        Copy-Item -LiteralPath $config -Destination (Join-Path $backup 'black.peak.webcam.cfg')
        Write-Output (T 'Ваши настройки сохранены.' 'Your settings are kept.' 'Ваші налаштування збережено.')
    } else {
        Copy-Item -LiteralPath (Join-Path $root 'payload\black.peak.webcam.cfg') -Destination $config
        Write-Output (T 'Камера выключена, пока вы её не включите (F3 или «Моя камера» в меню F4).' 'The camera stays off until you turn it on (F3 or "My camera" in the F4 menu).' 'Камера вимкнена, доки ви її не ввімкнете (F3 або «Моя камера» в меню F4).')
    }
    Write-Output (T "Готово! PEAK Webcam $($manifest.version) установлен в $targetDir" "Done! PEAK Webcam $($manifest.version) is installed in $targetDir" "Готово! PEAK Webcam $($manifest.version) встановлено в $targetDir")
    Write-Output (T "Резервная копия: $backup" "Backup: $backup" "Резервна копія: $backup")
    Write-Output (T "Код сборки: $build — у всех друзей должен быть такой же (в игре он виден вверху меню F4)." "Build code: $build — all your friends need the same one (it is shown at the top of the F4 menu in the game)." "Код збірки: $build — у всіх друзів має бути такий самий (у грі його видно вгорі меню F4).")
    Write-Output (T 'Запускайте PEAK через Steam. F4 — меню вебкамер, F3 — камера вкл/выкл.' 'Start PEAK through Steam. F4 — webcam menu, F3 — camera on/off.' 'Запускайте PEAK через Steam. F4 — меню вебкамер, F3 — камера увімк./вимк.')
} catch { Write-Host ((T 'Ошибка: ' 'Error: ' 'Помилка: ')+$_.Exception.Message) -ForegroundColor Red; exit 1 }
