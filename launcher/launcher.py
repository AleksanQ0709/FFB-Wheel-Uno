"""
DIY Formula EX FFB — launcher / settings panel.

Starts and supervises FFBWheel.exe (the engine that creates the virtual FFB
joystick and talks to the Arduino), edits wheel_settings.json (live reloaded
by the engine) and shows live telemetry.

Run:   python launcher.py
Build: pyinstaller --noconfirm --clean --onefile --windowed --uac-admin ...
"""

from __future__ import annotations

import ctypes
import json
import os
import queue
import socket
import subprocess
import sys
import threading
import time
from pathlib import Path
from typing import Any

import customtkinter as ctk
from tkinter import messagebox, simpledialog

try:
    from serial.tools import list_ports
except Exception:  # pragma: no cover
    list_ports = None

APP_NAME = "DIY Formula EX FFB — панель управления"
VERSION = "2.0.3"
TELEMETRY_PORT = 46000
CONTROL_PORT = 46001
CREATE_NO_WINDOW = 0x08000000 if os.name == "nt" else 0

# --------------------------------------------------------------------------- settings

DEFAULTS: dict[str, Any] = {
    "version": 2,
    "port": "AUTO",
    # force feedback
    "ffb_invert": False,
    "ffb_gain_pct": 100,
    "ffb_max_power_pct": 80,
    "ffb_smoothing_ms": 0,
    "ffb_force_deadzone_pct": 0,
    "pid_log_enabled": False,
    # extra user effects
    "extra_spring_pct": 0,
    "extra_damping_pct": 0,
    "extra_friction_pct": 0,
    # steering
    "rotation_deg": 900,
    "counts_per_rev": 700,
    "steering_invert": False,
    "steering_deadzone_pct": 0,
    "steering_smoothing_ms": 0,
    # pedals
    "pedal_gas_min": 150,
    "pedal_gas_max": 950,
    "pedal_brake_min": 90,
    "pedal_brake_max": 950,
    "pedal_gas_invert": False,
    "pedal_brake_invert": False,
    # motor
    "motor_invert": False,
    "motor_min_pwm": 35,
    "soft_stop_kp": 2.0,
    "auto_center_on_start": True,
}

RANGES: dict[str, tuple[float, float]] = {
    "ffb_gain_pct": (0, 150),
    "ffb_max_power_pct": (5, 100),
    "ffb_smoothing_ms": (0, 50),
    "ffb_force_deadzone_pct": (0, 30),
    "extra_spring_pct": (0, 100),
    "extra_damping_pct": (0, 100),
    "extra_friction_pct": (0, 100),
    "rotation_deg": (180, 1260),
    "counts_per_rev": (32, 20000),
    "steering_deadzone_pct": (0, 25),
    "steering_smoothing_ms": (0, 50),
    "pedal_gas_min": (0, 1023),
    "pedal_gas_max": (0, 1023),
    "pedal_brake_min": (0, 1023),
    "pedal_brake_max": (0, 1023),
    "motor_min_pwm": (0, 120),
    "soft_stop_kp": (0.0, 2.55),
}

PROFILE_KEYS = [
    "ffb_invert", "ffb_gain_pct", "ffb_max_power_pct", "ffb_smoothing_ms",
    "ffb_force_deadzone_pct", "extra_spring_pct", "extra_damping_pct",
    "extra_friction_pct", "steering_deadzone_pct", "steering_smoothing_ms",
]

BUILTIN_PROFILES: dict[str, dict[str, Any]] = {
    "Универсальный": {
        "ffb_invert": False, "ffb_gain_pct": 100, "ffb_max_power_pct": 80,
        "ffb_smoothing_ms": 0, "ffb_force_deadzone_pct": 0,
        "extra_spring_pct": 0, "extra_damping_pct": 0, "extra_friction_pct": 0,
        "steering_deadzone_pct": 0, "steering_smoothing_ms": 0,
    },
    "BeamNG.drive": {
        "ffb_invert": False, "ffb_gain_pct": 100, "ffb_max_power_pct": 80,
        "ffb_smoothing_ms": 2, "ffb_force_deadzone_pct": 0,
        "extra_spring_pct": 0, "extra_damping_pct": 5, "extra_friction_pct": 0,
        "steering_deadzone_pct": 0, "steering_smoothing_ms": 0,
    },
    "Assetto Corsa": {
        "ffb_invert": False, "ffb_gain_pct": 90, "ffb_max_power_pct": 80,
        "ffb_smoothing_ms": 0, "ffb_force_deadzone_pct": 0,
        "extra_spring_pct": 0, "extra_damping_pct": 0, "extra_friction_pct": 0,
        "steering_deadzone_pct": 0, "steering_smoothing_ms": 0,
    },
    "iRacing": {
        "ffb_invert": False, "ffb_gain_pct": 100, "ffb_max_power_pct": 85,
        "ffb_smoothing_ms": 0, "ffb_force_deadzone_pct": 0,
        "extra_spring_pct": 0, "extra_damping_pct": 0, "extra_friction_pct": 0,
        "steering_deadzone_pct": 0, "steering_smoothing_ms": 0,
    },
    "Euro Truck Simulator 2": {
        "ffb_invert": False, "ffb_gain_pct": 80, "ffb_max_power_pct": 70,
        "ffb_smoothing_ms": 5, "ffb_force_deadzone_pct": 0,
        "extra_spring_pct": 15, "extra_damping_pct": 15, "extra_friction_pct": 0,
        "steering_deadzone_pct": 0, "steering_smoothing_ms": 0,
    },
}


