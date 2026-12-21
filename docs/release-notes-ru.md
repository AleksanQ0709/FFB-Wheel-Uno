# DIY Formula EX FFB v{{VERSION}}

Переделка руля Logitech Formula EX (или любой самодельной базы) в руль с Force Feedback на Arduino Uno / Nano.

## Файлы релиза

- **FFBWheelLauncher.exe** — панель управления + движок FFB + исходники прошивки в одном файле (~45 МБ). Запускать от имени администратора.
- **FFBWheel-firmware-{{VERSION}}.zip** — прошивка Arduino (папка `FFBWheel` с `FFBWheel.ino` и `protocol.h`). Распакуйте и откройте `FFBWheel.ino` в Arduino IDE.
- **SHA256SUMS.txt** — контрольные суммы файлов.

## Что в этой версии

- **Полный движок USB HID PID FFB**: Set Effect, Envelope (attack/fade), Condition (spring / damper / inertia / friction), Periodic (square / sine / triangle / saw), Constant Force, Ramp Force, Effect Operation (Start / Start Solo / Stop, циклы), Block Free, Device Control (Enable/Disable actuators, Stop All, Reset, Pause/Continue), Device Gain.
- **Потоковый режим 0x15 (EBI=0)** — как в исходной версии проекта: игры, которые шлют только `Set Constant Force` без создания блока эффекта, работают.
- **Инверсия FFB** — только силы, ось руля не меняется; отдельно инверсия оси руля и инверсия мотора.
- **Доп. эффекты**: центральная пружина, демпфирование, трение; gain 0–150 %, сглаживание силы, мёртвые зоны.
- **Прошивка v2.0**: бинарный протокол с CRC8 на 500000 бод, телеметрия 500 Гц, сторожевой таймер 300 мс, бесшумный ШИМ 31.4 кГц, программные упоры, конфигурация на лету.
- **Панель**: телеметрия, профили, калибровка педалей, тест-режим мотора, сырой PID-лог для диагностики.

Подробности — в [CHANGELOG.md](https://github.com/AleksanQ0709/FFB-Wheel-Uno/blob/main/CHANGELOG.md).

## Установка

1. Прошейте Arduino Uno / Nano скетчем из `FFBWheel-firmware-{{VERSION}}.zip` (Arduino IDE → плата Arduino Uno → «Загрузить»).
2. Подключите Arduino по USB.
3. Запустите `FFBWheelLauncher.exe` от имени администратора и нажмите **ЗАПУСТИТЬ**.
4. В игре выберите устройство **DIY Formula EX FFB**: Steering = X, Throttle = Z, Brake = Rz.
5. Если сила идёт в обратную сторону — включите «Инверсия FFB».

## Проверено

- `FFBWheel.exe --selftest`: 113/113 PASS.
- Прошивка: `arduino-cli compile --fqbn arduino:avr:uno firmware/FFBWheel` — 5432 байт flash (16 %), 240 байт RAM (11 %).
- Лаунчер: frozen selfcheck — OK.
