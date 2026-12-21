using System.Text;
using HIDMaestro;

namespace FFBWheel;

/// <summary>USB HID PID effect classes, in the order declared by the HIDMaestro PID block.</summary>
public enum PidEffectType
{
    None = 0,
    Constant = 1,
    Ramp = 2,
    Square = 3,
    Sine = 4,
    Triangle = 5,
    SawUp = 6,
    SawDown = 7,
    Spring = 8,
    Damper = 9,
    Inertia = 10,
    Friction = 11,
    Custom = 12,
}

public sealed class EffectEnvelope
{
    public double AttackLevel = 1.0; // 0..1
    public double AttackTime;        // seconds
    public double FadeLevel = 1.0;   // 0..1
    public double FadeTime;          // seconds

    public void Reset()
    {
        AttackLevel = 1.0;
        AttackTime = 0;
        FadeLevel = 1.0;
        FadeTime = 0;
    }
}

public sealed class ConditionParams
{
    public bool Set;
    public short Center;     // CP offset, -10000..10000
    public short PosCoeff;   // -10000..10000
    public short NegCoeff;
    public ushort PosSat;    // 0..10000
    public ushort NegSat;
    public ushort DeadBand;  // 0..10000

    public void Reset() => Set = false;

    public void CopyFrom(ConditionParams other)
    {
        Set = other.Set;
        Center = other.Center;
        PosCoeff = other.PosCoeff;
        NegCoeff = other.NegCoeff;
        PosSat = other.PosSat;
        NegSat = other.NegSat;
        DeadBand = other.DeadBand;
    }
}

public sealed class EffectBlock
{
    public int Index;
    public PidEffectType Type = PidEffectType.None;
    public bool Active;

    // Set Effect report
    public ushort DurationMs = 0xFFFF;       // 0 / 0xFFFF = infinite
    public ushort TriggerRepeatMs;
    public ushort SamplePeriodMs;
    public ushort StartDelayMs;
    public byte Gain = 255;
    public byte TriggerButton;
    public byte AxesEnable;
    public bool DirectionEnable;
    public double DirectionXDeg;
    public double DirectionYDeg;

    // Playback state
    public double PlayStartSec;   // absolute time (seconds) when playback starts (after start delay)
    public byte LoopsRemaining;   // from Effect Operation; 0 = infinite repeats

    // Effect parameters
    public short ConstantMagnitude;
    public short RampStart;
    public short RampEnd;
    public short PeriodicMagnitude;
    public short PeriodicOffset;
    public ushort PeriodicPeriodMs;
    public uint PeriodicPhase;
    public readonly EffectEnvelope Envelope = new();
    public readonly ConditionParams[] Conditions = [new(), new(), new(), new()];

    public void Reset()
    {
        Type = PidEffectType.None;
        Active = false;
        DurationMs = 0xFFFF;
        TriggerRepeatMs = 0;
        SamplePeriodMs = 0;
        StartDelayMs = 0;
        Gain = 255;
        TriggerButton = 0;
        AxesEnable = 0;
        DirectionEnable = false;
        DirectionXDeg = 0;
        DirectionYDeg = 0;
        PlayStartSec = 0;
        LoopsRemaining = 0;
        ConstantMagnitude = 0;
        RampStart = 0;
        RampEnd = 0;
        PeriodicMagnitude = 0;
        PeriodicOffset = 0;
        PeriodicPeriodMs = 0;
        PeriodicPhase = 0;
        Envelope.Reset();
        foreach (var c in Conditions) c.Reset();
    }
}

public readonly record struct ActiveEffectInfo(
    int Index,
    PidEffectType Type,
    bool Active,
    bool Running,
    short Magnitude,
    ushort PeriodMs,
    ushort DurationMs,
    byte Gain,
    ushort StartDelayMs,
    double AgeSec,
    bool PendingStart);

public readonly record struct PidSnapshot(
    int ActiveEffects,
    string EffectSummary,
    byte DeviceGain,
    bool ActuatorsEnabled,
    bool Paused,
    long Reports,
    int Errors,
    string LastEvent,
    IReadOnlyList<ActiveEffectInfo>? Effects = null,
    bool DirectStream = false,
    short DirectMagnitude = 0,
    double DirectRateHz = 0);