def clamp_value(key: str, value: Any) -> Any:
    default = DEFAULTS[key]
    if isinstance(default, bool):
        return bool(value)
    if isinstance(default, str):
        return str(value)
    lo, hi = RANGES.get(key, (None, None))
    try:
        num = float(value)
    except (TypeError, ValueError):
        num = float(default)
    if lo is not None:
        num = max(lo, min(hi, num))
    if isinstance(default, int):
        return int(round(num))
    return round(num, 2)


def sanitize_settings(raw: dict[str, Any]) -> dict[str, Any]:
    out = dict(DEFAULTS)
    for key, default in DEFAULTS.items():
        if key in ("port", "version"):
            continue
        if key in raw:
            out[key] = clamp_value(key, raw[key])
    out["port"] = str(raw.get("port", "AUTO") or "AUTO").strip() or "AUTO"
    out["version"] = 2
    if out["pedal_gas_max"] <= out["pedal_gas_min"]:
        out["pedal_gas_max"] = min(1023, out["pedal_gas_min"] + 1)
    if out["pedal_brake_max"] <= out["pedal_brake_min"]:
        out["pedal_brake_max"] = min(1023, out["pedal_brake_min"] + 1)
    profiles = raw.get("profiles")
    if isinstance(profiles, dict):
        clean: dict[str, dict[str, Any]] = {}
        for name, prof in profiles.items():
            if isinstance(prof, dict) and isinstance(name, str) and name.strip():
                clean[name.strip()] = {k: clamp_value(k, v) for k, v in prof.items() if k in PROFILE_KEYS}
        out["profiles"] = clean
    return out


# --------------------------------------------------------------------------- paths


def app_dir() -> Path:
    if getattr(sys, "frozen", False):
        return Path(sys.executable).resolve().parent
    return Path(__file__).resolve().parent


def resource_dir() -> Path:
    if getattr(sys, "frozen", False):
        return Path(getattr(sys, "_MEIPASS", Path(sys.executable).resolve().parent))
    return Path(__file__).resolve().parent.parent


def settings_path() -> Path:
    return app_dir() / "wheel_settings.json"


def logs_dir() -> Path:
    return app_dir() / "logs"


def firmware_dir() -> Path:
    return resource_dir() / "firmware"


def find_engine_exe() -> Path | None:
    env = os.environ.get("FFBWHEEL_ENGINE")
    candidates: list[Path] = []
    if env:
        candidates.append(Path(env))
    if getattr(sys, "frozen", False):
        candidates.append(resource_dir() / "engine" / "FFBWheel.exe")
    else:
        candidates += [
            resource_dir() / "build" / "engine" / "FFBWheel.exe",
            resource_dir() / "engine" / "bin" / "publish" / "FFBWheel.exe",
        ]
    for candidate in candidates:
        if candidate.is_file():
            return candidate
    return None


def is_admin() -> bool:
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return True


# --------------------------------------------------------------------------- launcher app


