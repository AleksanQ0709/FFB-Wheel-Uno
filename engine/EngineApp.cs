using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using HIDMaestro;

namespace FFBWheel;

/// <summary>
/// Main engine: virtual PIDs FFB device (HIDMaestro) + full PID effect model + serial link to the wheel.
/// Talks to the launcher over UDP:
///   127.0.0.1:46000  telemetry JSON, 20 Hz (engine -> launcher)
///   127.0.0.1:46001  control JSON   (launcher -> engine): center / test_force / shutdown
/// Live settings are read from wheel_settings.json (reloaded on change).
/// </summary>
public sealed class EngineApp
{
    public const int TelemetryPort = 46000;
    public const int ControlPort = 46001;
    private const double InputTimeoutSec = 0.30;
    private const double LoopDt = 0.001; // 1 kHz force loop

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint period);
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint period);

    private readonly string _settingsPath;
    private readonly string _portOverride;
    private readonly bool _noHid;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private volatile WheelSettings _settings;
    private DateTime _settingsMtimeUtc = DateTime.MinValue;

    private readonly PidFfbEngine _ffb = new();
    private HMContext? _context;
    private HMController? _wheel;
    private PidStateFlags _lastPublishedFlags = PidStateFlags.None;

    private WheelLink? _link;
    private double _nextLinkAttempt;
    private double _nextLinkLog;
    private bool _linkSessionConfigSent;
    private int _configBurst;
    private double _nextConfigTime;
    private volatile bool _shutdownRequested;
    private volatile bool _controlStop;
    private Thread? _controlThread;

    // input state (written by serial reader, read by force loop)
    private readonly object _stateLock = new();
    private bool _hasState;
    private int _offset;
    private int _gasRaw;
    private int _brakeRaw;
    private double _stateTime;
    private bool _timeoutNeutralSent;
    private double _steerLastTime = -1;
    private double _steerSmoothed;

    // force loop state
    private double _smoothPos, _prevPos, _vel, _prevVel, _accel, _smoothedForce;
    private double _lastLoopTime;
    private double _testForce;
    private volatile bool _centerRequested;
    private bool _wasInputAlive;
    private int _telemetrySettingsRev;

    private UdpClient? _telemetry;
    private IPEndPoint? _telemetryEndpoint;

    // PID logger: every raw report from the game is written to logs/pid_<timestamp>.log
    private readonly object _pidLogLock = new();
    private StreamWriter? _pidLog;
    private string _pidLogPath = "";
    private bool _pidLogWanted;
    private double _pidLogLastApply;

    public EngineApp(string settingsPath, string? portOverride, bool noHid)
    {
        _settingsPath = settingsPath;
        _portOverride = portOverride ?? "";
        _noHid = noHid;
        _settings = WheelSettings.Load(_settingsPath);
        ApplySettingsDerived(_settings, initial: true);
    }

    private static void Log(string message)
    {
        Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {message}");
    }

    private void ApplySettingsDerived(WheelSettings s, bool initial)
    {
        if (!initial) _configBurst = 3;
        _nextConfigTime = 0;
    }

    // ------------------------------------------------------------------ startup

    public int Run()
    {
        TimeBeginPeriod(1);
        Log("================================================================");
        Log("DIY Formula EX FFB engine v2.0.3");
        Log($"Настройки: {_settingsPath}");
        Log("================================================================");
        _ffb.Log += msg => Log(msg);
        _ffb.ResetAll();
        _settingsMtimeUtc = DateTime.MinValue;
        SyncPidLog(_settings);

        try
        {
            _telemetry = new UdpClient();
            try { _telemetry.Client.IOControl(unchecked((int)0x9800000C), new byte[] { 0, 0, 0, 0 }, null); } catch { }
            _telemetryEndpoint = new IPEndPoint(IPAddress.Loopback, TelemetryPort);

            StartControlServer();
            if (!_noHid) InitHid();
            else Log("[engine] Режим --no-hid: виртуальный HID-контроллер не создаётся.");

            MainLoop();
        }
        catch (Exception ex)
        {
            Log($"[FATAL] {ex}");
            return 1;
        }
        finally
        {
            Shutdown();
            TimeEndPeriod(1);
        }
        return 0;
    }

    private void InitHid()
    {
        Log("[HID] Инициализация HIDMaestro...");
        _context = new HMContext();
        Log("[HID] Проверка/установка драйвера HIDMaestro...");
        _context.InstallDriver();

        var descriptor = new HidDescriptorBuilder()
            .Joystick()
            .AddStick("Left", bits: 16)
            .AddStick("Right", bits: 16)
            .AddButtons(8)
            .AddHat()
            .AddPidFfbBlock();

        var profile = new HMProfileBuilder()
            .Id("diy-formula-ex-ffb")
            .Name("DIY Formula EX FFB")
            .Vendor("DIY")
            .Vid(0x1209)
            .Pid(0xF001)
            .ProductString("DIY Formula EX FFB")
            .ManufacturerString("DIY Workshop")
            .Type("flightstick")
            .Connection("usb")
            .FromDescriptorBuilder(descriptor)
            .Build();

        _wheel = _context.CreateController(profile, "diy-formula-ex-ffb");
        _wheel.OutputReceived += OnHidOutput;
        _wheel.PublishPidPool(ramPoolSize: 0x0400, simultaneousEffectsMax: 16, deviceManagedPool: false, sharedParameterBlocks: false);
        PublishPidState(force: true);
        Log($"[HID] Виртуальный руль 'DIY Formula EX FFB' создан (transport={_wheel.TransportIndex}, backend={_wheel.Backend}).");
        Log("[HID] Ожидание эффектов от игры...");
    }

    private void OnHidOutput(HMController controller, HMOutputPacket packet)
    {
        try
        {
            double now = _clock.Elapsed.TotalSeconds;
            lock (_pidLogLock)
            {
                if (_pidLog != null)
                {
                    string line = $"{now:F3}\t{packet.Source}\t0x{packet.ReportId:X2}\t{packet.Data.Length}\t{Convert.ToHexString(packet.Data.Span)}\tseq={packet.SeqNo}";
                    _pidLog.WriteLine(line);
                }
            }
            _ffb.HandleReport(packet.Source, packet.ReportId, packet.Data.Span, now);
            if (now - _pidLogLastApply >= 0.5)
            {
                // Mid-flight values for the logger: what the engine currently believes.
                LogPidState();
            }
        }
        catch (Exception ex)
        {
            Log($"[HID] Ошибка обработки отчёта 0x{packet.ReportId:X2}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ PID raw logger

    private void LogPidState()
    {
        lock (_pidLogLock)
        {
            if (_pidLog == null) return;
            try
            {
                var snap = _ffb.GetSnapshot(_clock.Elapsed.TotalSeconds);
                _pidLogLastApply = _clock.Elapsed.TotalSeconds;
                _pidLog.WriteLine($"# state active={snap.ActiveEffects} effects={snap.EffectSummary} actuators={snap.ActuatorsEnabled} paused={snap.Paused} gain={snap.DeviceGain} reports={snap.Reports} errors={snap.Errors} pending={_ffb.PendingKinds} direct={snap.DirectStream} mag={snap.DirectMagnitude} rate={snap.DirectRateHz}");
            }
            catch { }
        }
    }

    private void SyncPidLog(WheelSettings s)
    {
        bool want = s.PidLogEnabled;
        lock (_pidLogLock)
        {
            if (want == _pidLogWanted && _pidLog != null == want) return;
            _pidLogWanted = want;
            if (_pidLog != null)
            {
                try { _pidLog.Flush(); _pidLog.Dispose(); } catch { }
                _pidLog = null;
                if (!want) Log("[pidlog] Запись PID-лога остановлена.");
            }
            if (want && _pidLog == null)
            {
                try
                {
                    string logDir = Path.Combine(Path.GetDirectoryName(_settingsPath) ?? AppContext.BaseDirectory, "logs");
                    Directory.CreateDirectory(logDir);
                    _pidLogPath = Path.Combine(logDir, $"pid_{DateTime.Now:yyyyMMdd_HHmmss}.log");
                    var fs = new FileStream(_pidLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                    _pidLog = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
                    var snap = _ffb.GetSnapshot(_clock.Elapsed.TotalSeconds);
                    _pidLog.WriteLine($"# DIY Formula EX FFB PID log v2.0.3 started {DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff}");
                    _pidLog.WriteLine($"# engine v2.0.3; settings={_settingsPath}");
                    _pidLog.WriteLine($"# state active={snap.ActiveEffects} effects={snap.EffectSummary} actuators={snap.ActuatorsEnabled} gain={snap.DeviceGain} reports={snap.Reports}");
                    _pidLogLastApply = 0;
                    Log($"[pidlog] Запись PID-лога: {_pidLogPath}");
                }
                catch (Exception ex)
                {
                    _pidLog = null;
                    Log($"[pidlog] Не удалось открыть файл лога: {ex.Message}");
                }
            }
        }
    }

    private void ClosePidLog()
    {
        lock (_pidLogLock)
        {
            if (_pidLog != null)
            {
                try
                {
                    var snap = _ffb.GetSnapshot(_clock.Elapsed.TotalSeconds);
                    _pidLog.WriteLine($"# stopped {DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff} active={snap.ActiveEffects} reports={snap.Reports} errors={snap.Errors}");
                    _pidLog.Flush();
                    _pidLog.Dispose();
                }
                catch { }
                _pidLog = null;
            }
            _pidLogWanted = false;
        }
    }

    private void PublishPidState(bool force = false)
    {
        var wheel = _wheel;
        if (wheel == null) return;
        var snap = _ffb.GetSnapshot(_clock.Elapsed.TotalSeconds);
        PidStateFlags flags = PidStateFlags.ActuatorPower;
        if (snap.ActuatorsEnabled) flags |= PidStateFlags.ActuatorsEnabled;
        if (snap.Paused) flags |= PidStateFlags.DeviceIsPaused;
        if (snap.ActiveEffects > 0) flags |= PidStateFlags.EffectPlaying;
        if (!force && flags == _lastPublishedFlags) return;
        _lastPublishedFlags = flags;
        try { wheel.PublishPidState(effectBlockIndex: 0, flags: flags); }
        catch (Exception ex) { Log($"[HID] PublishPidState: {ex.Message}"); }
    }

    // ------------------------------------------------------------------ settings

    private void ReloadSettingsIfChanged()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return;
            DateTime mtime = File.GetLastWriteTimeUtc(_settingsPath);
            if (mtime == _settingsMtimeUtc) return;
            var old = _settings;
            var loaded = WheelSettings.Load(_settingsPath);
            if (!string.IsNullOrEmpty(_portOverride)) loaded.Port = _portOverride;
            _settingsMtimeUtc = mtime;
            _settings = loaded;
            _telemetrySettingsRev++;
            ApplySettingsDerived(loaded, initial: false);
            SyncPidLog(loaded);
            Log($"[settings] Перезагружены: gain={loaded.FfbGainPct:F0}% inv={loaded.FfbInvert} maxPwr={loaded.FfbMaxPowerPct:F0}% angle={loaded.RotationDeg:F0}° counts/rev={loaded.CountsPerRev:F0} port={loaded.Port} pidLog={loaded.PidLogEnabled}");
            if (!string.Equals(old.Port, loaded.Port, StringComparison.OrdinalIgnoreCase))
            {
                Log("[link] Порт изменён в настройках — переподключаюсь.");
                CloseLink();
                _nextLinkAttempt = 0;
            }
        }
        catch (Exception ex)
        {
            Log($"[settings] Ошибка перезагрузки: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ serial link

    private void CloseLink()
    {
        var link = _link;
        _link = null;
        _linkSessionConfigSent = false;
        if (link != null)
        {
            link.StateReceived -= OnWheelState;
            link.InfoReceived -= OnWheelInfo;
            try { link.Close(); } catch { }
            try { link.Dispose(); } catch { }
        }
    }

    private void TryOpenLink()
    {
        var s = _settings;
        string wanted = string.IsNullOrWhiteSpace(s.Port) ? "AUTO" : s.Port.Trim();
        string? port = null;

        if (wanted.Equals("AUTO", StringComparison.OrdinalIgnoreCase))
        {
            port = WheelLink.AutoDetect(2600, Log);
            if (port == null)
            {
                double now = _clock.Elapsed.TotalSeconds;
                if (now >= _nextLinkLog)
                {
                    _nextLinkLog = now + 10;
                    Log("[link] Руль не найден (AUTO). Подключите Arduino и проверьте COM-порт.");
                }
                return;
            }
        }
        else
        {
            if (!System.IO.Ports.SerialPort.GetPortNames().Contains(wanted, StringComparer.OrdinalIgnoreCase))
            {
                double now = _clock.Elapsed.TotalSeconds;
                if (now >= _nextLinkLog)
                {
                    _nextLinkLog = now + 10;
                    Log($"[link] Порт {wanted} не найден в системе.");
                }
                return;
            }
            port = wanted;
        }

        try
        {
            var link = new WheelLink(_clock);
            link.StateReceived += OnWheelState;
            link.InfoReceived += OnWheelInfo;
            link.Open(port);
            _link = link;
            _linkSessionConfigSent = false;
            _configBurst = 3;
            _nextConfigTime = 0;
            _steerLastTime = -1;
            _steerSmoothed = 0;
            Log($"[link] Открыт {port} @ {WheelLink.BaudRate} бод. Ожидание прошивки...");
            if (_settings.AutoCenterOnStart)
            {
                // The board may still be in the bootloader; send a few times.
                _centerRequested = true;
            }
        }
        catch (Exception ex)
        {
            Log($"[link] Не удалось открыть {port}: {ex.Message}");
        }
    }

    private void OnWheelInfo(string info)
    {
        Log($"[link] Прошивка руля: {info}");
        _configBurst = 3;
        _nextConfigTime = 0;
    }

    private void OnWheelState(WheelState s)
    {
        var st = _settings;
        double half = Math.Max(1.0, st.HalfRangeCounts);
        double n = Math.Clamp(s.Offset / half, -1.0, 1.0);
        if (st.SteeringInvert) n = -n;

        double dz = Math.Clamp(st.SteeringDeadzonePct, 0, 25) / 100.0;
        if (dz > 0)
        {
            double a = Math.Abs(n);
            n = a <= dz ? 0.0 : Math.Sign(n) * (a - dz) / (1.0 - dz);
        }

        double now = s.ReceivedAtSec;
        double dt = _steerLastTime < 0 ? 0.002 : Math.Clamp(now - _steerLastTime, 0.0005, 0.1);
        _steerLastTime = now;
        double sm = st.SteeringSmoothingMs;
        if (sm > 0.01)
        {
            double alpha = Math.Clamp(dt / (sm / 1000.0 + dt), 0.0, 1.0);
            _steerSmoothed += (n - _steerSmoothed) * alpha;
            n = _steerSmoothed;
        }
        else
        {
            _steerSmoothed = n;
        }

        double gas = PedalNormalize(s.Gas, st.PedalGasMin, st.PedalGasMax, st.PedalGasInvert);
        double brake = PedalNormalize(s.Brake, st.PedalBrakeMin, st.PedalBrakeMax, st.PedalBrakeInvert);
        SubmitHidState(0.5f + 0.5f * (float)n, (float)gas, (float)brake);

        lock (_stateLock)
        {
            _offset = s.Offset;
            _gasRaw = s.Gas;
            _brakeRaw = s.Brake;
            _stateTime = now;
            _hasState = true;
            _timeoutNeutralSent = false;
        }
    }

    private static double PedalNormalize(int raw, int min, int max, bool invert)
    {
        if (max <= min) max = min + 1;
        double v = Math.Clamp((raw - min) / (double)(max - min), 0.0, 1.0);
        return invert ? 1.0 - v : v;
    }

    private void SubmitHidState(float x, float gas, float brake)
    {
        var wheel = _wheel;
        if (wheel == null) return;
        var axes = new Dictionary<HMAxis, float>
        {
            [HMAxis.X] = Math.Clamp(x, 0f, 1f),
            [HMAxis.Y] = 0.5f,
            [HMAxis.Z] = Math.Clamp(gas, 0f, 1f),
            [HMAxis.Rz] = Math.Clamp(brake, 0f, 1f),
        };
        var state = new HMGamepadState { Axes = axes };
        try { wheel.SubmitState(in state); }
        catch (Exception ex) { Log($"[HID] SubmitState: {ex.Message}"); }
    }

    private void SubmitNeutral()
    {
        SubmitHidState(0.5f, 0f, 0f);
    }

    // ------------------------------------------------------------------ control channel

    private void StartControlServer()
    {
        _controlThread = new Thread(ControlLoop) { IsBackground = true, Name = "ControlUdp" };
        _controlThread.Start();
    }

    private void ControlLoop()
    {
        UdpClient? udp = null;
        try
        {
            udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, ControlPort));
            udp.Client.ReceiveTimeout = 200;
            while (!_controlStop && !_shutdownRequested)
            {
                byte[] data;
                try
                {
                    var remote = new IPEndPoint(IPAddress.Any, 0);
                    data = udp.Receive(ref remote);
                }
                catch (SocketException)
                {
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                try
                {
                    using var doc = JsonDocument.Parse(data);
                    var root = doc.RootElement;
                    string? cmd = root.TryGetProperty("cmd", out var c) ? c.GetString() : null;
                    switch (cmd)
                    {
                        case "center":
                            _centerRequested = true;
                            break;
                        case "test_force":
                            if (root.TryGetProperty("value", out var v) && v.TryGetDouble(out double f))
                            {
                                _testForce = Math.Clamp(f, -1.0, 1.0);
                                Log($"[control] Тест мотора: {_testForce * 100:F0}%");
                            }
                            break;
                        case "shutdown":
                            Log("[control] Получена команда shutdown.");
                            _shutdownRequested = true;
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Log($"[control] Некорректная команда: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Log($"[control] Сервер управления не запущен: {ex.Message}");
        }
        finally
        {
            try { udp?.Dispose(); } catch { }
        }
    }

    // ------------------------------------------------------------------ main loop

    private void MainLoop()
    {
        double nextSettingsCheck = 0;
        double nextTelemetry = 0;
        double nextTick = _clock.Elapsed.TotalSeconds;
        int lastStateFrames = 0;

        Log("[engine] Движок запущен. Ожидание руля и игры...");

        while (!_shutdownRequested)
        {
            double now = _clock.Elapsed.TotalSeconds;
            double dt = _lastLoopTime > 0 ? Math.Clamp(now - _lastLoopTime, 0.0002, 0.05) : LoopDt;
            _lastLoopTime = now;

            if (now >= nextSettingsCheck)
            {
                nextSettingsCheck = now + 0.4;
                ReloadSettingsIfChanged();
            }

            // --- serial link lifecycle ---
            if (_link != null && !_link.IsOpen)
            {
                Log("[link] Соединение с рулём потеряно.");
                CloseLink();
                _nextLinkAttempt = now + 1.0;
            }
            if (_link == null)
            {
                if (now >= _nextLinkAttempt)
                {
                    _nextLinkAttempt = now + 2.0;
                    TryOpenLink();
                }
            }

            var link = _link;
            var st = _settings;

            // --- firmware config bursts ---
            if (link != null && link.IsOpen)
            {
                if (link.StateFrames > lastStateFrames)
                {
                    if (!_linkSessionConfigSent)
                    {
                        _configBurst = Math.Max(_configBurst, 3);
                        _nextConfigTime = 0;
                    }
                    lastStateFrames = link.StateFrames;
                }
                if (_configBurst > 0 && now >= _nextConfigTime)
                {
                    _configBurst--;
                    _nextConfigTime = now + 0.15;
                    _linkSessionConfigSent = true;
                    link.SendConfig(st.HalfRangeCountsInt, st.MaxPwm, st.MotorInvert, false, st.MotorMinPwm, st.StopKp100);
                }
                if (_centerRequested && link.StateFrames > 0)
                {
                    _centerRequested = false;
                    link.SendCommand(WheelLink.CMD_CENTER);
                    Log("[link] Команда центровки отправлена.");
                }
            }
            else
            {
                _centerRequested = false;
                _configBurst = 0;
                lastStateFrames = 0;
            }

            // --- input freshness ---
            bool inputAlive;
            lock (_stateLock)
            {
                inputAlive = _hasState && (now - _stateTime) < InputTimeoutSec;
                if (_hasState && !inputAlive && !_timeoutNeutralSent)
                {
                    _timeoutNeutralSent = true;
                    SubmitNeutral();
                    Log("[input] Данные от руля не поступают — нейтраль.");
                }
            }
            if (inputAlive && !_wasInputAlive)
            {
                Log("[input] Поток данных от руля восстановлен.");
            }
            _wasInputAlive = inputAlive;

            // --- FFB model ---
            double pos = 0;
            lock (_stateLock)
            {
                double half = Math.Max(1.0, st.HalfRangeCounts);
                double n = Math.Clamp(_offset / half, -1.0, 1.0);
                if (st.SteeringInvert) n = -n;
                pos = n;
            }

            // light smoothing + numerical derivatives used by condition effects
            _smoothPos += (pos - _smoothPos) * Math.Clamp(dt / (0.004 + dt), 0.0, 1.0);
            double velInst = (_smoothPos - _prevPos) / dt;
            _vel += (velInst - _vel) * Math.Clamp(dt / (0.012 + dt), 0.0, 1.0);
            double accInst = (_vel - _prevVel) / dt;
            _accel += (accInst - _accel) * Math.Clamp(dt / (0.025 + dt), 0.0, 1.0);
            _prevPos = _smoothPos;
            _prevVel = _vel;

            double gameForce = _ffb.Evaluate(now, _smoothPos, _vel, _accel);
            double extra = ForceMath.ExtraEffects(_smoothPos, _vel, st.ExtraSpringPct, st.ExtraDampingPct, st.ExtraFrictionPct);
            double total = Math.Clamp(gameForce + extra, -1.0, 1.0);
            double shaped = ForceMath.Shape(total, st.FfbInvert, st.FfbGainPct, st.FfbForceDeadzonePct, st.FfbSmoothingMs, dt, ref _smoothedForce);
            if (Math.Abs(_testForce) > 1e-6) shaped = Math.Clamp(_testForce, -1.0, 1.0);

            short cmd = ForceMath.ToPermille(shaped);
            bool enable = link != null && link.IsOpen && inputAlive;
            link?.SendForce(cmd, enable);

            // --- HID state publication / telemetry ---
            if (now >= nextTelemetry)
            {
                nextTelemetry = now + 0.05;
                PublishPidState();
                SendTelemetry(now, st, link, gameForce, shaped, cmd, inputAlive);
            }

            // --- pacing (~1 kHz) ---
            nextTick += LoopDt;
            double wait = nextTick - _clock.Elapsed.TotalSeconds;
            if (wait > 0.0016) Thread.Sleep((int)((wait - 0.001) * 1000));
            else if (wait > 0.00015) Thread.SpinWait(150);
            if (nextTick < _clock.Elapsed.TotalSeconds) nextTick = _clock.Elapsed.TotalSeconds;
        }
    }

    private void SendTelemetry(double now, WheelSettings st, WheelLink? link, double gameForce, double shaped, short cmd, bool inputAlive)
    {
        var udp = _telemetry;
        var ep = _telemetryEndpoint;
        if (udp == null || ep == null) return;
        try
        {
            var snap = _ffb.GetSnapshot(now);
            int offset, gasRaw, brakeRaw;
            double stateAge;
            lock (_stateLock)
            {
                offset = _offset;
                gasRaw = _gasRaw;
                brakeRaw = _brakeRaw;
                stateAge = _hasState ? now - _stateTime : -1;
            }
            double half = Math.Max(1.0, st.HalfRangeCounts);
            double angleDeg = offset / half * (st.RotationDeg / 2.0) * (st.SteeringInvert ? -1.0 : 1.0);
            double gas = PedalNormalize(gasRaw, st.PedalGasMin, st.PedalGasMax, st.PedalGasInvert);
            double brake = PedalNormalize(brakeRaw, st.PedalBrakeMin, st.PedalBrakeMax, st.PedalBrakeInvert);
            var effectList = new List<object>();
            if (snap.Effects != null)
            {
                foreach (var e in snap.Effects)
                {
                    effectList.Add(new
                    {
                        idx = e.Index,
                        type = e.Type.ToString(),
                        active = e.Active,
                        phase = !e.Active ? "idle" : e.PendingStart ? "delay" : "playing",
                        mag = e.Magnitude,
                        period_ms = e.PeriodMs,
                        dur_ms = e.DurationMs,
                        gain = e.Gain,
                        delay_ms = e.StartDelayMs,
                        age_ms = Math.Round(e.AgeSec * 1000.0, 0),
                    });
                }
            }
            var payload = new
            {
                t = Math.Round(now, 2),
                connected = link != null && link.IsOpen && inputAlive,
                link_open = link != null && link.IsOpen,
                port = link?.PortName ?? "",
                fw = link?.FirmwareInfo ?? "",
                angle_deg = Math.Round(angleDeg, 1),
                pos = Math.Round(_smoothPos, 4),
                force = Math.Round(shaped, 4),
                game_force = Math.Round(gameForce, 4),
                cmd,
                gas = Math.Round(gas, 3),
                brake = Math.Round(brake, 3),
                active = snap.ActiveEffects,
                effects = snap.EffectSummary,
                reports = snap.Reports,
                errors = snap.Errors,
                device_gain = snap.DeviceGain,
                actuators = snap.ActuatorsEnabled,
                paused = snap.Paused,
                last_event = snap.LastEvent,
                test = Math.Round(_testForce, 2),
                settings_rev = _telemetrySettingsRev,
                state_age_ms = Math.Round(stateAge * 1000.0, 0),
                pending = _ffb.PendingKinds,
                pid_log = PidLogActivePath(),
                effect_list = effectList,
                direct_stream = snap.DirectStream,
                direct_mag = snap.DirectMagnitude,
                direct_rate = snap.DirectRateHz,
            };
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            udp.Send(bytes, bytes.Length, ep);
        }
        catch
        {
            // telemetry is best-effort
        }
    }

    private string PidLogActivePath()
    {
        lock (_pidLogLock)
        {
            return _pidLog != null ? _pidLogPath : "";
        }
    }

    // ------------------------------------------------------------------ teardown

    private void Shutdown()
    {
        _shutdownRequested = true;
        _controlStop = true;
        Log("[engine] Остановка...");
        ClosePidLog();
        try
        {
            var link = _link;
            if (link != null && link.IsOpen)
            {
                for (int i = 0; i < 5; i++) link.SendForce(0, false);
                link.SendCommand(WheelLink.CMD_MOTOR_DISABLE);
            }
        }
        catch { }
        CloseLink();
        try { _controlThread?.Join(400); } catch { }
        SubmitNeutral();
        try { _wheel?.Dispose(); } catch { }
        try { _wheel = null; } catch { }
        try { _context?.Dispose(); } catch { }
        try { _telemetry?.Dispose(); } catch { }
        _telemetry = null;
        Log("[engine] Остановлено.");
    }
}