/// <summary>
/// Complete USB HID PID (force feedback) effect engine.
///
/// It consumes raw output reports produced by HIDMaestro for the virtual
/// "DIY Formula EX FFB" device and computes the resulting normalized wheel
/// torque in [-1..+1] at an arbitrary rate.
///
/// Supported reports (payload after report id, layout matches HidDescriptorBuilder.AddPidFfbBlock):
///   0x11 Set Effect          0x12 Set Envelope       0x13 Set Condition
///   0x14 Set Periodic        0x15 Set Constant Force 0x16 Set Ramp Force
///   0x1A Effect Operation    0x1B Block Free         0x1C Device Control
///   0x1D Device Gain
///
/// IMPORTANT — EBI 0 ("pending" parameters):
/// Windows DirectInput (pid.dll) does not wait for an effect block index before it sends
/// type-specific parameters. When a game creates or updates an effect, pid.dll first writes
/// Set Constant Force / Set Periodic / Set Ramp Force / Set Condition / Set Envelope with
/// Effect Block Index = 0, then Set Effect with the real EBI (or Effect Operation Start for
/// updates), and only then Start. Those EBI=0 packets are NOT errors: they are buffered here
/// and drained into the target effect when Set Effect / Effect Operation Start arrives.
/// </summary>
public sealed class PidFfbEngine
{
    public const int MaxBlocks = 40; // descriptor declares EBI 1..40

    private readonly EffectBlock[] _blocks = new EffectBlock[MaxBlocks + 1];
    private readonly EffectBlock _pending = new() { Index = 0 };
    private bool _pendingConstant;

    // Direct-input "stream mode": some games (via pid.dll) never create an effect block and
    // only stream Set Constant Force with EBI=0. In that case each fresh EBI=0 constant frame is
    // treated as the current force command (like the original v1 engine did).
    private int _directMagnitude;
    private double _directTime = -1;
    private readonly Queue<double> _directHistory = new();
    private bool _pendingPeriodic;
    private bool _pendingRamp;
    private bool _pendingEnvelope;
    private readonly bool[] _pendingCondition = new bool[4];
    private readonly object _gate = new();

    public byte DeviceGain { get; private set; } = 255;
    public bool ActuatorsEnabled { get; private set; } = true;
    public bool Paused { get; private set; }
    public long ReportsReceived { get; private set; }
    public int ReportErrors { get; private set; }
    public string LastEvent { get; private set; } = "ожидание эффектов";

    /// <summary>Optional log sink. Never call back into the engine from the handler.</summary>
    public event Action<string>? Log;

    public PidFfbEngine()
    {
        for (int i = 0; i <= MaxBlocks; i++) _blocks[i] = new EffectBlock { Index = i };
    }

    // ------------------------------------------------------------------ pending (EBI 0)

    private void ClearPending()
    {
        _pending.Reset();
        _pendingConstant = false;
        _pendingPeriodic = false;
        _pendingRamp = false;
        _pendingEnvelope = false;
        Array.Clear(_pendingCondition, 0, _pendingCondition.Length);
    }

    /// <summary>
    /// Copies parameters that pid.dll wrote with EBI=0 into the target effect and clears the
    /// pending buffer. Called when Set Effect or Effect Operation Start names the real EBI.
    /// </summary>
    private void ApplyPending(EffectBlock target)
    {
        if (target.Index == 0) return;

        if (_pendingConstant)
        {
            target.ConstantMagnitude = _pending.ConstantMagnitude;
            if (target.Type == PidEffectType.None) target.Type = PidEffectType.Constant;
        }
        if (_pendingPeriodic)
        {
            target.PeriodicMagnitude = _pending.PeriodicMagnitude;
            target.PeriodicOffset = _pending.PeriodicOffset;
            target.PeriodicPeriodMs = _pending.PeriodicPeriodMs;
            target.PeriodicPhase = _pending.PeriodicPhase;
            if (target.Type == PidEffectType.None) target.Type = PidEffectType.Sine;
        }
        if (_pendingRamp)
        {
            target.RampStart = _pending.RampStart;
            target.RampEnd = _pending.RampEnd;
            if (target.Type == PidEffectType.None) target.Type = PidEffectType.Ramp;
        }
        if (_pendingEnvelope)
        {
            target.Envelope.AttackLevel = _pending.Envelope.AttackLevel;
            target.Envelope.AttackTime = _pending.Envelope.AttackTime;
            target.Envelope.FadeLevel = _pending.Envelope.FadeLevel;
            target.Envelope.FadeTime = _pending.Envelope.FadeTime;
        }
        for (int i = 0; i < _pendingCondition.Length && i < _pending.Conditions.Length; i++)
        {
            if (_pendingCondition[i]) target.Conditions[i].CopyFrom(_pending.Conditions[i]);
        }

        ClearPending();
    }