class LauncherApp(ctk.CTk):
    def __init__(self) -> None:
        ctk.set_appearance_mode("dark")
        ctk.set_default_color_theme("blue")
        super().__init__()

        self.title(f"{APP_NAME}  v{VERSION}")
        self.geometry("1120x860")
        self.minsize(1000, 760)

        self.settings_file = settings_path()
        self.settings: dict[str, Any] = self._load_settings()
        self.proc: subprocess.Popen[str] | None = None
        self.last_telemetry: dict[str, Any] = {}
        self._log_queue: queue.Queue[str] = queue.Queue()
        self._stop_event = threading.Event()
        self._loading = True
        self._save_after_id: str | None = None
        self._engine_stopping = False
        self._test_active = False
        self._test_value = 0.0

        self._slider_widgets: dict[str, tuple[ctk.CTkSlider, ctk.CTkLabel, str]] = {}
        self._switch_widgets: dict[str, ctk.CTkSwitch] = {}
        self._entry_widgets: dict[str, ctk.CTkEntry] = {}

        self._build_ui()
        self._loading = False
        self._refresh_all_widgets()
        self._refresh_ports()
        self.protocol("WM_DELETE_WINDOW", self._on_close)

        threading.Thread(target=self._telemetry_loop, daemon=True).start()
        self.after(200, self._tick)

    # ------------------------------------------------------------------ settings io

    def _load_settings(self) -> dict[str, Any]:
        raw: dict[str, Any] = {}
        if self.settings_file.exists():
            try:
                raw = json.loads(self.settings_file.read_text(encoding="utf-8"))
            except (OSError, ValueError):
                raw = {}
        return sanitize_settings(raw)

    def _schedule_save(self) -> None:
        if self._save_after_id is not None:
            try:
                self.after_cancel(self._save_after_id)
            except Exception:
                pass
        self._save_after_id = self.after(300, self._save_now)

    def _save_now(self) -> None:
        self._save_after_id = None
        try:
            self.settings_file.parent.mkdir(parents=True, exist_ok=True)
            tmp = self.settings_file.with_suffix(".json.tmp")
            tmp.write_text(json.dumps(self.settings, ensure_ascii=False, indent=2), encoding="utf-8")
            os.replace(tmp, self.settings_file)
        except OSError as exc:
            self._append_log(f"Не удалось сохранить настройки: {exc}")

    # ------------------------------------------------------------------ widgets

    def _make_slider(self, parent: ctk.CTkBaseClass, key: str, label: str, lo: float, hi: float,
                     steps: int, fmt: str) -> ctk.CTkSlider:
        row = ctk.CTkFrame(parent, fg_color="transparent")
        row.pack(fill="x", pady=4)
        ctk.CTkLabel(row, text=label, width=320, anchor="w").pack(side="left", padx=(4, 6))
        value_label = ctk.CTkLabel(row, text="", width=90, anchor="e")
        value_label.pack(side="right", padx=(6, 4))
        slider = ctk.CTkSlider(row, from_=lo, to=hi, number_of_steps=max(1, steps),
                               command=lambda v, k=key: self._on_slider(k, v))
        slider.pack(side="left", fill="x", expand=True, padx=(0, 4))
        self._slider_widgets[key] = (slider, value_label, fmt)
        return slider

    def _make_switch(self, parent: ctk.CTkBaseClass, key: str, label: str) -> ctk.CTkSwitch:
        sw = ctk.CTkSwitch(parent, text=label, command=lambda k=key: self._on_switch(k))
        sw.pack(anchor="w", padx=4, pady=5)
        self._switch_widgets[key] = sw
        return sw

    def _section(self, parent: ctk.CTkBaseClass, title: str) -> None:
        ctk.CTkLabel(parent, text=title, font=ctk.CTkFont(size=14, weight="bold"),
                     anchor="w").pack(fill="x", padx=4, pady=(14, 2))
        ctk.CTkFrame(parent, height=2, fg_color=("#3a3a3a", "#3a3a3a")).pack(fill="x", padx=4, pady=(0, 4))

    def _hint(self, parent: ctk.CTkBaseClass, text: str) -> None:
        ctk.CTkLabel(parent, text=text, anchor="w", justify="left", wraplength=640,
                     text_color=("#9a9a9a", "#9a9a9a"), font=ctk.CTkFont(size=12)).pack(fill="x", padx=4, pady=(2, 6))

    def _make_entry(self, parent: ctk.CTkBaseClass, key: str, label: str, width: int = 110) -> ctk.CTkEntry:
        row = ctk.CTkFrame(parent, fg_color="transparent")
        row.pack(fill="x", pady=4)
        ctk.CTkLabel(row, text=label, width=320, anchor="w").pack(side="left", padx=(4, 6))
        entry = ctk.CTkEntry(row, width=width)
        entry.pack(side="left")
        entry.bind("<Return>", lambda _e, k=key: self._on_entry(k))
        entry.bind("<FocusOut>", lambda _e, k=key: self._on_entry(k))
        self._entry_widgets[key] = entry
        return entry

    def _on_slider(self, key: str, value: float) -> None:
        if self._loading:
            return
        self.settings[key] = clamp_value(key, value)
        self._refresh_slider_label(key)
        self._schedule_save()

    def _on_switch(self, key: str) -> None:
        if self._loading:
            return
        self.settings[key] = bool(self._switch_widgets[key].get())
        self._schedule_save()

    def _on_entry(self, key: str) -> None:
        if self._loading:
            return
        entry = self._entry_widgets[key]
        try:
            value = int(float(entry.get().replace(",", ".")))
        except ValueError:
            value = self.settings[key]
        value = clamp_value(key, value)
        self.settings[key] = value
        entry.delete(0, "end")
        entry.insert(0, str(value))
        self._schedule_save()

    def _refresh_slider_label(self, key: str) -> None:
        slider, label, fmt = self._slider_widgets[key]
        label.configure(text=fmt.format(self.settings[key]))

    def _refresh_all_widgets(self) -> None:
        self._loading = True
        try:
            for key, (slider, label, fmt) in self._slider_widgets.items():
                slider.set(float(self.settings[key]))
                label.configure(text=fmt.format(self.settings[key]))
            for key, switch in self._switch_widgets.items():
                if self.settings[key]:
                    switch.select()
                else:
                    switch.deselect()
            for key, entry in self._entry_widgets.items():
                entry.delete(0, "end")
                entry.insert(0, str(self.settings[key]))
        finally:
            self._loading = False

    # ------------------------------------------------------------------ UI

    def _build_ui(self) -> None:
        self.grid_columnconfigure(0, weight=0, minsize=350)
        self.grid_columnconfigure(1, weight=1)
        self.grid_rowconfigure(1, weight=1)

        # header ---------------------------------------------------------
        header = ctk.CTkFrame(self, fg_color="transparent")
        header.grid(row=0, column=0, columnspan=2, sticky="ew", padx=14, pady=(10, 4))
        ctk.CTkLabel(header, text="DIY FORMULA EX FFB", font=ctk.CTkFont(size=22, weight="bold")).pack(side="left")
        ctk.CTkLabel(header, text=f"  панель управления · v{VERSION}", text_color="#8a8a8a").pack(side="left", padx=(4, 0))
        admin_ok = is_admin()
        badge = ctk.CTkLabel(
            header,
            text="права администратора: есть" if admin_ok else "внимание: запущено без прав администратора",
            text_color="#22c55e" if admin_ok else "#f59e0b",
            font=ctk.CTkFont(size=12, weight="bold"),
        )
        badge.pack(side="right")

        # left column: connection + telemetry + motor test ---------------
        left = ctk.CTkFrame(self)
        left.grid(row=1, column=0, sticky="nsw", padx=(14, 7), pady=(4, 4))

        self._section(left, "Подключение")
        port_row = ctk.CTkFrame(left, fg_color="transparent")
        port_row.pack(fill="x", padx=4, pady=4)
        ctk.CTkLabel(port_row, text="COM-порт").pack(side="left")
        self.port_var = ctk.StringVar(value=self.settings["port"])
        self.port_combo = ctk.CTkComboBox(port_row, values=["AUTO"], width=150, variable=self.port_var,
                                          command=self._on_port_change)
        self.port_combo.pack(side="left", padx=6)
        ctk.CTkButton(port_row, text="Обновить", width=82, command=self._refresh_ports).pack(side="left")

        self.start_button = ctk.CTkButton(left, text="ЗАПУСТИТЬ", height=42,
                                          font=ctk.CTkFont(size=15, weight="bold"), command=self._toggle_engine)
        self.start_button.pack(fill="x", padx=4, pady=(8, 4))
        self.status_label = ctk.CTkLabel(left, text="Движок остановлен", text_color="#9a9a9a", anchor="w")
        self.status_label.pack(fill="x", padx=4)

        self._section(left, "Телеметрия")
        self.angle_label = ctk.CTkLabel(left, text="0.0°", font=ctk.CTkFont(size=34, weight="bold"))
        self.angle_label.pack(pady=(2, 0))
        self.link_label = ctk.CTkLabel(left, text="руль: нет связи", text_color="#9a9a9a")
        self.link_label.pack(pady=(0, 6))

        self.force_bar, self.force_value = self._make_bar(left, "Сила FFB")
        self.gas_bar, self.gas_value = self._make_bar(left, "Газ")
        self.brake_bar, self.brake_value = self._make_bar(left, "Тормоз")

        self.effects_label = ctk.CTkLabel(left, text="Эффекты: —", anchor="w", justify="left",
                                          wraplength=310, text_color="#b0b0b0")
        self.effects_label.pack(fill="x", padx=6, pady=(8, 2))
        self.reports_label = ctk.CTkLabel(left, text="PID-отчётов: 0", anchor="w", text_color="#8a8a8a")
        self.reports_label.pack(fill="x", padx=6)

        self._section(left, "Проверка мотора")
        self.test_switch = ctk.CTkSwitch(left, text="Тест-режим (руль слушается ползунка)", command=self._on_test_switch)
        self.test_switch.pack(anchor="w", padx=4, pady=2)
        test_row = ctk.CTkFrame(left, fg_color="transparent")
        test_row.pack(fill="x", padx=4, pady=4)
        self.test_value = ctk.CTkLabel(test_row, text="0 %", width=64, anchor="e")
        self.test_value.pack(side="right")
        self.test_slider = ctk.CTkSlider(test_row, from_=-100, to=100, number_of_steps=200, command=self._on_test_slider)
        self.test_slider.set(0)
        self.test_slider.pack(side="left", fill="x", expand=True, padx=(0, 6))

        # right column: tabs ---------------------------------------------
        right = ctk.CTkFrame(self, fg_color="transparent")
        right.grid(row=1, column=1, sticky="nsew", padx=(7, 14), pady=(4, 4))
        right.grid_rowconfigure(0, weight=1)
        right.grid_columnconfigure(0, weight=1)

        self.tabs = ctk.CTkTabview(right)
        self.tabs.grid(row=0, column=0, sticky="nsew")
        for name in ("Обратная связь", "Руль и педали", "Эффекты", "Профили", "Прошивка"):
            self.tabs.add(name)

        self._build_tab_ffb(self.tabs.tab("Обратная связь"))
        self._build_tab_steering(self.tabs.tab("Руль и педали"))
        self._build_tab_effects(self.tabs.tab("Эффекты"))
        self._build_tab_profiles(self.tabs.tab("Профили"))
        self._build_tab_firmware(self.tabs.tab("Прошивка"))

        # bottom: log ----------------------------------------------------
        log_frame = ctk.CTkFrame(self, height=112)
        log_frame.grid(row=2, column=0, columnspan=2, sticky="ew", padx=14, pady=(0, 10))
        log_frame.grid_columnconfigure(0, weight=1)
        self.log_box = ctk.CTkTextbox(log_frame, height=96, font=ctk.CTkFont(family="Consolas", size=11),
                                      text_color="#b8b8b8")
        self.log_box.grid(row=0, column=0, sticky="ew", padx=6, pady=6)
        self.log_box.configure(state="disabled")

    def _make_bar(self, parent: ctk.CTkBaseClass, title: str) -> tuple[ctk.CTkProgressBar, ctk.CTkLabel]:
        row = ctk.CTkFrame(parent, fg_color="transparent")
        row.pack(fill="x", padx=6, pady=3)
        ctk.CTkLabel(row, text=title, width=70, anchor="w").pack(side="left")
        bar = ctk.CTkProgressBar(row, height=10)
        bar.set(0)
        bar.pack(side="left", fill="x", expand=True, padx=6)
        value = ctk.CTkLabel(row, text="0 %", width=62, anchor="e")
        value.pack(side="right")
        return bar, value

    def _build_tab_ffb(self, tab: ctk.CTkFrame) -> None:
        body = ctk.CTkScrollableFrame(tab, fg_color="transparent")
        body.pack(fill="both", expand=True)

        self._make_switch(body, "ffb_invert", "Инверсия FFB (меняет только направление силы, руль остаётся как есть)")
        self._hint(body, "В разных играх знак силы может быть разным: если руль тянет в сторону вместо сопротивления — включите инверсию. На ось руля эта опция не влияет.")
        self._make_slider(body, "ffb_gain_pct", "Общая сила FFB", 0, 150, 150, "{:.0f} %")
        self._make_slider(body, "ffb_max_power_pct", "Максимальная мощность мотора (ШИМ)", 5, 100, 95, "{:.0f} %")
        self._make_slider(body, "ffb_smoothing_ms", "Сглаживание силы", 0, 50, 50, "{:.0f} мс")
        self._make_slider(body, "ffb_force_deadzone_pct", "Мёртвая зона силы (мелкие сигналы игнорируются)", 0, 30, 30, "{:.0f} %")
        self._make_switch(body, "pid_log_enabled", "Писать PID-лог (logs/pid_*.log — все отчёты игры в файл, для диагностики)")

        self._section(body, "Аппаратная часть")
        self._make_switch(body, "motor_invert", "Инвертировать направление вращения мотора (смена полярности)")
        self._make_slider(body, "motor_min_pwm", "Минимальный ШИМ (компенсация трения в редукторе)", 0, 120, 120, "{:.0f}")
        self._make_slider(body, "soft_stop_kp", "Жёсткость программных упоров", 0.0, 2.55, 51, "{:.2f}")
        self._make_switch(body, "auto_center_on_start", "Автоматически центрировать руль при запуске")
        row = ctk.CTkFrame(body, fg_color="transparent")
        row.pack(fill="x", pady=(8, 2))
        ctk.CTkButton(row, text="Центрировать руль сейчас", command=self._center_wheel).pack(side="left", padx=4)
        ctk.CTkButton(row, text="Открыть папку PID-логов", command=self._open_logs_folder).pack(side="left", padx=4)

    def _build_tab_steering(self, tab: ctk.CTkFrame) -> None:
        body = ctk.CTkScrollableFrame(tab, fg_color="transparent")
        body.pack(fill="both", expand=True)

        self._section(body, "Руль")
        self._make_slider(body, "rotation_deg", "Угол поворота руля", 180, 1260, 36, "{:.0f}°")
        self._make_entry(body, "counts_per_rev", "Импульсов энкодера на полный оборот руля (после редуктора)")
        self._hint(body, "Если угол на экране не совпадает с реальным — измените «импульсов на оборот». Например: энкодер 600 имп/об и редуктор 1:1 → 600; повышающая передача 2:1 → 1200.")
        self._make_switch(body, "steering_invert", "Инвертировать ось руля (X)")
        self._make_slider(body, "steering_deadzone_pct", "Мёртвая зона руля", 0, 25, 25, "{:.0f} %")
        self._make_slider(body, "steering_smoothing_ms", "Сглаживание руля", 0, 50, 50, "{:.0f} мс")

        self._section(body, "Педали")
        self._hint(body, "Калибровка: нажмите педаль до упора и выставьте максимум чуть ниже показанного значения, отпустите и выставьте минимум. Значения — в отсчётах АЦП Arduino (0…1023).")
        self._make_slider(body, "pedal_gas_min", "Газ — минимум", 0, 1023, 102, "{:.0f}")
        self._make_slider(body, "pedal_gas_max", "Газ — максимум", 0, 1023, 102, "{:.0f}")
        self._make_switch(body, "pedal_gas_invert", "Инвертировать педаль газа")
        self._make_slider(body, "pedal_brake_min", "Тормоз — минимум", 0, 1023, 102, "{:.0f}")
        self._make_slider(body, "pedal_brake_max", "Тормоз — максимум", 0, 1023, 102, "{:.0f}")
        self._make_switch(body, "pedal_brake_invert", "Инвертировать педаль тормоза")

    def _build_tab_effects(self, tab: ctk.CTkFrame) -> None:
        body = ctk.CTkScrollableFrame(tab, fg_color="transparent")
        body.pack(fill="both", expand=True)
        self._hint(body, "Дополнительные силы, которые движок добавляет поверх эффектов игры. В играх, где нет пружины/демпфирования (или они слабые), помогает поставить небольшую пружину и демпфирование. Значения 0 — выключено.")
        self._make_slider(body, "extra_spring_pct", "Центральная пружина (возврат к центру)", 0, 100, 100, "{:.0f} %")
        self._make_slider(body, "extra_damping_pct", "Демпфирование (сопротивление скорости вращения)", 0, 100, 100, "{:.0f} %")
        self._make_slider(body, "extra_friction_pct", "Трение (постоянное сопротивление движению)", 0, 100, 100, "{:.0f} %")
        self._hint(body, "Пружина, демпфирование и трение суммируются с пружиной/демпфером самой игры (если она их присылает) и ограничиваются на 100 % силы.")

    def _build_tab_profiles(self, tab: ctk.CTkFrame) -> None:
        self._section(tab, "Профили настроек FFB")
        self._hint(tab, "Профиль меняет только параметры обратной связи и осей (без аппаратных настроек и педалей). Выберите профиль и нажмите «Применить».")
        self.profile_names = self._all_profile_names()
        self.profile_var = ctk.StringVar(value=self.profile_names[0])
        row = ctk.CTkFrame(tab, fg_color="transparent")
        row.pack(fill="x", padx=4, pady=6)
        self.profile_combo = ctk.CTkComboBox(row, values=self.profile_names, variable=self.profile_var, width=280)
        self.profile_combo.pack(side="left")
        ctk.CTkButton(row, text="Применить", width=110, command=self._apply_profile).pack(side="left", padx=8)
        row2 = ctk.CTkFrame(tab, fg_color="transparent")
        row2.pack(fill="x", padx=4, pady=6)
        ctk.CTkButton(row2, text="Сохранить текущие как профиль…", command=self._save_profile).pack(side="left")
        ctk.CTkButton(row2, text="Удалить выбранный профиль", command=self._delete_profile).pack(side="left", padx=8)
        self._hint(tab, "Встроенные профили: " + ", ".join(BUILTIN_PROFILES.keys()) + ". Пользовательские профили хранятся в wheel_settings.json.")

    def _build_tab_firmware(self, tab: ctk.CTkFrame) -> None:
        box = ctk.CTkTextbox(tab, wrap="word", font=ctk.CTkFont(size=12))
        box.pack(fill="both", expand=True, padx=4, pady=4)
        info = f"""Прошивка (firmware/FFBWheel/FFBWheel.ino + protocol.h)

Плата: Arduino Uno / Nano (ATmega328P, 16 МГц)
Скорость порта: 500000 бод, протокол v2 (бинарные кадры с CRC8)

Подключение:
  Энкодер:  A → D2,  B → D4,  VCC → 5V,  GND → GND
  BTS7960:  RPWM → D9,  LPWM → D10,  R_EN → 5V,  L_EN → 5V
            B+ → +24В блока питания,  B- → GND блока питания,  M+ / M- → мотор
  Педали:   +5V → 5V,  GND → GND,  Газ → A0,  Тормоз → A1

Как прошить:
  1. Откройте firmware/FFBWheel/FFBWheel.ino в Arduino IDE.
  2. Выберите плату Arduino Uno (или Nano) и COM-порт.
  3. Нажмите «Загрузить».
  4. Запустите эту панель от имени администратора и нажмите ЗАПУСТИТЬ.

Важно:
  • Мотор включается только после того, как панель запущена и получает данные от руля.
  • Если панель закрылась или провод отсоединён — мотор отключается через 300 мс (сторожевой таймер).
  • Неверное направление вращения: переключите «Инвертировать направление мотора».
  • Неверный знак силы в игре: переключите «Инверсия FFB».

Версия панели: {VERSION}
Путь к движку: {find_engine_exe() or 'НЕ НАЙДЕН'}
Папка настроек: {app_dir()}
"""
        box.insert("1.0", info)
        box.configure(state="disabled")
        row = ctk.CTkFrame(tab, fg_color="transparent")
        row.pack(fill="x", padx=4, pady=6)
        ctk.CTkButton(row, text="Открыть папку с прошивкой", command=self._open_firmware_folder).pack(side="left")
        ctk.CTkButton(row, text="Открыть папку программы", command=lambda: os.startfile(str(app_dir()))).pack(side="left", padx=8)

    # ------------------------------------------------------------------ actions

    def _on_port_change(self, value: str) -> None:
        if self._loading:
            return
        self.settings["port"] = value or "AUTO"
        self._schedule_save()

    def _refresh_ports(self) -> None:
        names = ["AUTO"]
        if list_ports is not None:
            try:
                names += [p.device for p in list_ports.comports()]
            except Exception:
                pass
        if self.settings["port"] not in names:
            names.append(self.settings["port"])
        self.port_combo.configure(values=names)
        self.port_var.set(self.settings["port"])

    def _center_wheel(self) -> None:
        self._send_control({"cmd": "center"})
        self._append_log("Отправлена команда центровки руля.")

    def _on_test_switch(self) -> None:
        self._test_active = bool(self.test_switch.get())
        if not self._test_active:
            self.test_slider.set(0)
            self.test_value.configure(text="0 %")
            self._test_value = 0.0
            self._send_control({"cmd": "test_force", "value": 0.0})
        else:
            self._append_log("Тест-режим включён: будьте осторожны, руль слушается ползунка.")

    def _on_test_slider(self, value: float) -> None:
        v = round(value)
        self.test_value.configure(text=f"{v} %")
        if not self._test_active or self._loading:
            return
        self._test_value = max(-1.0, min(1.0, v / 100.0))
        self._send_control({"cmd": "test_force", "value": self._test_value})

    def _toggle_engine(self) -> None:
        if self.proc is not None and self.proc.poll() is None:
            self._stop_engine()
        else:
            self._start_engine()

    def _start_engine(self) -> None:
        exe = find_engine_exe()
        if exe is None:
            messagebox.showerror("Движок не найден",
                                 "FFBWheel.exe не найден рядом с панелью.\nЗапустите панель из папки dist или соберите проект.")
            return
        self.settings["port"] = (self.port_var.get() or "AUTO").strip() or "AUTO"
        self._save_now()
        logs_dir().mkdir(parents=True, exist_ok=True)
        args = [str(exe), "--settings", str(self.settings_file), "--port", self.settings["port"]]
        try:
            self.proc = subprocess.Popen(
                args, cwd=str(app_dir()), stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                stdin=subprocess.DEVNULL, text=True, encoding="utf-8", errors="replace",
                bufsize=1, creationflags=CREATE_NO_WINDOW,
            )
        except OSError as exc:
            messagebox.showerror("Ошибка запуска", f"Не удалось запустить движок:\n{exc}")
            return
        self._engine_stopping = False
        self._append_log(f"Движок запущен (PID {self.proc.pid}).")
        threading.Thread(target=self._reader_loop, args=(self.proc,), daemon=True).start()
        self._update_engine_button()

    def _reader_loop(self, proc: subprocess.Popen[str]) -> None:
        try:
            assert proc.stdout is not None
            for line in proc.stdout:
                self._log_queue.put(line.rstrip("\r\n"))
        except Exception as exc:
            self._log_queue.put(f"[reader] {exc}")
        code = proc.wait()
        self._log_queue.put(f"__EXIT__{code}")

    def _stop_engine(self) -> None:
        proc = self.proc
        if proc is None or proc.poll() is not None:
            self.proc = None
            self._update_engine_button()
            return
        self._engine_stopping = True
        self._test_active = False
        try:
            self.test_switch.deselect()
        except Exception:
            pass
        for _ in range(5):
            self._send_control({"cmd": "shutdown"})
            time.sleep(0.03)
        try:
            proc.wait(timeout=3)
        except subprocess.TimeoutExpired:
            proc.terminate()
            try:
                proc.wait(timeout=2)
            except subprocess.TimeoutExpired:
                proc.kill()
        self.proc = None
        self._engine_stopping = False
        self._append_log("Движок остановлен.")
        self._update_engine_button()

    def _update_engine_button(self) -> None:
        running = self.proc is not None and self.proc.poll() is None
        if running:
            self.start_button.configure(text="ОСТАНОВИТЬ", fg_color="#b91c1c", hover_color="#991b1b")
        else:
            self.start_button.configure(text="ЗАПУСТИТЬ", fg_color="#1f6aa5", hover_color="#144870")

    def _send_control(self, payload: dict[str, Any]) -> None:
        try:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
                sock.sendto(json.dumps(payload).encode("utf-8"), ("127.0.0.1", CONTROL_PORT))
        except OSError:
            pass

    def _telemetry_loop(self) -> None:
        sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            sock.bind(("127.0.0.1", TELEMETRY_PORT))
            sock.settimeout(0.2)
            while not self._stop_event.is_set():
                try:
                    data, _ = sock.recvfrom(8192)
                except socket.timeout:
                    continue
                except OSError:
                    break
                try:
                    self.last_telemetry = json.loads(data.decode("utf-8"))
                except (ValueError, UnicodeDecodeError):
                    pass
        except OSError as exc:
            self._log_queue.put(f"[telemetry] порт {TELEMETRY_PORT} недоступен: {exc}")
        finally:
            try:
                sock.close()
            except OSError:
                pass

    # ------------------------------------------------------------------ profiles

    def _all_profile_names(self) -> list[str]:
        names = list(BUILTIN_PROFILES.keys())
        for name in self.settings.get("profiles", {}):
            if name not in names:
                names.append(name)
        return names

    def _profile_data(self, name: str) -> dict[str, Any] | None:
        if name in self.settings.get("profiles", {}):
            return self.settings["profiles"][name]
        return BUILTIN_PROFILES.get(name)

    def _refresh_profile_combo(self) -> None:
        names = self._all_profile_names()
        self.profile_combo.configure(values=names)
        if self.profile_var.get() not in names:
            self.profile_var.set(names[0])

    def _apply_profile(self) -> None:
        name = self.profile_var.get()
        data = self._profile_data(name)
        if not data:
            return
        for key, value in data.items():
            if key in DEFAULTS:
                self.settings[key] = clamp_value(key, value)
        self._refresh_all_widgets()
        self._schedule_save()
        self._append_log(f"Применён профиль «{name}».")

    def _save_profile(self) -> None:
        name = simpledialog.askstring("Сохранить профиль", "Название профиля:", parent=self)
        if not name or not name.strip():
            return
        name = name.strip()
        if name in BUILTIN_PROFILES:
            if not messagebox.askyesno("Перезапись", f"Профиль «{name}» встроенный. Перезаписать его своими настройками?"):
                return
        data = {key: self.settings[key] for key in PROFILE_KEYS}
        self.settings.setdefault("profiles", {})[name] = data
        self._refresh_profile_combo()
        self.profile_var.set(name)
        self._schedule_save()
        self._append_log(f"Профиль «{name}» сохранён.")

    def _delete_profile(self) -> None:
        name = self.profile_var.get()
        if name not in self.settings.get("profiles", {}):
            messagebox.showinfo("Удаление", "Встроенный профиль удалить нельзя, можно только перезаписать.")
            return
        if messagebox.askyesno("Удаление", f"Удалить профиль «{name}»?"):
            self.settings["profiles"].pop(name, None)
            self._refresh_profile_combo()
            self._schedule_save()
            self._append_log(f"Профиль «{name}» удалён.")

    def _open_logs_folder(self) -> None:
        folder = logs_dir()
        folder.mkdir(parents=True, exist_ok=True)
        os.startfile(str(folder))

    def _open_firmware_folder(self) -> None:
        folder = firmware_dir()
        if folder.exists():
            os.startfile(str(folder))
        else:
            messagebox.showinfo("Прошивка", f"Папка с прошивкой не найдена:\n{folder}")

    # ------------------------------------------------------------------ periodic UI refresh

    def _append_log(self, line: str) -> None:
        self._log_queue.put(f"[launcher] {line}")

    def _drain_log(self) -> None:
        lines: list[str] = []
        while True:
            try:
                line = self._log_queue.get_nowait()
            except queue.Empty:
                break
            if line.startswith("__EXIT__"):
                code = line.replace("__EXIT__", "")
                if not self._engine_stopping:
                    lines.append(f"[launcher] Движок завершился (код {code}).")
                    self.proc = None
                    self._update_engine_button()
                continue
            lines.append(line)
        if lines:
            self.log_box.configure(state="normal")
            self.log_box.insert("end", "\n".join(lines) + "\n")
            # keep the log bounded
            content = self.log_box.get("1.0", "end")
            max_lines = 500
            split = content.splitlines()
            if len(split) > max_lines:
                self.log_box.delete("1.0", "end")
                self.log_box.insert("1.0", "\n".join(split[-max_lines:]) + "\n")
            self.log_box.see("end")
            self.log_box.configure(state="disabled")

    def _tick(self) -> None:
        self._drain_log()
        self._update_engine_button()
        self._update_telemetry()
        self.after(200, self._tick)

    def _update_telemetry(self) -> None:
        running = self.proc is not None and self.proc.poll() is None
        if not running:
            self.status_label.configure(text="Движок остановлен", text_color="#9a9a9a")
            self.link_label.configure(text="руль: нет связи", text_color="#9a9a9a")
            return

        tel = self.last_telemetry
        if not tel:
            self.status_label.configure(text="Движок запущен, ожидание телеметрии…", text_color="#f59e0b")
            return

        now = time.time()
        if tel.get("_recv_for") != tel.get("t"):
            tel["_recv_for"] = tel.get("t")
            tel["_received"] = now
        fresh = now - tel.get("_received", 0) < 1.0

        if not fresh:
            self.status_label.configure(text="Движок запущен, телеметрия недоступна", text_color="#f59e0b")
            return

        if tel.get("connected"):
            self.status_label.configure(text=f"Работает · порт {tel.get('port', '?')} · прошивка {tel.get('fw') or '?'}", text_color="#22c55e")
            self.link_label.configure(text=f"руль: на связи ({tel.get('port', '?')})", text_color="#22c55e")
        else:
            self.status_label.configure(text="Движок запущен, руль не подключён", text_color="#f59e0b")
            self.link_label.configure(text="руль: нет связи", text_color="#f59e0b")

        angle = float(tel.get("angle_deg", 0.0))
        self.angle_label.configure(text=f"{angle:+.1f}°".replace("+-", "-"))
        force = float(tel.get("force", 0.0))
        cmd = int(tel.get("cmd", 0))
        self.force_bar.set(min(1.0, abs(force)))
        self.force_value.configure(text=f"{cmd:+d} ‰".replace("+-", "-"))
        self.gas_bar.set(float(tel.get("gas", 0.0)))
        self.gas_value.configure(text=f"{float(tel.get('gas', 0.0)) * 100:.0f} %")
        self.brake_bar.set(float(tel.get("brake", 0.0)))
        self.brake_value.configure(text=f"{float(tel.get('brake', 0.0)) * 100:.0f} %")
        details = []
        for e in tel.get("effect_list", []) or []:
            try:
                details.append(f"#{e.get('idx')} {e.get('type')} [{e.get('phase')}] mag={e.get('mag')} dur={e.get('dur_ms')} delay={e.get('delay_ms')}")
            except Exception:
                pass
        txt = f"Эффекты ({tel.get('active', 0)}): {tel.get('effects', '—')}"
        if tel.get("direct_stream"):
            txt += f"\n  поток 0x15 EBI=0: mag={tel.get('direct_mag')} (~{tel.get('direct_rate', 0):.0f} Гц)"
        if details:
            txt += "\n  " + "\n  ".join(details)
        if int(tel.get("pending", 0) or 0) > 0:
            txt += f"\n  (pending-параметров: {tel.get('pending')})"
        if tel.get("last_event"):
            txt += f"\nПоследнее: {tel.get('last_event')}"
        if tel.get("pid_log"):
            txt += f"\nPID-лог: {tel.get('pid_log')}"
        self.effects_label.configure(text=txt)
        self.reports_label.configure(text=f"PID-отчётов: {tel.get('reports', 0)} · ошибок: {tel.get('errors', 0)} · gain {tel.get('device_gain', 255)}")

    # ------------------------------------------------------------------ close

    def _on_close(self) -> None:
        self._save_now()
        self._stop_event.set()
        if self.proc is not None and self.proc.poll() is None:
            self._stop_engine()
        self.destroy()


