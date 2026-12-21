# Сборка и релиз DIY Formula EX FFB

## Обычная сборка

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Результат:
- `build\engine\FFBWheel.exe` — движок (self-contained, ~75 МБ);
- `dist\FFBWheelLauncher.exe` — единый exe панели (~45 МБ, манифест `requireAdministrator`, метаданные версии из `launcher\version_info.txt`);
- прошивка проверяется `arduino-cli compile --fqbn arduino:avr:uno firmware\FFBWheel` (если `arduino-cli` есть в PATH).

## Подготовка релиза

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\package-release.ps1 -Version 2.0.3
```

Скрипт читает версию из `launcher\version_info.txt`, собирает проект (можно пропустить через `-SkipBuild`), копирует артефакты в `release\`:
- `FFBWheelLauncher.exe`;
- `FFBWheel-firmware-2.0.3.zip` (папка `FFBWheel\` с `FFBWheel.ino` + `protocol.h` — распаковывается и открывается в Arduino IDE);
- `SHA256SUMS.txt`;
- `release-notes.md` (текст для GitHub Release, тег `v2.0.3`).

В папке engine/lib/ рядом с DLL лежит THIRD_PARTY_NOTICES.md — указание на HIDMaestro; не удаляйте его при публикации.

## Публикация на GitHub

1. Залить репозиторий (в корне — содержимое папки `FFB-Wheel-Uno`, без `dist/`, `build/`, `release/`):
   ```powershell
   git init
   git add .
   git commit -m "Release v2.0.3"
   git branch -M main
   git remote add origin https://github.com/AleksanQ0709/FFB-Wheel-Uno.git
   git push -u origin main
   ```
2. Создать тег и пушнуть:
   ```powershell
   git tag -a v2.0.3 -m "v2.0.3"
   git push origin v2.0.3
   ```
3. На GitHub: **Releases → Draft a new release** → выбрать тег `v2.0.3` → заголовок `v2.0.3` → вставить текст из `release\release-notes.md` → прицепить `release\FFBWheelLauncher.exe`, `release\FFBWheel-firmware-2.0.3.zip`, `release\SHA256SUMS.txt` → **Publish release**.