    private bool HasPending => _pendingConstant || _pendingPeriodic || _pendingRamp || _pendingEnvelope
                               || _pendingCondition[0] || _pendingCondition[1] || _pendingCondition[2] || _pendingCondition[3];

    // ------------------------------------------------------------------ input

    public void HandleReport(HMOutputSource source, byte reportId, ReadOnlySpan<byte> data, double now)
    {
        lock (_gate)
        {
            ReportsReceived++;

            if (source == HMOutputSource.HidFeature)
            {
                if (reportId == 0x11 && data.Length >= 1)
                {
                    // Feature report "Create New Effect": block allocation itself is handled by HIDMaestro.
                    LastEvent = $"CreateNewEffect(type={data[0]})";
                }
                return;
            }
            if (source != HMOutputSource.HidOutput) return;

            switch (reportId)
            {
                case 0x11: HandleSetEffect(data); break;
                case 0x12: HandleSetEnvelope(data); break;
                case 0x13: HandleSetCondition(data); break;
                case 0x14: HandleSetPeriodic(data); break;
                case 0x15: HandleSetConstant(data, now); break;
                case 0x16: HandleSetRamp(data); break;
                case 0x1A: HandleEffectOperation(data, now); break;
                case 0x1B: HandleBlockFree(data); break;
                case 0x1C: HandleDeviceControl(data); break;
                case 0x1D: HandleDeviceGain(data); break;
                case 0x17:
                case 0x18:
                case 0x1E:
                    // Custom force / force samples are not used by racing games; recognised but ignored.
                    break;
                default:
                    ReportErrors++;
                    break;
            }
        }
    }

    private EffectBlock? Block(byte ebi)
    {
        if (ebi < 1 || ebi > MaxBlocks) return null;
        return _blocks[ebi];
    }