def selfcheck(out_path: str | None = None) -> int:
    """Verifies that the frozen bundle contains a working engine and firmware."""
    lines: list[str] = []
    exe = find_engine_exe()
    lines.append(f"engine_exe={exe}")
    engine_ok = False
    if exe is not None:
        try:
            cp = subprocess.run(
                [str(exe), "--selftest"], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=90,
                creationflags=CREATE_NO_WINDOW, encoding="utf-8", errors="replace",
            )
            tail = [l for l in (cp.stdout or "").splitlines() if l.startswith("PASSED:")]
            lines.append(f"engine_selftest_exit={cp.returncode}")
            lines.append(f"engine_selftest={tail[-1] if tail else 'no summary'}")
            engine_ok = cp.returncode == 0
        except Exception as exc:  # noqa: BLE001
            lines.append(f"engine_selftest_error={exc}")
    fw = firmware_dir()
    files = sorted(str(p.relative_to(fw)) for p in fw.rglob("*") if p.is_file()) if fw.exists() else []
    lines.append(f"firmware_dir={fw} files={files}")
    lines.append(f"settings_path={settings_path()}")
    lines.append(f"admin={is_admin()}")
    ok = engine_ok and fw.exists() and any(name.endswith(".ino") for name in files)
    lines.append(f"RESULT={'OK' if ok else 'FAIL'}")
    if out_path:
        try:
            Path(out_path).write_text("\n".join(lines), encoding="utf-8")
        except OSError:
            pass
    return 0 if ok else 2


def main() -> int:
    args = sys.argv[1:]
    if "--selfcheck" in args:
        idx = args.index("--selfcheck")
        out = args[idx + 1] if idx + 1 < len(args) else None
        return selfcheck(out)
    app = LauncherApp()
    app.mainloop()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
