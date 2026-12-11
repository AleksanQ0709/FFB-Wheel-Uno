🇷🇺 [Русская версия этого README](README.md)
\# 🏎️ DIY FFB Steering Wheel (Logitech Formula EX Rebuild)
A project dedicated to rebuilding an old Logitech Formula EX wheel into a fully-fledged \*\*900-degree Force Feedback\*\* steering wheel based on a standard Arduino Uno (or Nano).
Unlike most projects that require STM32 or Arduino Pro Micro boards, this project uses \*\*HIDMaestro\*\* and a software wrapper (C# + Python) to achieve full DirectInput FFB on the most affordable Arduino Uno!
\## ✨ Project Features
\* \*\*Wheel Rotation:\*\* 900 degrees (2.5 turns).
\* \*\*Precision:\*\* \~0.5 degrees per step (700 pulses per steering wheel revolution).
\* \*\*Torque:\*\* \~5.5 – 7.8 Nm (comparable to entry-level Direct Drive bases).
\*  *\*Silent PWM:\*\* Frequency increased to 31.4 kHz (ultrasound), so the motor doesn't whine.
\* \*\*Soft-Stops:\*\* Arduino prevents the wheel from rotating beyond 900 degrees.
\* \*\*Stiction Compensation:\*\* Amplification of weak signals (bumps, road texture).
\* \*\*Ready-to-use UI:\*\* A convenient Launcher to start everything with one click.
\---
\## 🛠️ Hardware
\##  Required Components:
1\. \*\*Brain:\*\* Arduino Uno or Nano (ATmega328P).
2\. \*\*Motor:\*\* Automotive motor (wiper/heater blower) with a built-in gearbox. \*Drill motors without a gearbox are too fast and weak at low RPMs.\*
3\. \*\*Driver:\*\* HW-039 (BTS7960) rated for 43A.
4\. \*\*Encoder:\*\* 5-pin optical encoder from an old printer.
5\. \*\*Gears:\*\* 3D-printed (Module 0.8: wheel gear \~113 teeth, encoder gear 11-12 teeth). This provides a gear ratio for high precision.
6\. \*\*Power Supply:\*\* 24V switching power supply (minimum 5A).
7\. \*\*Pedals:\*\* Stock Logitech potentiometers.
\### 🔌 Pinout
\*\*Encoder:\*\*
\* `VCC` -> 5V
\* `GND` -> GND
\* `A` -> \*\*D2\*\* (INT0)
\* `B` -> \*\*D4\*\* (Moved from D3 to avoid conflicts)
\*(Note: some encoders may require a 100 Ohm resistor on the VCC line for initial testing).\*
\*\*Driver HW-039 (BTS7960):\*\*
\* `VCC` -> 5V
\* `GND` -> GND
\* `R\_EN` -> 5V (Obligatory! Otherwise, the motor won't spin)
\* `L\_EN` -> 5V (Obligatory!)
\* `RPWM` -> \*\*D9\*\*
\* `LPWM` -> \*\*D10\*\*
\* `B+` -> +24V (Power Supply)
\* `B-` -> GND (Power Supply)
\* `M+` / `M-` -> Motor terminals

\*\*Pedals (Potentiometers):\*\*
\* `+5V` -> 5V
\* `GND` -> GND
\* `Throttle` -> \*\*A0\*\*
\* `Brake` -> \*\*A1\*\*


\---
\## 💻 Software Architecture
Sine the Arduino Uno cannot natively act as an HID device with FFB, a three-tier system is used:
1\. \*\*Arduino Firmware (C++):\*\* Reads the encoder and pedals. Receives FFB force commands via Serial. Controls the driver (with silent PWM and Soft-Stop).
2\. \*\*Python Bridge:\*\* The `wheel\_serial\_udp.py` script reads data from the COM port, sends it via UDP, receives FFB commands from C#, and writes them back to Serial. The `launcher.py` script is the GUI.
3\. \*\*HIDMaestro (C#):\*\* The `Program.cs` creates a virtual joystick in Windows called `DIY Formula EX FFB`. It intercepts DirectInput FFB from games (BeamNG, Assetto Corsa, etc.) and passes them to Python.


\---
\## 🚀 How to Run
\### 1. Arduino Preparation

\* Open the `wheel\_sensor\_only.ino` sketch in Arduino IDE.

\* Upload it to the board. \*\*Close the Arduino IDE\*\* (it must not occupy the COM port).



\### 2. Compiling the C# Engine
\* Install the .NET SDK (if not installed).
\* In the `windows` folder, open a terminal and run:
&#x20; ```bash
&#x20; dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
Rename the generated windows.exe file to FFB\_Wheel.exe and copy it to the project root.



3\. Building the Launcher (UI)
Install the libraries: pip install customtkinter pyserial pyinstaller
Build the executable:
bash
pyinstaller --onefile --noconsole --uac-admin --collect-all customtkinter launcher.py
Take the ready launcher.exe from the dist folder.

4\. Launch
Run launcher.exe (as Administrator).
Select your Arduino COM port.
Click "ЗАПУСТИТЬ СИСТЕМУ" (START SYSTEM)
In games (e.g., BeamNG), assign axes: Steering = X, Throttle = Z, Brake = Rz.
Crucial: In the game settings, set Smoothing to 0, otherwise, you won't feel the road bumps!

⚠️ SAFETY PRECAUTIONS

WARNING! The motor produces up to 7-8 Nm of torque. This is the level of serious Direct Drive wheels.
During a crash in-game, the wheel can snap violently. Keep your thumbs outside the rim, not hooked inside.
Hold the wheel with both hands during initial tests.
Make sure no wires are pinched during rotation.
Always clamp the wheel base firmly to the table, otherwise, it will fly away.
Motor terminals must be shunted with a ceramic capacitor (0.1 uF) to suppress brush sparks.

📝 Known Limitations

Input-output latency is around 10-20 ms (due to the Python/C# wrapper).
Slight center backlash due to 3D-printed gears (can be fixed with tighter prints or a spring-loaded encoder mount)
Future upgrade: Migrate to an Arduino Pro Micro to eliminate the C# and Python layers (native HID).

📜 License

This project is open for non-commercial use. The author is not responsible for broken fingers, burned drivers, or broken desks.

