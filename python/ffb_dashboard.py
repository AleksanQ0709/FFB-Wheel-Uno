from __future__ import annotations

import csv
import json
import math
import re
import time
from collections import deque
from datetime import datetime
from pathlib import Path
import tkinter as tk
from tkinter import ttk, filedialog, messagebox

APP_DIR = Path(__file__).resolve().parent
SETTINGS_PATH = APP_DIR / "wheel_settings.json"
DEFAULT_LOG_DIR = APP_DIR.parent / "windows" / "logs"
MAX_LOG_LINES_PER_POLL = 2500
MAX_INPUT_ROWS_PER_POLL = 1500

DEFAULT_SETTINGS = {
    "game_gain_pct": 50,
    "center_spring_pct": 0,
    "damping_pct": 0,
    "preview_limit_pct": 100,
}

FFB_RE = re.compile(
    r'^(?P<t>\d\d:\d\d:\d\d\.\d{3}) FFB_RAW source=(?P<src>\S+) '
    r'rid=0x(?P<rid>[0-9A-Fa-f]+) name="(?P<name>[^"]+)" '
    r'len=(?P<n>\d+) data=(?P<data>[0-9A-Fa-f]*)$'
)
INPUT_RE = re.compile(
    r'^(?P<stamp>\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}),'
    r'(?P<enc>-?\d+),(?P<delta>-?\d+),(?P<angle>-?[\d.]+),'
    r'(?P<gas>\d+),(?P<brake>\d+),(?P<gas_pct>[\d.]+),(?P<brake_pct>[\d.]+)$'
)

def clamp(value: float, lo: float, hi: float) -> float:
    return max(lo, min(hi, value))

def parse_log_time(text: str, file_date: datetime | None) -> float:
    t = datetime.strptime(text, "%H:%M:%S.%f")
    if file_date is None:
        return t.hour * 3600 + t.minute * 60 + t.second + t.microsecond / 1e6
    return (file_date.replace(hour=t.hour, minute=t.minute,
                              second=t.second, microsecond=t.microsecond)
            .timestamp())

def find_latest_log(folder: Path) -> Path | None:
    if not folder.exists():
        return None
    logs = sorted(folder.glob("ffb_*.log"), key=lambda p: p.stat().st_mtime, reverse=True)
    return logs[0] if logs else None