    private static short I16(ReadOnlySpan<byte> d, int o) => (short)(d[o] | (d[o + 1] << 8));
    private static ushort U16(ReadOnlySpan<byte> d, int o) => (ushort)(d[o] | (d[o + 1] << 8));
    private static uint U32(ReadOnlySpan<byte> d, int o) => (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24));

    private void HandleSetEffect(ReadOnlySpan<byte> d)
    {
        if (d.Length < 14) { ReportErrors++; return; }
        var b = Block(d[0]);
        if (b == null) { ReportErrors++; return; }

        int typeIndex = d[1];
        b.Type = typeIndex is >= 1 and <= 12 ? (PidEffectType)typeIndex : PidEffectType.None;
        b.DurationMs = U16(d, 2);
        b.TriggerRepeatMs = U16(d, 4);
        b.SamplePeriodMs = U16(d, 6);
        b.StartDelayMs = U16(d, 8);
        b.Gain = d[10];
        b.TriggerButton = d[11];
        byte dirBits = d[12];
        b.AxesEnable = (byte)(dirBits & 0x03);
        b.DirectionEnable = (dirBits & 0x04) != 0;
        if (d.Length >= 17)
        {
            b.DirectionXDeg = U16(d, 13) / 100.0;
            b.DirectionYDeg = U16(d, 15) / 100.0;
        }

        // pid.dll pre-writes the type-specific parameters with EBI=0; bind them to this effect.
        ApplyPending(b);

        LastEvent = $"SetEffect ebi={b.Index} type={b.Type} dur={b.DurationMs} delay={b.StartDelayMs} gain={b.Gain} dirEn={b.DirectionEnable}";
        Log?.Invoke($"[PID] {LastEvent}");
    }

    private void HandleSetEnvelope(ReadOnlySpan<byte> d)
    {
        if (d.Length < 13) { ReportErrors++; return; }
        bool isPending = d[0] == 0;
        var b = isPending ? _pending : Block(d[0]);
        if (b == null) { ReportErrors++; return; }

        b.Envelope.AttackLevel = Math.Clamp(U16(d, 1) / 10000.0, 0.0, 1.0);
        b.Envelope.AttackTime = U16(d, 3) / 1000.0;
        b.Envelope.FadeLevel = Math.Clamp(U32(d, 5) / 32767.0, 0.0, 1.0);
        b.Envelope.FadeTime = U32(d, 9) / 1000.0;
        if (isPending) _pendingEnvelope = true;

        LastEvent = $"SetEnvelope ebi={(isPending ? "pending" : b.Index.ToString())} attack={b.Envelope.AttackLevel:F2}/{b.Envelope.AttackTime * 1000:F0}ms fade={b.Envelope.FadeLevel:F2}/{b.Envelope.FadeTime * 1000:F0}ms";
        Log?.Invoke($"[PID] {LastEvent}");
    }

    private void HandleSetCondition(ReadOnlySpan<byte> d)
    {
        if (d.Length < 14) { ReportErrors++; return; }
        bool isPending = d[0] == 0;
        var b = isPending ? _pending : Block(d[0]);
        if (b == null) { ReportErrors++; return; }

        int offset = d[1] & 0x0F;
        if (offset > 3) offset &= 0x03;
        var c = b.Conditions[offset];
        c.Set = true;
        c.Center = I16(d, 2);
        c.PosCoeff = I16(d, 4);
        c.NegCoeff = I16(d, 6);
        c.PosSat = U16(d, 8);
        c.NegSat = U16(d, 10);
        c.DeadBand = U16(d, 12);
        if (isPending) _pendingCondition[offset] = true;

        LastEvent = $"SetCondition ebi={(isPending ? "pending" : b.Index.ToString())} blk={offset} center={c.Center} k+={c.PosCoeff} k-={c.NegCoeff} sat+={c.PosSat} sat-={c.NegSat} db={c.DeadBand}";
        Log?.Invoke($"[PID] {LastEvent}");
    }

    private void HandleSetPeriodic(ReadOnlySpan<byte> d)
    {
        if (d.Length < 11) { ReportErrors++; return; }
        bool isPending = d[0] == 0;
        var b = isPending ? _pending : Block(d[0]);
        if (b == null) { ReportErrors++; return; }

        b.PeriodicMagnitude = I16(d, 1);
        b.PeriodicOffset = I16(d, 3);
        b.PeriodicPeriodMs = U16(d, 5);
        b.PeriodicPhase = U32(d, 7);
        if (isPending) _pendingPeriodic = true;
        else if (b.Type == PidEffectType.None) b.Type = PidEffectType.Sine;
        // Do not log continuously changing periodic forces.
    }

    private void ResetDirect()
    {
        _directMagnitude = 0;
        _directTime = -1;
        _directHistory.Clear();
    }

    private bool AnyEffectActive()
    {
        for (int i = 1; i <= MaxBlocks; i++) if (_blocks[i].Active) return true;
        return false;
    }

    private void HandleDirectConstant(short magnitude, double now)
    {
        _directMagnitude = magnitude;
        _directTime = now;
        _directHistory.Enqueue(now);
        while (_directHistory.Count > 0 && now - _directHistory.Peek() > 0.25) _directHistory.Dequeue();
    }

    private double DirectRateHz(double now)
    {
        int n = 0;
        foreach (double t in _directHistory) if (now - t <= 0.25) n++;
        return n * 4.0;
    }

    private bool DirectFallbackActive(double now)
    {
        return _directTime >= 0 && (now - _directTime) <= 0.5 && !AnyEffectActive();
    }

    private void HandleSetConstant(ReadOnlySpan<byte> d, double now)
    {
        if (d.Length < 3) { ReportErrors++; return; }
        bool isPending = d[0] == 0;
        var b = isPending ? _pending : Block(d[0]);
        if (b == null) { ReportErrors++; return; }

        short magnitude = I16(d, 1);
        if (isPending)
        {
            b.ConstantMagnitude = magnitude;
            _pendingConstant = true;
            // Direct-input streaming fallback: remember it as the live command too.
            HandleDirectConstant(magnitude, now);
        }
        else
        {
            b.ConstantMagnitude = magnitude;
            if (b.Type == PidEffectType.None) b.Type = PidEffectType.Constant;
        }
    }



    private void HandleSetRamp(ReadOnlySpan<byte> d)
    {
        if (d.Length < 5) { ReportErrors++; return; }
        bool isPending = d[0] == 0;
        var b = isPending ? _pending : Block(d[0]);
        if (b == null) { ReportErrors++; return; }

        b.RampStart = I16(d, 1);
        b.RampEnd = I16(d, 3);
        if (isPending) _pendingRamp = true;
        else if (b.Type == PidEffectType.None) b.Type = PidEffectType.Ramp;
    }

    private void HandleEffectOperation(ReadOnlySpan<byte> d, double now)
    {
        if (d.Length < 3) { ReportErrors++; return; }
        var b = Block(d[0]);
        if (b == null) { ReportErrors++; return; }

        byte op = d[1];
        byte loops = d[2];
        switch (op)
        {
            case 1: // Start
            case 2: // Start Solo
                if (op == 2)
                {
                    for (int i = 1; i <= MaxBlocks; i++) _blocks[i].Active = false;
                }
                // pid.dll's SetParameters update path writes parameters with EBI=0 right
                // before Effect Operation Start (EBI=N): bind them before (re)starting.
                ApplyPending(b);
                b.Active = true;
                b.PlayStartSec = now + b.StartDelayMs / 1000.0;
                b.LoopsRemaining = loops;
                LastEvent = $"Start ebi={b.Index} type={b.Type} loops={(loops == 0 ? "inf" : loops.ToString())}";
                Log?.Invoke($"[PID] {LastEvent}");
                break;
            case 3: // Stop
                b.Active = false;
                LastEvent = $"Stop ebi={b.Index}";
                Log?.Invoke($"[PID] {LastEvent}");
                break;
            default:
                ReportErrors++;
                break;
        }
    }

    private void HandleBlockFree(ReadOnlySpan<byte> d)
    {
        if (d.Length < 1) { ReportErrors++; return; }
        if (d[0] == 0)
        {
            ClearPending();
            LastEvent = "BlockFree pending";
            return;
        }
        var b = Block(d[0]);
        if (b == null) { ReportErrors++; return; }
        b.Reset();
        LastEvent = $"BlockFree ebi={b.Index}";
        Log?.Invoke($"[PID] {LastEvent}");
    }

    private void HandleDeviceControl(ReadOnlySpan<byte> d)
    {
        if (d.Length < 1) { ReportErrors++; return; }
        switch (d[0])
        {
            case 1: ActuatorsEnabled = true; LastEvent = "EnableActuators"; break;
            case 2: ActuatorsEnabled = false; LastEvent = "DisableActuators"; break;
            case 3:
                for (int i = 1; i <= MaxBlocks; i++) _blocks[i].Active = false;
                LastEvent = "StopAllEffects";
                break;
            case 4:
                // pid.dll sends Device Reset right before the first Set Effect of a game.
                // After the reset actuators stay enabled (matching DirectInput / PadForge behaviour),
                // otherwise every effect would stay muted until the game sends Enable Actuators.
                for (int i = 1; i <= MaxBlocks; i++) _blocks[i].Reset();
                ClearPending();
                DeviceGain = 255;
                Paused = false;
                ActuatorsEnabled = true;
                LastEvent = "DeviceReset";
                break;
            case 5: Paused = true; LastEvent = "DevicePause"; break;
            case 6: Paused = false; LastEvent = "DeviceContinue"; break;
            default: ReportErrors++; return;
        }
        Log?.Invoke($"[PID] DeviceControl: {LastEvent}");
    }

    private void HandleDeviceGain(ReadOnlySpan<byte> d)
    {
        if (d.Length < 1) { ReportErrors++; return; }
        DeviceGain = d[0];
        LastEvent = $"DeviceGain={DeviceGain}";
    }

    // ------------------------------------------------------------------ force model

    /// <summary>
    /// Computes the normalized torque requested by all playing effects.
    /// position / velocity / acceleration are normalized: -1..+1 is full left / right lock,
    /// velocity is in full half-ranges per second, acceleration in half-ranges per second^2.
    /// </summary>
    public double Evaluate(double now, double position, double velocity, double acceleration)
    {
        lock (_gate)
        {
            // Pause freezes both playback and effect clocks.
            if (Paused) return 0.0;

            double sum = 0.0;
            for (int i = 1; i <= MaxBlocks; i++)
            {
                var b = _blocks[i];
                if (!b.Active || b.Type == PidEffectType.None) continue;

                double age = now - b.PlayStartSec;
                if (age < 0) continue; // start delay

                bool finite = b.DurationMs != 0 && b.DurationMs != 0xFFFF;
                double dur = b.DurationMs / 1000.0;
                double localAge = age;
                double env = 1.0;

                if (finite)
                {
                    double total = b.LoopsRemaining == 0 ? double.PositiveInfinity : dur * b.LoopsRemaining;
                    if (age >= total)
                    {
                        b.Active = false;
                        continue;
                    }
                    localAge = age % dur;
                    env = EnvelopeFactor(b.Envelope, localAge, dur);
                }
                else if (b.Envelope.AttackTime > 0 && age < b.Envelope.AttackTime)
                {
                    env = b.Envelope.AttackLevel + (1.0 - b.Envelope.AttackLevel) * (age / b.Envelope.AttackTime);
                }

                double value;
                switch (b.Type)
                {
                    case PidEffectType.Constant:
                        value = b.ConstantMagnitude / 10000.0;
                        break;

                    case PidEffectType.Ramp:
                    {
                        double frac = finite ? Math.Clamp(localAge / dur, 0.0, 1.0) : 0.0;
                        value = (b.RampStart + (b.RampEnd - b.RampStart) * frac) / 10000.0;
                        break;
                    }

                    case PidEffectType.Square:
                    case PidEffectType.Sine:
                    case PidEffectType.Triangle:
                    case PidEffectType.SawUp:
                    case PidEffectType.SawDown:
                    {
                        double period = b.PeriodicPeriodMs / 1000.0;
                        double phase = (b.PeriodicPhase / 32768.0) % 1.0;
                        double wave = PeriodicWave(b.Type, localAge, period, phase);
                        value = (b.PeriodicOffset + b.PeriodicMagnitude * wave) / 10000.0;
                        break;
                    }

                    case PidEffectType.Spring:
                    case PidEffectType.Damper:
                    case PidEffectType.Inertia:
                    case PidEffectType.Friction:
                        value = ConditionForce(b, position, velocity, acceleration);
                        env = 1.0; // envelopes are not defined for condition effects
                        break;

                    default:
                        value = 0.0;
                        break;
                }

                sum += value * env * (b.Gain / 255.0);
            }

            bool anyActive = false;
            for (int i = 1; i <= MaxBlocks; i++) { if (_blocks[i].Active) { anyActive = true; break; } }

            // Direct-input streaming fallback: the game only sends Set Constant Force with EBI=0
            // and never creates/starts an effect block (observed with some games through pid.dll).
            if (!anyActive && _directTime >= 0 && (now - _directTime) <= 0.5)
            {
                double v = _directMagnitude / 10000.0;
                if (v > 1.0) v = 1.0;
                if (v < -1.0) v = -1.0;
                sum = v;
            }

            // Disabled actuators mute the output (effects keep running and expiring).
            if (!ActuatorsEnabled) return 0.0;

            sum *= DeviceGain / 255.0;
            if (double.IsNaN(sum)) return 0.0;
            return Math.Clamp(sum, -1.0, 1.0);
        }
    }

    private static double EnvelopeFactor(EffectEnvelope e, double age, double dur)
    {
        double f = 1.0;
        if (e.AttackTime > 0 && age < e.AttackTime)
        {
            double u = Math.Clamp(age / e.AttackTime, 0.0, 1.0);
            f *= e.AttackLevel + (1.0 - e.AttackLevel) * u;
        }
        if (e.FadeTime > 0 && age > dur - e.FadeTime)
        {
            double u = Math.Clamp((dur - age) / e.FadeTime, 0.0, 1.0);
            f *= e.FadeLevel + (1.0 - e.FadeLevel) * u;
        }
        return f;
    }

    /// <summary>Returns a waveform value in [-1..+1]. phase is a fraction of the period.</summary>
    private static double PeriodicWave(PidEffectType type, double t, double period, double phase)
    {
        double ph = period > 1e-6 ? t / period + phase : phase;
        ph -= Math.Floor(ph);
        return type switch
        {
            PidEffectType.Square => ph < 0.5 ? 1.0 : -1.0,
            PidEffectType.Triangle => ph < 0.25 ? 4.0 * ph : ph < 0.75 ? 2.0 - 4.0 * ph : 4.0 * ph - 4.0,
            PidEffectType.SawUp => 2.0 * ph - 1.0,
            PidEffectType.SawDown => 1.0 - 2.0 * ph,
            _ => Math.Sin(2.0 * Math.PI * ph),
        };
    }

    private static double ConditionForce(EffectBlock b, double pos, double vel, double accel)
    {
        double total = 0.0;
        for (int i = 0; i < b.Conditions.Length; i++)
        {
            var c = b.Conditions[i];
            if (!c.Set) continue;
            total += ConditionBlockForce(b.Type, c, pos, vel, accel);
        }
        return total;
    }

    private static double ConditionBlockForce(PidEffectType type, ConditionParams c, double pos, double vel, double accel)
    {
        double kPos = c.PosCoeff / 10000.0;
        double kNeg = c.NegCoeff / 10000.0;
        double satPos = c.PosSat / 10000.0;
        double satNeg = c.NegSat / 10000.0;
        double db = c.DeadBand / 10000.0;
        double f = 0.0;

        switch (type)
        {
            case PidEffectType.Spring:
            {
                double d = pos - c.Center / 10000.0;
                if (d > db) f = -kPos * (d - db);
                else if (d < -db) f = -kNeg * (d + db);
                break;
            }
            case PidEffectType.Damper:
                f = vel >= 0 ? -kPos * vel : -kNeg * vel;
                break;
            case PidEffectType.Inertia:
                f = accel >= 0 ? -kPos * accel : -kNeg * accel;
                break;
            case PidEffectType.Friction:
                if (vel > db) f = -kPos;
                else if (vel < -db) f = kNeg;
                break;
        }

        if (f > satPos) f = satPos;
        if (f < -satNeg) f = -satNeg;
        return f;
    }

    // ------------------------------------------------------------------ status

    public PidSnapshot GetSnapshot(double now)
    {
        lock (_gate)
        {
            int active = 0;
            var sb = new StringBuilder();
            var list = new List<ActiveEffectInfo>();
            for (int i = 1; i <= MaxBlocks; i++)
            {
                var b = _blocks[i];
                if (b.Type == PidEffectType.None && !b.Active && b.ConstantMagnitude == 0 && b.PeriodicMagnitude == 0
                    && b.PeriodicPeriodMs == 0 && b.RampStart == 0 && b.RampEnd == 0) continue;

                bool playing = b.Active && (now - b.PlayStartSec) >= 0;
                if (b.Active)
                {
                    active++;
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append(b.Type);
                }

                short mag = b.Type switch
                {
                    PidEffectType.Ramp => (short)Math.Max(Math.Abs(b.RampStart), Math.Abs(b.RampEnd)),
                    PidEffectType.Square or PidEffectType.Sine or PidEffectType.Triangle or PidEffectType.SawUp or PidEffectType.SawDown => b.PeriodicMagnitude,
                    PidEffectType.Spring or PidEffectType.Damper or PidEffectType.Inertia or PidEffectType.Friction => b.Conditions[0].Set ? b.Conditions[0].PosCoeff : (short)0,
                    _ => b.ConstantMagnitude,
                };

                list.Add(new ActiveEffectInfo(
                    b.Index, b.Type, b.Active, playing, mag, b.PeriodicPeriodMs, b.DurationMs, b.Gain,
                    b.StartDelayMs, Math.Round(now - b.PlayStartSec, 3), b.Active && (now - b.PlayStartSec) < 0));
            }
            bool direct = DirectFallbackActive(now);
            return new PidSnapshot(
                active,
                sb.Length > 0 ? sb.ToString() : "-",
                DeviceGain,
                ActuatorsEnabled,
                Paused,
                ReportsReceived,
                ReportErrors,
                LastEvent,
                list,
                direct,
                direct ? (short)_directMagnitude : (short)0,
                direct ? Math.Round(DirectRateHz(now), 0) : 0.0);
        }
    }

    /// <summary>Number of pending (EBI=0) parameter packets waiting for their effect block.</summary>
    public int PendingKinds
    {
        get
        {
            lock (_gate)
            {
                int n = 0;
                if (_pendingConstant) n++;
                if (_pendingPeriodic) n++;
                if (_pendingRamp) n++;
                if (_pendingEnvelope) n++;
                for (int i = 0; i < _pendingCondition.Length; i++) if (_pendingCondition[i]) n++;
                return HasPending ? Math.Max(1, n) : 0;
            }
        }
    }

    public void StopAllEffects()
    {
        lock (_gate)
        {
            for (int i = 1; i <= MaxBlocks; i++) _blocks[i].Active = false;
        }
    }

    public void ResetAll()
    {
        lock (_gate)
        {
            for (int i = 0; i <= MaxBlocks; i++) _blocks[i].Reset();
            ClearPending();
            ResetDirect();
            DeviceGain = 255;
            ActuatorsEnabled = true;
            Paused = false;
        }
    }
}
