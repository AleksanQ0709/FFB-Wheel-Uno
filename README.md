# DIY FFB Steering Wheel (Logitech Formula EX Rebuild) — v2.0.3

[![Release](https://img.shields.io/github/v/release/AleksanQ0709/FFB-Wheel-Uno?label=release)](https://github.com/AleksanQ0709/FFB-Wheel-Uno/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-lightgrey)

Переделка старого руля Logitech Formula EX (или любой самодельной базы) в полноценный **руль с Force Feedback и ходом 900°** на обычной **Arduino Uno / Nano (ATmega328P)**.

Готовые файлы — в разделе [Releases](../../releases/latest): `FFBWheelLauncher.exe` (панель + движок + прошивка одним файлом) и `FFBWheel-firmware-2.0.3.zip` (скетч для Arduino IDE / arduino-cli).

**Кратко про v2.0.3:** полностью переписанный движок FFB (все HID PID-отчёты + потоковый режим `Set Constant Force EBI=0`, которым шлют силу многие игры), новая прошивка с бинарным протоколом и панель управления с exe-сборкой. История изменений — [CHANGELOG.md](CHANGELOG.md).

```
firmware/FFBWheel/         прошивка Arduino (FFBWheel.ino + protocol.h)
engine/                    исходники C#-движка (PID-модель, серийный протокол, телеметрия)
launcher/                  исходники панели (Python, customtkinter) + version_info.txt
build.ps1                  сборка: движок → самотесты → прошивка → exe
```
Артефакты сборки (`dist/`, `build/`, `engine/bin`, `engine/obj`) в репозиторий не попадают — они лежат в Releases.

---

## Что нового в v2.0

### 1. Полноценный USB HID PID FFB
Движок разбирает **все** отчёты PID-протокола, которые шлёт игра (Windows DirectInput), и моделирует физику:

| Отчёт | Что обрабатывается |
|---|---|
| Set Effect | тип эффекта, длительность, start delay, gain эффекта, axes enable, direction X/Y |
| Envelope | attack level / attack time, fade level / fade time |
| Condition | весна (spring), демпфер (damper), инерция (inertia), трение (friction): CP offset, ±coefficient, ±saturation, dead band |
| Periodic | квадрат, синус, треугольник, пила вверх/вниз: magnitude, offset, period, phase |
| Constant Force | ±magnitude |
| Ramp Force | start / end, интерполяция по времени |
| Effect Operation | Start / Start Solo / Stop, loop count |
| Block Free | освобождение блока |
| Device Control | Enable/Disable actuators, Stop All, Device Reset, Pause/Continue |
| Device Gain | общий gain устройства |

Силы суммируются, ограничиваются и передаются в механику в тысячных долях (-1000…+1000).

### 2. Свои дополнительные эффекты поверх игры
- **Центральная пружина** — возврат руля к центру.
- **Демпфирование** — сопротивление скорости вращения.
- **Трение** — постоянное сопротивление движению.
- Плюс **общий gain 0–150 %**, **мёртвая зона силы**, **сглаживание силы**, **лимит мощности мотора** (ШИМ).

### 3. Инверсия FFB — только силы, не руля
- **Инверсия FFB** — переворачивает только направление силы. В разных играх знак может быть разным; ось руля при этом не меняется.
- **Инверсия оси руля** — отдельный переключатель.
- **Инверсия мотора** — аппаратная смена полярности/направления вращения.

### 4. Новая прошивка Arduino
- Бинарный протокол с CRC8, 500000 бод, кадры `SYNC | type | len | payload | crc`.
- Телеметрия **500 Гц**, сила от ПК до 1 кГц.
- **Сторожевой таймер**: нет кадров силы 300 мс → мотор выключается.
- Мотор включается только после запуска панели и получения данных от руля.
- Бесшумный ШИМ **31.4 кГц** (Timer1, phase-correct), ограничение ШИМ, компенсация трения (`min_pwm`).
- Программные упоры с настраиваемым gain.
- Команда центровки, рантайм-конфигурация (лимит хода, макс. ШИМ, инверсии, min PWM, gain упоров).
- Светодиод D13: горит ровно — связь есть и мотор включён, мигает — ожидание.

### 5. Панель управления (`FFBWheelLauncher.exe`)
- Запуск/остановка движка одной кнопкой, живой лог.
- Телеметрия: угол руля, сила FFB, газ/тормоз, активные эффекты, счётчик PID-отчётов.
- **Инверсия FFB**, сила, максимальная мощность, сглаживание, мёртвая зона.
- **Пружина / демпфирование / трение**, угол 180–1260°, импульсы на оборот, мёртвые зоны и инверсии осей и педалей.
- **Профили**: встроенные (Универсальный, BeamNG.drive, Assetto Corsa, iRacing, Euro Truck Simulator 2) + свои.
- Калибровка педалей, центровка руля, **тест-режим мотора** (ползунок -100…+100 %).
- Все настройки сохраняются в `wheel_settings.json` и подхватываются движком **на лету**, без перезапуска.

---

## Быстрый старт

1. Прошейте Arduino:
   - откройте `firmware/FFBWheel/FFBWheel.ino` в Arduino IDE;
   - плата Arduino Uno (или Nano), выберите COM-порт, «Загрузить».
2. Подключите Arduino по USB.
3. Запустите `dist/FFBWheelLauncher.exe` (от имени администратора — требуется для установки драйвера виртуального HID).
4. Нажмите **ЗАПУСТИТЬ**.
5. В игре выберите устройство **DIY Formula EX FFB** и назначьте оси:
   - Steering = **X**, Throttle = **Z**, Brake = **Rz** (как и раньше).
6. Если руль тянет «в другую сторону» — включите **Инверсия FFB**. Если наоборот не совпадают углы — **Инверсия оси руля**.

---

## Аппаратная часть

| Компонент | Подключение |
|---|---|
| Arduino Uno / Nano | USB → ПК |
| Энкодер (квадратурный, только канал A — прерывание) | A → D2, B → D4, VCC → 5V, GND → GND |
| Драйвер BTS7960 (HW-039) | RPWM → D9, LPWM → D10, R_EN → 5V, L_EN → 5V, B+ → +24В, B- → GND, M+/M- → мотор |
| Педаль газа (потенциометр) | +5V → 5V, GND → GND, сигнал → A0 |
| Педаль тормоза (потенциометр) | +5V → 5V, GND → GND, сигнал → A1 |
| Светодиод статуса | D13 (встроенный) |

Мотор — любой коллекторный с подходящим редуктором (дворники, стеклоподъёмник, сиденье и т.п.); при смене мотора направление вращения переключается в панели «Инвертировать направление мотора», а лимит мощности — ползунком «Максимальная мощность мотора».

Клеммы мотора зашунтируйте керамическим конденсатором 0.1 мкФ для гашения искр от щёток. Питание 24 В, минимум 5 А.

---

## Настройки (`wheel_settings.json`)

Файл лежит рядом с `FFBWheelLauncher.exe` (в `dist/`). Панель пишет его при каждом изменении; движок перечитывает его автоматически каждые 0.4 с.

| Ключ | По умолчанию | Описание |
|---|---|---|
| `port` | `"AUTO"` | COM-порт или `AUTO` (сканирование) |
| `ffb_invert` | `false` | инверсия только силы FFB |
| `ffb_gain_pct` | `100` | общая сила FFB, 0–150 % |
| `ffb_max_power_pct` | `80` | лимит ШИМ мотора, 5–100 % |
| `ffb_smoothing_ms` | `0` | сглаживание силы, 0–50 мс |
| `ffb_force_deadzone_pct` | `0` | мёртвая зона силы, 0–30 % |
| `pid_log_enabled` | `false` | писать все PID-отчёты игры в `logs/pid_*.log` (диагностика) |
| `extra_spring_pct` | `0` | доп. пружина, 0–100 % |
| `extra_damping_pct` | `0` | доп. демпфирование, 0–100 % |
| `extra_friction_pct` | `0` | доп. трение, 0–100 % |
| `rotation_deg` | `900` | угол руля, 180–1260° |
| `counts_per_rev` | `700` | импульсов энкодера на полный оборот руля (после редуктора) |
| `steering_invert` | `false` | инверсия оси руля |
| `steering_deadzone_pct` | `0` | мёртвая зона руля, 0–25 % |
| `steering_smoothing_ms` | `0` | сглаживание руля, 0–50 мс |
| `pedal_gas_min/max` | `150/950` | калибровка газа (АЦП 0–1023) |
| `pedal_brake_min/max` | `90/950` | калибровка тормоза |
| `pedal_gas_invert`, `pedal_brake_invert` | `false` | инверсия педалей |
| `motor_invert` | `false` | инверсия направления мотора (в прошивке) |
| `motor_min_pwm` | `35` | минимальный ШИМ (компенсация трения) |
| `soft_stop_kp` | `2.0` | жёсткость программных упоров, 0–2.55 |
| `auto_center_on_start` | `true` | центрировать руль при запуске |

---

## Сборка из исходников

Нужны: .NET SDK 10, Python 3.11+ с `customtkinter`, `pyserial`, `pyinstaller`.

```powershell
# всё одной командой: движок → самотесты (113 проверок) → проверка прошивки → exe лаунчера
powershell -ExecutionPolicy Bypass -File .\build.ps1
```
Скрипт создаёт `build\engine\FFBWheel.exe` (self-contained ~75 МБ) и `dist\FFBWheelLauncher.exe` (~45 МБ, `--uac-admin`). Альтернатива вручную:

```powershell
cd engine
dotnet publish FFBWheel.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o ..\build\engine
..\build\engine\FFBWheel.exe --selftest
cd ..
python -m PyInstaller --noconfirm --clean --onefile --windowed --uac-admin ^
  --name FFBWheelLauncher --distpath dist --workpath build\pyinstaller --specpath build ^
  --version-file launcher\version_info.txt ^
  --add-data "build\engine\FFBWheel.exe;engine" --add-data "firmware;firmware" ^
  --collect-all customtkinter launcher\launcher.py
```

Прошивка компилируется Arduino IDE или `arduino-cli compile --fqbn arduino:avr:uno firmware/FFBWheel` (занимает ~5.4 КБ flash, 240 байт RAM).

Запуск движка отдельно (для отладки):

```powershell
build\engine\FFBWheel.exe --settings path\to\wheel_settings.json --port AUTO      # с виртуальным HID
build\engine\FFBWheel.exe --no-hid --settings path\to\wheel_settings.json          # без установки драйвера HID
build\engine\FFBWheel.exe --selftest                                               # самотесты
```

---

## Протокол Arduino ↔ ПК

Исходник: `firmware/FFBWheel/protocol.h`. Кадр: `SYNC0 SYNC1 | type | len | payload[len] | crc8`. CRC8 — полином `0x07` по полям `type, len, payload`.

| Направление | type | payload |
|---|---|---|
| ПК → плата | `0x01` FORCE | `int16 force (-1000…1000)`, `uint8 enable`, `uint8 seq` |
| ПК → плата | `0x02` CONFIG | `int32 limitCounts`, `uint16 maxPwm`, `uint8 motorInvert`, `uint8 encoderInvert`, `uint8 minPwm`, `uint8 stopKp100`, `uint16 reserved` |
| ПК → плата | `0x03` COMMAND | `uint8 cmd` (1 центр, 2 вкл. мотор, 3 выкл. мотор, 4 запрос info) |
| Плата → ПК | `0x81` STATE | `int32 offset`, `uint16 gas`, `uint16 brake`, `uint8 status` (bit0 мотор, bit1 команда активна) |
| Плата → ПК | `0x82` INFO | `uint8 proto`, `uint8 maj`, `uint8 min`, `uint8 caps` |

UDP-интерфейс движка: `127.0.0.1:46000` — телеметрия (JSON, 20 Гц), `127.0.0.1:46001` — управление (`{"cmd":"center"}`, `{"cmd":"test_force","value":0.5}`, `{"cmd":"shutdown"}`).

---

## Безопасность

- Мотор выдаёт серьёзный момент — **прикрутите корпус к столу струбцинами**.
- Держите большие пальцы снаружи обода, а не внутри.
- На первых тестах используйте ползунок «Максимальная мощность мотора» и тест-режим на малых значениях.
- Провода не должны зажиматься при вращении.
- Движок выключает мотор за 300 мс при потере данных и при остановке движка (5 команд «стоп» + disable).
- Не подавайте на мотор напряжение выше допустимого для вашего драйвера и мотора.

---

## Совместимость с играми

- **Полный PID-режим**: игры, которые создают эффекты через DirectInput (`Set Effect` + `Effect Operation Start`), — BeamNG.drive, Assetto Corsa, iRacing, ETS2 и др. Обрабатываются Constant, Ramp, периодические (Sine/Square/Triangle/Saw), условия (Spring/Damper/Inertia/Friction), конверты, gain, Device Control.
- **Потоковый режим**: часть игр шлёт только `Set Constant Force` с EBI=0, не создавая блок эффекта (так делает, например, игра автора). Движок воспринимает каждый такой кадр как текущую силу — как исходная прошивка v1. Если при этом приходит и полноценный блок эффектов, он имеет приоритет.
- Если в игре включена «обратная связь» в настройках управления — сила идёт; если руль тянет не в ту сторону, включите «Инверсия FFB».

## Известные ограничения

- Задержка: цепочка Arduino (2 мс) → UDP → HID, суммарно порядка 5–10 мс; для iRacing/ACC предпочтительна плата с нативным USB HID (Pro Micro, RP2040, STM32).
- Пружина/демпфер/инерция/трение — реализованы как условия PID; корректность зависит от того, насколько игра шлёт condition-эффекты; для игр без них есть дополнительные эффекты в панели.
- 3D-печатные шестерни дают небольшой люфт в центре.
- HIDMaestro требует прав администратора и установки драйвера при первом запуске.
- Сборка x64, Windows 10/11.

---

## Лицензия

MIT. Copyright (c) 2026 AleksanQ0709.