class FfbDashboard:
    def __init__(self, root: tk.Tk):
        self.root = root
        root.title("DIY Formula EX — FFB Tuner / Visualizer")
        root.geometry("1000x760")
        root.minsize(850, 650)

        self.log_dir = DEFAULT_LOG_DIR
        self.log_path: Path | None = None
        self.input_path: Path | None = None
        self.log_pos = 0
        self.input_pos = 0
        self.log_date: datetime | None = None
        self.log_file = None
        self.input_file = None

        self.settings = self.load_settings()
        self._ui_ready = False
        self._save_after_id = None
        self.latest_raw_force = 0
        self.last_parameter_offset = 0
        self.latest_force_time = 0.0
        self.effect_ebi: int | None = None
        self.effect_type = "не определён"
        self.effect_state = "не подтверждён"
        self.device_gain = 255
        self.latest_angle = 0.0
        self.latest_gas = 0.0
        self.latest_brake = 0.0
        self.latest_input_time = 0.0
        self.previous_input: tuple[float, float] | None = None
        self.wheel_velocity = 0.0
        self.force_samples = deque(maxlen=5000)
        self.input_samples = deque(maxlen=5000)
        self.report_counts: dict[int, int] = {}
        self.mark_started_at: datetime | None = None
        self.mark_file: Path | None = None
        self.rows_since_draw = 0
        self.status_var = tk.StringVar(value="Выбери лог или запусти C#-логгер.")
        self.log_var = tk.StringVar(value="Лог: не выбран")
        self.effect_var = tk.StringVar(value="Эффект: ожидание")
        self.raw_var = tk.StringVar(value="Игровая команда: 0")
        self.game_var = tk.StringVar(value="Game FFB: 0.0%")
        self.spring_var = tk.StringVar(value="Center Spring: 0.0%")
        self.damping_var = tk.StringVar(value="Damping: 0.0%")
        self.mix_var = tk.StringVar(value="Preview Mix: 0.0%")
        self.angle_var = tk.StringVar(value="Угол: 0.0°")
        self.rate_var = tk.StringVar(value="Скорость руля: 0°/с")
        self.gas_var = tk.StringVar(value="Газ: 0%")
        self.brake_var = tk.StringVar(value="Тормоз: 0%")
        self.gain_value = tk.IntVar(value=int(self.settings["game_gain_pct"]))
        self.spring_value = tk.IntVar(value=int(self.settings["center_spring_pct"]))
        self.damping_value = tk.IntVar(value=int(self.settings["damping_pct"]))
        self.limit_value = tk.IntVar(value=int(self.settings["preview_limit_pct"]))

        self.build_ui()
        self._ui_ready = True
        self.open_latest_if_any()
        self.root.after(100, self.poll_files)
        self.root.protocol("WM_DELETE_WINDOW", self.close)

    def load_settings(self):
        if SETTINGS_PATH.exists():
            try:
                data = json.loads(SETTINGS_PATH.read_text(encoding="utf-8"))
                loaded = {k: int(data.get(k, v)) for k, v in DEFAULT_SETTINGS.items()}
                loaded["game_gain_pct"] = int(clamp(loaded["game_gain_pct"], 0, 100))
                loaded["center_spring_pct"] = int(clamp(loaded["center_spring_pct"], 0, 50))
                loaded["damping_pct"] = int(clamp(loaded["damping_pct"], 0, 50))
                loaded["preview_limit_pct"] = int(clamp(loaded["preview_limit_pct"], 10, 100))
                return loaded
            except (OSError, ValueError, TypeError):
                pass
        return dict(DEFAULT_SETTINGS)

    def save_settings(self):
        self._save_after_id = None
        self.settings = {
            "game_gain_pct": int(self.gain_value.get()),
            "center_spring_pct": int(self.spring_value.get()),
            "damping_pct": int(self.damping_value.get()),
            "preview_limit_pct": int(self.limit_value.get()),
        }
        try:
            SETTINGS_PATH.write_text(
                json.dumps(self.settings, ensure_ascii=False, indent=2),
                encoding="utf-8"
            )
            self.status_var.set(f"Настройки сохранены: {SETTINGS_PATH.name}")
        except OSError as exc:
            self.status_var.set(f"Не удалось сохранить настройки: {exc}")

        self.refresh_preview()

    def build_ui(self):
        main = ttk.Frame(self.root, padding=12)
        main.pack(fill="both", expand=True)

        title_row = ttk.Frame(main)
        title_row.pack(fill="x")
        ttk.Label(title_row, text="DIY FORMULA EX — FFB TUNER",
                  font=("Segoe UI", 17, "bold")).pack(side="left")
        ttk.Label(title_row, text="SIMULATION ONLY",
                  foreground="#b45309", font=("Segoe UI", 10, "bold")).pack(side="right")

        top = ttk.Frame(main)
        top.pack(fill="x", pady=(8, 4))
        ttk.Button(top, text="Открыть FFB-лог…", command=self.choose_log).pack(side="left")
        ttk.Button(top, text="Открыть папку логов…", command=self.choose_folder).pack(side="left", padx=6)
        ttk.Button(top, text="Обновить / найти последний", command=self.open_latest_if_any).pack(side="left")
        ttk.Label(top, textvariable=self.status_var).pack(side="left", padx=12)

        ttk.Label(main, textvariable=self.log_var, foreground="#555").pack(anchor="w", pady=2)

        body = ttk.Panedwindow(main, orient="horizontal")
        body.pack(fill="both", expand=True, pady=8)

        left = ttk.Frame(body, padding=(0, 0, 8, 0))
        right = ttk.Frame(body, padding=(8, 0, 0, 0))
        body.add(left, weight=3)
        body.add(right, weight=2)

        metrics = ttk.LabelFrame(left, text="Текущие данные", padding=10)
        metrics.pack(fill="x")
        ttk.Label(metrics, textvariable=self.effect_var,
                  font=("Segoe UI", 11, "bold")).pack(anchor="w", pady=2)
        ttk.Label(metrics, textvariable=self.raw_var,
                  font=("Consolas", 12)).pack(anchor="w", pady=2)
        ttk.Label(metrics, textvariable=self.game_var,
                  font=("Consolas", 10)).pack(anchor="w", pady=2)
        ttk.Label(metrics, textvariable=self.spring_var,
                  font=("Consolas", 10)).pack(anchor="w", pady=2)
        ttk.Label(metrics, textvariable=self.damping_var,
                  font=("Consolas", 10)).pack(anchor="w", pady=2)
        ttk.Label(metrics, textvariable=self.mix_var,
                  font=("Consolas", 12, "bold")).pack(anchor="w", pady=4)
        ttk.Separator(metrics).pack(fill="x", pady=6)
        ttk.Label(metrics, textvariable=self.angle_var).pack(anchor="w")
        ttk.Label(metrics, textvariable=self.rate_var).pack(anchor="w")
        ttk.Label(metrics, textvariable=self.gas_var).pack(anchor="w")
        ttk.Label(metrics, textvariable=self.brake_var).pack(anchor="w")

        graph_box = ttk.LabelFrame(left, text="История сигналов (последние 15 секунд)", padding=8)
        graph_box.pack(fill="both", expand=True, pady=(8, 0))
        self.canvas = tk.Canvas(graph_box, height=280, background="#101820",
                                highlightthickness=0)
        self.canvas.pack(fill="both", expand=True)

        controls = ttk.LabelFrame(right, text="Настройки для программной симуляции", padding=10)
        controls.pack(fill="x")
        ttk.Label(controls, text="Game FFB Gain — масштаб игрового сигнала").pack(anchor="w")
        self.gain_scale = ttk.Scale(controls, from_=0, to=100, orient="horizontal",
                                    command=lambda _v: self.on_setting_change())
        self.gain_scale.set(self.gain_value.get())
        self.gain_scale.pack(fill="x")
        self.gain_label = ttk.Label(controls, text=f"{self.gain_value.get()}%")
        self.gain_label.pack(anchor="e")

        ttk.Label(controls, text="Center Spring — виртуальная пружина к центру").pack(anchor="w", pady=(9, 0))
        self.spring_scale = ttk.Scale(controls, from_=0, to=50, orient="horizontal",
                                      command=lambda _v: self.on_setting_change())
        self.spring_scale.set(self.spring_value.get())
        self.spring_scale.pack(fill="x")
        self.spring_label = ttk.Label(controls, text=f"{self.spring_value.get()}%")
        self.spring_label.pack(anchor="e")

        ttk.Label(controls, text="Damping — виртуальное сопротивление скорости").pack(anchor="w", pady=(9, 0))
        self.damping_scale = ttk.Scale(controls, from_=0, to=50, orient="horizontal",
                                       command=lambda _v: self.on_setting_change())
        self.damping_scale.set(self.damping_value.get())
        self.damping_scale.pack(fill="x")
        self.damping_label = ttk.Label(controls, text=f"{self.damping_value.get()}%")
        self.damping_label.pack(anchor="e")

        ttk.Label(controls, text="Предел отображаемой смеси").pack(anchor="w", pady=(9, 0))
        self.limit_scale = ttk.Scale(controls, from_=10, to=100, orient="horizontal",
                                     command=lambda _v: self.on_setting_change())
        self.limit_scale.set(self.limit_value.get())
        self.limit_scale.pack(fill="x")
        self.limit_label = ttk.Label(controls, text=f"{self.limit_value.get()}%")
        self.limit_label.pack(anchor="e")

        ttk.Button(controls, text="Сбросить настройки",
                   command=self.reset_settings).pack(fill="x", pady=(10, 0))

        marks = ttk.LabelFrame(right, text="Синхронизация с видео", padding=10)
        marks.pack(fill="x", pady=8)
        ttk.Label(marks, text="Запусти запись экрана, затем отметь начало здесь.").pack(anchor="w")
        ttk.Button(marks, text="Метка VIDEO START", command=self.mark_video_start).pack(fill="x", pady=4)
        ttk.Button(marks, text="Метка VIDEO END", command=self.mark_video_end).pack(fill="x")
        ttk.Label(marks, text="Метки сохраняются в video_marks.csv рядом с логами.",
                  foreground="#555", wraplength=320).pack(anchor="w", pady=(6, 0))

        notes = ttk.LabelFrame(right, text="Как читать параметры", padding=10)
        notes.pack(fill="both", expand=True)
        ttk.Label(
            notes,
            text=(
                "Game FFB — полученная от игры команда Constant Force (PID 0x15).\n\n"
                "Center Spring — отдельный модельный сигнал, пропорциональный "
                "отклонению руля от центра.\n\n"
                "Damping — модельный сигнал, противоположный скорости вращения.\n\n"
                "Preview Mix — сумма трёх сигналов после ограничения.\n\n"
                "Настройки сохраняются в wheel_settings.json. "
                "Отчёт 0x15: байт 0 — Parameter Block Offset, байты 1–2 — signed Magnitude.\n\n"
                "Они НЕ отправляются на Arduino и НЕ управляют мотором."
            ),
            justify="left", wraplength=330
        ).pack(anchor="nw", fill="both", expand=True)

    def on_setting_change(self):
        # ttk.Scale.set() may invoke its callback while build_ui() is still
        # creating the remaining sliders. Ignore those early callbacks.
        if not self._ui_ready:
            return

        self.gain_value.set(round(self.gain_scale.get()))
        self.spring_value.set(round(self.spring_scale.get()))
        self.damping_value.set(round(self.damping_scale.get()))
        self.limit_value.set(round(self.limit_scale.get()))
        self.gain_label.config(text=f"{self.gain_value.get()}%")
        self.spring_label.config(text=f"{self.spring_value.get()}%")
        self.damping_label.config(text=f"{self.damping_value.get()}%")
        self.limit_label.config(text=f"{self.limit_value.get()}%")
        self.schedule_save_settings()
        self.refresh_preview()

    def schedule_save_settings(self):
        # Do not write the JSON file for every tiny slider movement.
        if self._save_after_id is not None:
            try:
                self.root.after_cancel(self._save_after_id)
            except tk.TclError:
                pass
        self._save_after_id = self.root.after(450, self.save_settings)

    def reset_settings(self):
        self.gain_scale.set(DEFAULT_SETTINGS["game_gain_pct"])
        self.spring_scale.set(DEFAULT_SETTINGS["center_spring_pct"])
        self.damping_scale.set(DEFAULT_SETTINGS["damping_pct"])
        self.limit_scale.set(DEFAULT_SETTINGS["preview_limit_pct"])
        self.on_setting_change()

    def choose_folder(self):
        folder = filedialog.askdirectory(initialdir=str(self.log_dir))
        if folder:
            self.log_dir = Path(folder)
            self.open_latest_if_any()

    def choose_log(self):
        path = filedialog.askopenfilename(
            initialdir=str(self.log_dir),
            filetypes=[("FFB log", "ffb_*.log"), ("All files", "*.*")]
        )
        if path:
            self.open_log(Path(path))

    def open_latest_if_any(self):
        latest = find_latest_log(self.log_dir)
        if latest:
            if latest != self.log_path:
                self.open_log(latest)
            else:
                self.status_var.set("Наблюдаю за текущим логом.")
        else:
            self.status_var.set(f"В папке пока нет ffb_*.log: {self.log_dir}")

    def open_log(self, path: Path):
        self.close_streams()
        self.log_path = path
        self.log_date = None
        m = re.search(r"ffb_(\d{8})_(\d{6})", path.name)
        if m:
            self.log_date = datetime.strptime(m.group(1) + m.group(2), "%Y%m%d%H%M%S")

        stem = path.stem.replace("ffb_", "inputs_", 1)
        candidate = path.parent / f"{stem}.csv"
        # Keep the expected path even if the CSV is created a little later.
        self.input_path = candidate

        try:
            self.log_file = path.open("r", encoding="utf-8-sig", errors="replace")
            self.log_pos = 0
            self.input_file = candidate.open("r", encoding="utf-8-sig", newline="") if candidate.exists() else None
            self.input_pos = 0
            csv_state = candidate.name if self.input_file else f"ожидание {candidate.name}"
            self.log_var.set(f"FFB log: {path.name} | Input CSV: {csv_state}")
            self.status_var.set("Загружаю лог порциями; окно останется отзывчивым.")
            self.force_samples.clear()
            self.input_samples.clear()
            self.latest_input_time = 0.0
            self.previous_input = None
            self.report_counts.clear()
            self.latest_raw_force = 0
            self.effect_state = "не подтверждён"
            self.effect_type = "не определён"
            self.effect_ebi = None
            self.last_parameter_offset = 0
            self.latest_angle = 0.0
            self.wheel_velocity = 0.0
        except OSError as exc:
            messagebox.showerror("Не удалось открыть лог", str(exc))
            self.close_streams()

    def close_streams(self):
        for f in (self.log_file, self.input_file):
            if f:
                try:
                    f.close()
                except OSError:
                    pass
        self.log_file = None
        self.input_file = None

    def file_date_epoch(self, time_text: str) -> float:
        if self.log_date is None:
            t = datetime.strptime(time_text, "%H:%M:%S.%f")
            return t.hour * 3600 + t.minute * 60 + t.second + t.microsecond / 1e6
        return parse_log_time(time_text, self.log_date)

    def process_log_line(self, line: str):
        m = FFB_RE.match(line.strip())
        if not m:
            return
        d = m.groupdict()
        rid = int(d["rid"], 16)
        try:
            payload = bytes.fromhex(d["data"])
        except ValueError:
            return
        self.report_counts[rid] = self.report_counts.get(rid, 0) + 1
        t = self.file_date_epoch(d["t"])

        if rid == 0x11 and len(payload) >= 2:
            ebi = payload[0]
            etype = payload[1]
            names = {
                1: "Constant Force", 2: "Ramp",
                4: "Square", 5: "Sine", 6: "Triangle",
                7: "Sawtooth Up", 8: "Sawtooth Down",
                9: "Spring", 10: "Damper", 11: "Inertia", 12: "Friction"
            }
            self.effect_ebi = ebi
            self.effect_type = names.get(etype, f"effect type {etype}")
            self.effect_state = f"создан EBI={ebi}, {self.effect_type}"

        elif rid == 0x15 and len(payload) >= 3:
            # PID Set Constant Force: byte 0 is Parameter Block Offset,
            # bytes 1..2 are the signed little-endian Magnitude.
            self.last_parameter_offset = payload[0]
            magnitude = int.from_bytes(payload[1:3], "little", signed=True)
            self.latest_raw_force = magnitude
            self.latest_force_time = t
            self.force_samples.append((t, magnitude / 10000.0))

        elif rid == 0x1A and len(payload) >= 2:
            ebi, op = payload[0], payload[1]
            if op == 1:
                self.effect_state = f"RUNNING EBI={ebi}"
            elif op == 2:
                self.effect_state = f"RUNNING SOLO EBI={ebi}"
            elif op == 3:
                self.effect_state = f"STOPPED EBI={ebi}"
            else:
                self.effect_state = f"operation={op}, EBI={ebi}"

        elif rid == 0x1D and payload:
            self.device_gain = payload[0]


    def process_input_row(self, row: dict):
        try:
            stamp = datetime.fromisoformat(row["timestamp_local"]).timestamp()
            angle = float(row["steering_deg"])
            gas = float(row["gas_pct"])
            brake = float(row["brake_pct"])
        except (KeyError, ValueError, TypeError):
            return

        if self.previous_input is not None:
            prev_t, prev_angle = self.previous_input
            dt = stamp - prev_t
            if 0.001 <= dt <= 0.5:
                self.wheel_velocity = (angle - prev_angle) / dt
        self.previous_input = (stamp, angle)
        self.latest_angle = angle
        self.latest_gas = gas
        self.latest_brake = brake
        self.latest_input_time = stamp
        self.input_samples.append((stamp, angle, self.wheel_velocity))

    def read_new_data(self):
        # The logger may create the matching CSV slightly after the FFB log.
        if self.input_file is None and self.input_path is not None and self.input_path.exists():
            try:
                self.input_file = self.input_path.open("r", encoding="utf-8-sig", newline="")
                self.input_pos = 0
                self.log_var.set(f"FFB log: {self.log_path.name} | Input CSV: {self.input_path.name}")
                self.status_var.set("Подключён соответствующий Input CSV.")
            except OSError as exc:
                self.status_var.set(f"Не удалось открыть Input CSV: {exc}")

        if self.log_file:
            try:
                lines_read = 0
                while lines_read < MAX_LOG_LINES_PER_POLL:
                    line = self.log_file.readline()
                    if not line:
                        break
                    self.log_pos = self.log_file.tell()
                    self.process_log_line(line)
                    lines_read += 1
            except (OSError, ValueError):
                pass

        if self.input_file:
            try:
                rows_read = 0
                while rows_read < MAX_INPUT_ROWS_PER_POLL:
                    line = self.input_file.readline()
                    if not line:
                        break
                    self.input_pos = self.input_file.tell()
                    rows_read += 1
                    if line.startswith("timestamp_local"):
                        continue
                    fields = next(csv.reader([line]))
                    if len(fields) == 8:
                        row = dict(zip(
                            ["timestamp_local", "encoder", "delta_counts", "steering_deg",
                             "gas_adc", "brake_adc", "gas_pct", "brake_pct"], fields))
                        self.process_input_row(row)
            except (OSError, ValueError, csv.Error):
                pass

    def current_components(self):
        gain = self.gain_value.get() / 100.0
        spring_gain = self.spring_value.get() / 100.0
        damping_gain = self.damping_value.get() / 100.0
        limit = self.limit_value.get() / 100.0

        game = clamp(self.latest_raw_force / 10000.0, -1.0, 1.0) * gain
        spring = clamp(-self.latest_angle / 450.0, -1.0, 1.0) * spring_gain
        # The velocity term is normalized to an illustrative 900 deg/s full scale.
        damping = clamp(-self.wheel_velocity / 900.0, -1.0, 1.0) * damping_gain
        mixed = clamp(game + spring + damping, -limit, limit)
        return game, spring, damping, mixed

    def refresh_preview(self):
        game, spring, damping, mixed = self.current_components()
        self.effect_var.set(f"Эффект: {self.effect_state} | Device Gain={self.device_gain}/255")
        self.raw_var.set(
            f"Constant Force: {self.latest_raw_force:+d} / ±10000 | PB offset={self.last_parameter_offset}"
        )
        self.game_var.set(f"Game FFB после Gain: {game * 100:+.1f}%")
        self.spring_var.set(f"Center Spring (модель): {spring * 100:+.1f}%")
        self.damping_var.set(f"Damping (модель): {damping * 100:+.1f}%")
        self.mix_var.set(f"Preview Mix: {mixed * 100:+.1f}%")
        self.angle_var.set(f"Угол: {self.latest_angle:+.1f}°")
        self.rate_var.set(f"Скорость руля: {self.wheel_velocity:+.1f}°/с")
        self.gas_var.set(f"Газ: {self.latest_gas:.1f}%")
        self.brake_var.set(f"Тормоз: {self.latest_brake:.1f}%")
        self.draw_graph()

    def draw_graph(self):
        c = self.canvas
        c.delete("all")
        width = max(c.winfo_width(), 400)
        height = max(c.winfo_height(), 220)
        left, right, top, bottom = 48, width - 12, 12, height - 28
        c.create_rectangle(left, top, right, bottom, outline="#4b5563")
        mid = (top + bottom) / 2
        c.create_line(left, mid, right, mid, fill="#64748b", dash=(3, 3))
        for fraction in (0.25, 0.5, 0.75):
            y = top + (bottom - top) * fraction
            c.create_line(left, y, right, y, fill="#263544")
        c.create_text(8, top + 5, anchor="w", text="+1", fill="#cbd5e1")
        c.create_text(8, mid, anchor="w", text="0", fill="#cbd5e1")
        c.create_text(8, bottom - 5, anchor="w", text="-1", fill="#cbd5e1")

        if len(self.force_samples) < 2:
            c.create_text((left + right) / 2, mid - 12,
                          text="Ожидание FFB-отчётов 0x15…",
                          fill="#e2e8f0", font=("Segoe UI", 11))
            return

        now = max(self.latest_force_time, self.latest_input_time)
        start = now - 15.0
        visible = [s for s in self.force_samples if s[0] >= start]
        if len(visible) < 2:
            return

        # Build aligned traces from current settings. Input samples update spring/damping,
        # Constant Force packets update game FFB. Each series is visual-only.
        gain = self.gain_value.get() / 100.0
        spring_gain = self.spring_value.get() / 100.0
        damping_gain = self.damping_value.get() / 100.0
        limit = self.limit_value.get() / 100.0
        points = []
        last_angle = self.latest_angle
        last_velocity = self.wheel_velocity
        current_game = self.latest_raw_force / 10000.0 * gain

        # Draw raw Constant Force samples, then latest model levels as separate horizontal traces.
        raw_points = [
            (stamp, clamp(value * gain, -1, 1))
            for stamp, value in visible
        ]
        if raw_points:
            coords = []
            for t, val in raw_points:
                x = left + (t - start) / 15.0 * (right - left)
                y = mid - val * (bottom - top) / 2
                coords.extend((x, y))
            if len(coords) >= 4:
                c.create_line(*coords, fill="#38bdf8", width=1.5)

        spring = clamp(-last_angle / 450.0, -1, 1) * spring_gain
        damping = clamp(-last_velocity / 900.0, -1, 1) * damping_gain
        mixed = clamp(current_game + spring + damping, -limit, limit)

        def hline(value, color, dash=()):
            y = mid - value * (bottom - top) / 2
            c.create_line(left, y, right, y, fill=color, dash=dash, width=1.3)

        hline(spring, "#f59e0b", (5, 3))
        hline(damping, "#a78bfa", (2, 3))
        hline(mixed, "#4ade80")
        c.create_text(right - 4, top + 10, anchor="ne",
                      text="Game FFB (cyan) | Spring (orange) | Damping (violet) | Mix (green)",
                      fill="#e2e8f0", font=("Segoe UI", 8))

    def mark_video_start(self):
        self.mark_started_at = datetime.now()
        self.write_video_mark("VIDEO_START")
        self.status_var.set("Метка VIDEO_START записана. Теперь начинай поездку.")

    def mark_video_end(self):
        self.write_video_mark("VIDEO_END")
        self.status_var.set("Метка VIDEO_END записана.")

    def write_video_mark(self, label):
        folder = self.log_path.parent if self.log_path else self.log_dir
        folder.mkdir(parents=True, exist_ok=True)
        path = folder / "video_marks.csv"
        exists = path.exists()
        try:
            with path.open("a", newline="", encoding="utf-8-sig") as f:
                w = csv.writer(f)
                if not exists:
                    w.writerow(["timestamp_local", "marker"])
                w.writerow([datetime.now().isoformat(timespec="milliseconds"), label])
        except OSError as exc:
            messagebox.showerror("Метка видео", str(exc))

    def poll_files(self):
        try:
            self.read_new_data()
            self.refresh_preview()
        except Exception as exc:
            self.status_var.set(f"Ошибка чтения данных: {type(exc).__name__}: {exc}")
        finally:
            if self.root.winfo_exists():
                self.root.after(100, self.poll_files)

    def close(self):
        if self._save_after_id is not None:
            try:
                self.root.after_cancel(self._save_after_id)
            except tk.TclError:
                pass
            self._save_after_id = None
        if self._ui_ready:
            self.save_settings()
        self.close_streams()
        self.root.destroy()


if __name__ == "__main__":
    root = tk.Tk()
    app = FfbDashboard(root)
    root.mainloop()
