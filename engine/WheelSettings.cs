using System.Text.Json;
using System.Text.Json.Serialization;

namespace FFBWheel;

/// <summary>
/// User settings. Stored in wheel_settings.json next to the launcher.
/// Property names are serialized in snake_case (ffb_gain_pct, etc.).
/// The engine re-reads the file whenever it changes on disk, so the launcher
/// can tune everything live without restarting.
/// </summary>
public sealed class WheelSettings
{
    public int Version { get; set; } = 2;

    // Connection
    public string Port { get; set; } = "AUTO";

    // DirectInput force feedback
    public bool FfbInvert { get; set; } = false;          // inverts ONLY the FFB force, steering is untouched
    public double FfbGainPct { get; set; } = 100;         // master FFB gain, 0..150 %
    public double FfbMaxPowerPct { get; set; } = 80;      // motor PWM limit, 5..100 %
    public double FfbSmoothingMs { get; set; } = 0;       // low-pass on the final force, 0..100 ms
    public double FfbForceDeadzonePct { get; set; } = 0;  // ignore tiny forces, 0..50 %
    public bool PidLogEnabled { get; set; } = false;     // write every raw PID report to logs/pid_*.log

    // Extra user effects added on top of the game's FFB
    public double ExtraSpringPct { get; set; } = 0;       // 0..100
    public double ExtraDampingPct { get; set; } = 0;      // 0..100
    public double ExtraFrictionPct { get; set; } = 0;     // 0..100

    // Steering axis
    public double RotationDeg { get; set; } = 900;        // 180..1260
    public double CountsPerRev { get; set; } = 700;       // encoder counts per full turn of the WHEEL (after gearing)
    public bool SteeringInvert { get; set; } = false;     // inverts ONLY the steering axis
    public double SteeringDeadzonePct { get; set; } = 0;  // 0..25 %
    public double SteeringSmoothingMs { get; set; } = 0;  // 0..100 ms

    // Pedals
    public int PedalGasMin { get; set; } = 150;
    public int PedalGasMax { get; set; } = 950;
    public int PedalBrakeMin { get; set; } = 90;
    public int PedalBrakeMax { get; set; } = 950;
    public bool PedalGasInvert { get; set; } = false;
    public bool PedalBrakeInvert { get; set; } = false;

    // Motor / mechanics
    public bool MotorInvert { get; set; } = false;        // flip motor polarity in firmware
    public int MotorMinPwm { get; set; } = 35;            // stiction compensation, 0..120
    public double SoftStopKp { get; set; } = 2.0;         // software end stop gain, 0..2.55
    public bool AutoCenterOnStart { get; set; } = true;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    public static WheelSettings Load(string path)
    {
        WheelSettings settings;
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                settings = JsonSerializer.Deserialize<WheelSettings>(json, JsonOptions) ?? new WheelSettings();
            }
            else
            {
                settings = new WheelSettings();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[settings] Не удалось прочитать {path}: {ex.Message}. Используются значения по умолчанию.");
            settings = new WheelSettings();
        }
        settings.Sanitize();
        return settings;
    }

    public void Sanitize()
    {
        Port = string.IsNullOrWhiteSpace(Port) ? "AUTO" : Port.Trim();
        FfbGainPct = Clamp(FfbGainPct, 0, 150);
        FfbMaxPowerPct = Clamp(FfbMaxPowerPct, 5, 100);
        FfbSmoothingMs = Clamp(FfbSmoothingMs, 0, 100);
        FfbForceDeadzonePct = Clamp(FfbForceDeadzonePct, 0, 50);
        ExtraSpringPct = Clamp(ExtraSpringPct, 0, 100);
        ExtraDampingPct = Clamp(ExtraDampingPct, 0, 100);
        ExtraFrictionPct = Clamp(ExtraFrictionPct, 0, 100);
        RotationDeg = Clamp(RotationDeg, 180, 1260);
        CountsPerRev = Clamp(CountsPerRev, 32, 20000);
        SteeringDeadzonePct = Clamp(SteeringDeadzonePct, 0, 25);
        SteeringSmoothingMs = Clamp(SteeringSmoothingMs, 0, 100);
        PedalGasMin = (int)Clamp(PedalGasMin, 0, 1023);
        PedalGasMax = (int)Clamp(PedalGasMax, 0, 1023);
        PedalBrakeMin = (int)Clamp(PedalBrakeMin, 0, 1023);
        PedalBrakeMax = (int)Clamp(PedalBrakeMax, 0, 1023);
        if (PedalGasMax <= PedalGasMin) PedalGasMax = Math.Min(1023, PedalGasMin + 1);
        if (PedalBrakeMax <= PedalBrakeMin) PedalBrakeMax = Math.Min(1023, PedalBrakeMin + 1);
        MotorMinPwm = (int)Clamp(MotorMinPwm, 0, 120);
        SoftStopKp = Clamp(SoftStopKp, 0, 2.55);
    }

    // ---- derived values ----
    [JsonIgnore] public int MaxPwm => (int)Math.Round(FfbMaxPowerPct * 2.55);
    [JsonIgnore] public int StopKp100 => (int)Math.Round(SoftStopKp * 100);
    [JsonIgnore] public double HalfRangeCounts => CountsPerRev * RotationDeg / 720.0; // half of the total travel in counts
    [JsonIgnore] public int HalfRangeCountsInt => Math.Max(10, (int)Math.Round(HalfRangeCounts));

    private static double Clamp(double v, double lo, double hi) => double.IsNaN(v) ? lo : Math.Min(hi, Math.Max(lo, v));
}
