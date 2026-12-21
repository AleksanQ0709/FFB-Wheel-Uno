using HIDMaestro;

namespace FFBWheel;

/// <summary>
/// Deterministic unit tests for the PID force model, the output pipeline, the serial frame parser
/// and the binary protocol. Run: FFBWheel.exe --selftest
/// </summary>
internal static class SelfTest
{
    private static int _passed;
    private static int _failed;

    public static int Run()
    {
        Console.WriteLine("FFBWheel self-test");
        Console.WriteLine("------------------");
        try
        {
            TestConstant();
            TestGainAndOutputPipeline();
            TestEnvelope();
            TestStartDelay();
            TestRamp();
            TestPeriodic();
            TestConditions();
            TestDeviceControls();
            TestSumAndClamp();
            TestExtraEffects();
            TestSerialFrames();
            TestDirectInputFlow();
            TestDirectStreamMode();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"EXCEPTION: {ex}");
            _failed++;
        }
        Console.WriteLine("------------------");
        Console.WriteLine($"PASSED: {_passed}, FAILED: {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ helpers

    private static void Check(string name, double expected, double actual, double tol = 1e-3)
    {
        bool ok = Math.Abs(expected - actual) <= tol;
        if (ok) _passed++;
        else _failed++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}: expected {expected:F4}, got {actual:F4}");
    }

    private static void CheckTrue(string name, bool condition, string detail = "")
    {
        if (condition) _passed++;
        else _failed++;
        Console.WriteLine($"  [{(condition ? "PASS" : "FAIL")}] {name} {detail}");
    }

    private static void PutU16(byte[] d, int o, ushort v)
    {
        d[o] = (byte)(v & 0xFF);
        d[o + 1] = (byte)(v >> 8);
    }

    private static void PutU32(byte[] d, int o, uint v)
    {
        d[o] = (byte)(v & 0xFF);
        d[o + 1] = (byte)((v >> 8) & 0xFF);
        d[o + 2] = (byte)((v >> 16) & 0xFF);
        d[o + 3] = (byte)((v >> 24) & 0xFF);
    }

    private static byte[] SetEffect(byte ebi, PidEffectType type, ushort durationMs, ushort startDelayMs = 0, byte gain = 255)
    {
        var d = new byte[21];
        d[0] = ebi;
        d[1] = (byte)type;
        PutU16(d, 2, durationMs);
        PutU16(d, 8, startDelayMs);
        d[10] = gain;
        return d;
    }

    private static byte[] Constant(byte ebi, short magnitude)
    {
        var d = new byte[3];
        d[0] = ebi;
        PutU16(d, 1, unchecked((ushort)magnitude));
        return d;
    }

    private static byte[] Ramp(byte ebi, short start, short end)
    {
        var d = new byte[5];
        d[0] = ebi;
        PutU16(d, 1, unchecked((ushort)start));
        PutU16(d, 3, unchecked((ushort)end));
        return d;
    }

    private static byte[] Periodic(byte ebi, short magnitude, short offset, ushort periodMs, uint phase)
    {
        var d = new byte[11];
        d[0] = ebi;
        PutU16(d, 1, unchecked((ushort)magnitude));
        PutU16(d, 3, unchecked((ushort)offset));
        PutU16(d, 5, periodMs);
        PutU32(d, 7, phase);
        return d;
    }

    private static byte[] Envelope(byte ebi, ushort attackLevel, ushort attackTimeMs, uint fadeLevel, uint fadeTimeMs)
    {
        var d = new byte[13];
        d[0] = ebi;
        PutU16(d, 1, attackLevel);
        PutU16(d, 3, attackTimeMs);
        PutU32(d, 5, fadeLevel);
        PutU32(d, 9, fadeTimeMs);
        return d;
    }

    private static byte[] Condition(byte ebi, byte blockOffset, short center, short posCoeff, short negCoeff, ushort posSat, ushort negSat, ushort deadband)
    {
        var d = new byte[14];
        d[0] = ebi;
        d[1] = blockOffset;
        PutU16(d, 2, unchecked((ushort)center));
        PutU16(d, 4, unchecked((ushort)posCoeff));
        PutU16(d, 6, unchecked((ushort)negCoeff));
        PutU16(d, 8, posSat);
        PutU16(d, 10, negSat);
        PutU16(d, 12, deadband);
        return d;
    }

    private static byte[] Operation(byte ebi, byte op, byte loops)
    {
        return new[] { ebi, op, loops };
    }

    private static void Send(PidFfbEngine e, byte reportId, byte[] payload, double now = 0)
    {
        e.HandleReport(HMOutputSource.HidOutput, reportId, payload, now);
    }

    private static void StartConstant(PidFfbEngine e, byte ebi, short magnitude, ushort duration = 0xFFFF, byte gain = 255, double now = 0)
    {
        Send(e, 0x11, SetEffect(ebi, PidEffectType.Constant, duration, 0, gain), now);
        Send(e, 0x15, Constant(ebi, magnitude), now);
        Send(e, 0x1A, Operation(ebi, 1, 0), now);
    }

    // ------------------------------------------------------------------ tests

    private static void TestConstant()
    {
        Console.WriteLine("Constant force");
        var e = new PidFfbEngine();
        StartConstant(e, 1, 5000);
        Check("magnitude 5000 -> 0.5", 0.5, e.Evaluate(0.0, 0, 0, 0));
        Check("still 0.5 later", 0.5, e.Evaluate(10.0, 0, 0, 0));

        var e2 = new PidFfbEngine();
        StartConstant(e2, 1, -10000);
        Check("negative magnitude -> -1.0", -1.0, e2.Evaluate(0.0, 0, 0, 0));

        var e3 = new PidFfbEngine();
        StartConstant(e3, 1, 10000, gain: 128);
        Check("effect gain 128/255", 128.0 / 255.0, e3.Evaluate(0.0, 0, 0, 0));

        var e4 = new PidFfbEngine();
        StartConstant(e4, 1, 10000);
        Send(e4, 0x1D, new byte[] { 128 });
        Check("device gain 128/255", 128.0 / 255.0, e4.Evaluate(0.0, 0, 0, 0));

        var e5 = new PidFfbEngine();
        Send(e5, 0x1A, Operation(1, 1, 0));
        Check("start without parameters -> 0", 0.0, e5.Evaluate(0.0, 0, 0, 0));
        Check("no errors on valid sequence", 0, e5.GetSnapshot(0).Errors);
    }

    private static void TestGainAndOutputPipeline()
    {
        Console.WriteLine("Output pipeline (gain / invert / deadzone / smoothing)");
        double sm = 0;
        Check("invert flips force", -0.5, ForceMath.Shape(0.5, invert: true, gainPct: 100, deadzonePct: 0, smoothingMs: 0, dt: 0.001, ref sm));
        Check("invert does not change magnitude", 0.5, Math.Abs(ForceMath.Shape(-0.5, invert: true, gainPct: 100, deadzonePct: 0, smoothingMs: 0, dt: 0.001, ref sm)));
        Check("gain 50%", 0.4, ForceMath.Shape(0.8, invert: false, gainPct: 50, deadzonePct: 0, smoothingMs: 0, dt: 0.001, ref sm));
        Check("gain 150% clamps to 1", 1.0, ForceMath.Shape(0.8, invert: false, gainPct: 150, deadzonePct: 0, smoothingMs: 0, dt: 0.001, ref sm));
        Check("deadzone kills small force", 0.0, ForceMath.Shape(0.05, invert: false, gainPct: 100, deadzonePct: 10, smoothingMs: 0, dt: 0.001, ref sm));
        Check("deadzone rescales", (0.5 - 0.1) / 0.9, ForceMath.Shape(0.5, invert: false, gainPct: 100, deadzonePct: 10, smoothingMs: 0, dt: 0.001, ref sm));
        Check("deadzone keeps sign", -Math.Abs((0.5 - 0.1) / 0.9), ForceMath.Shape(-0.5, invert: false, gainPct: 100, deadzonePct: 10, smoothingMs: 0, dt: 0.001, ref sm));

        sm = 0;
        double first = ForceMath.Shape(1.0, invert: false, gainPct: 100, deadzonePct: 0, smoothingMs: 10, dt: 0.001, ref sm);
        Check("smoothing first step alpha=dt/(tau+dt)", 0.001 / 0.011, first, 1e-4);
        for (int i = 0; i < 500; i++) first = ForceMath.Shape(1.0, invert: false, gainPct: 100, deadzonePct: 0, smoothingMs: 10, dt: 0.001, ref sm);
        Check("smoothing converges to target", 1.0, first, 0.01);

        Check("ToPermille 0.5", 500, ForceMath.ToPermille(0.5));
        Check("ToPermille -1", -1000, ForceMath.ToPermille(-1.0));
        Check("ToPermille clamps", 1000, ForceMath.ToPermille(1.7));
    }

    private static void TestEnvelope()
    {
        Console.WriteLine("Envelope (attack / fade / duration)");
        var e = new PidFfbEngine();
        Send(e, 0x11, SetEffect(1, PidEffectType.Constant, durationMs: 1000));
        Send(e, 0x15, Constant(1, 10000));
        Send(e, 0x12, Envelope(1, attackLevel: 0, attackTimeMs: 100, fadeLevel: 0, fadeTimeMs: 100));
        Send(e, 0x1A, Operation(1, 1, loops: 1));

        Check("attack 50% -> 0.5", 0.5, e.Evaluate(0.05, 0, 0, 0));
        Check("sustain -> 1.0", 1.0, e.Evaluate(0.50, 0, 0, 0));
        Check("fade 50% -> 0.5", 0.5, e.Evaluate(0.95, 0, 0, 0));
        Check("finished after duration", 0.0, e.Evaluate(1.05, 0, 0, 0));

        var e2 = new PidFfbEngine();
        Send(e2, 0x11, SetEffect(1, PidEffectType.Constant, durationMs: 0xFFFF));
        Send(e2, 0x15, Constant(1, 10000));
        Send(e2, 0x12, Envelope(1, attackLevel: 5000, attackTimeMs: 100, fadeLevel: 10000, fadeTimeMs: 0));
        Send(e2, 0x1A, Operation(1, 1, 0));
        Check("attack from 50% level starts at 0.5", 0.5, e2.Evaluate(0.0, 0, 0, 0));
        Check("attack reaches 1.0", 1.0, e2.Evaluate(0.1, 0, 0, 0));

        var e3 = new PidFfbEngine();
        Send(e3, 0x11, SetEffect(1, PidEffectType.Constant, durationMs: 1000));
        Send(e3, 0x15, Constant(1, 10000));
        Send(e3, 0x1A, Operation(1, 1, loops: 2)); // plays twice
        Check("loop: still active at 1.5 s", 1.0, e3.Evaluate(1.5, 0, 0, 0));
        Check("loop: ends after 2 s", 0.0, e3.Evaluate(2.1, 0, 0, 0));
    }

    private static void TestStartDelay()
    {
        Console.WriteLine("Start delay");
        var e = new PidFfbEngine();
        Send(e, 0x11, SetEffect(1, PidEffectType.Constant, durationMs: 0xFFFF, startDelayMs: 200));
        Send(e, 0x15, Constant(1, 10000));
        Send(e, 0x1A, Operation(1, 1, 0));
        Check("in delay -> 0", 0.0, e.Evaluate(0.1, 0, 0, 0));
        Check("after delay -> 1.0", 1.0, e.Evaluate(0.25, 0, 0, 0));
    }

    private static void TestRamp()
    {
        Console.WriteLine("Ramp force");
        var e = new PidFfbEngine();
        Send(e, 0x11, SetEffect(1, PidEffectType.Ramp, durationMs: 1000));
        Send(e, 0x16, Ramp(1, -10000, 10000));
        Send(e, 0x1A, Operation(1, 1, loops: 1));
        Check("ramp start", -1.0, e.Evaluate(0.0, 0, 0, 0));
        Check("ramp middle", 0.0, e.Evaluate(0.5, 0, 0, 0));
        Check("ramp 75%", 0.5, e.Evaluate(0.75, 0, 0, 0));
        Check("ramp ends", 0.0, e.Evaluate(1.1, 0, 0, 0));
    }

    private static void TestPeriodic()
    {
        Console.WriteLine("Periodic (waveforms)");
        PidFfbEngine Make(PidEffectType type, ushort periodMs)
        {
            var e = new PidFfbEngine();
            Send(e, 0x11, SetEffect(1, type, 0xFFFF));
            Send(e, 0x14, Periodic(1, 10000, 0, periodMs, 0));
            Send(e, 0x1A, Operation(1, 1, 0));
            return e;
        }

        var sine = Make(PidEffectType.Sine, 100);
        Check("sine +peak at 25 ms", 1.0, sine.Evaluate(0.025, 0, 0, 0));
        Check("sine zero at 50 ms", 0.0, sine.Evaluate(0.050, 0, 0, 0));
        Check("sine -peak at 75 ms", -1.0, sine.Evaluate(0.075, 0, 0, 0));

        var square = Make(PidEffectType.Square, 100);
        Check("square +1 at 20 ms", 1.0, square.Evaluate(0.020, 0, 0, 0));
        Check("square -1 at 70 ms", -1.0, square.Evaluate(0.070, 0, 0, 0));

        var tri = Make(PidEffectType.Triangle, 100);
        Check("triangle +1 at 25 ms", 1.0, tri.Evaluate(0.025, 0, 0, 0));
        Check("triangle -1 at 75 ms", -1.0, tri.Evaluate(0.075, 0, 0, 0));

        var saw = Make(PidEffectType.SawUp, 100);
        Check("saw up -0.5 at 25 ms", -0.5, saw.Evaluate(0.025, 0, 0, 0));
        Check("saw up +0.5 at 75 ms", 0.5, saw.Evaluate(0.075, 0, 0, 0));

        var off = new PidFfbEngine();
        Send(off, 0x11, SetEffect(1, PidEffectType.Sine, 0xFFFF));
        Send(off, 0x14, Periodic(1, 2500, 2500, 100, 0));
        Send(off, 0x1A, Operation(1, 1, 0));
        Check("offset + magnitude: 0.25 at phase 0", 0.25, off.Evaluate(0.0, 0, 0, 0), 2e-3);
        Check("offset + magnitude: 0.5 at quarter period", 0.5, off.Evaluate(0.025, 0, 0, 0), 2e-3);
    }

    private static void TestConditions()
    {
        Console.WriteLine("Conditions (spring / damper / inertia / friction)");

        PidFfbEngine MakeCond(PidEffectType type, short kPos, short kNeg, ushort satPos = 10000, ushort satNeg = 10000, ushort db = 0, short center = 0)
        {
            var e = new PidFfbEngine();
            Send(e, 0x11, SetEffect(1, type, 0xFFFF));
            Send(e, 0x13, Condition(1, 0, center, kPos, kNeg, satPos, satNeg, db));
            Send(e, 0x1A, Operation(1, 1, 0));
            return e;
        }

        var spring = MakeCond(PidEffectType.Spring, 5000, 5000);
        Check("spring pos +0.5 -> -0.25", -0.25, spring.Evaluate(0.0, 0.5, 0, 0));
        Check("spring pos -0.5 -> +0.25", 0.25, spring.Evaluate(0.0, -0.5, 0, 0));
        Check("spring centered -> 0", 0.0, spring.Evaluate(0.0, 0, 0, 0));

        var springDb = MakeCond(PidEffectType.Spring, 5000, 5000, db: 1000);
        Check("dead band inside -> 0", 0.0, springDb.Evaluate(0.0, 0.05, 0, 0));
        Check("dead band outside -> -0.1", -0.1, springDb.Evaluate(0.0, 0.3, 0, 0));

        var springSat = MakeCond(PidEffectType.Spring, 10000, 10000, satPos: 5000, satNeg: 3000);
        Check("negative saturation clamps restoring force", -0.3, springSat.Evaluate(0.0, 1.0, 0, 0));
        Check("positive saturation clamps restoring force", 0.5, springSat.Evaluate(0.0, -1.0, 0, 0));

        var springOffset = MakeCond(PidEffectType.Spring, 5000, 5000, center: 5000);
        Check("CP offset shifts center", 0.0, springOffset.Evaluate(0.0, 0.5, 0, 0));
        Check("CP offset: right of center", -0.25, springOffset.Evaluate(0.0, 1.0, 0, 0));

        var damper = MakeCond(PidEffectType.Damper, 5000, 5000);
        Check("damper vel +0.4 -> -0.2", -0.2, damper.Evaluate(0.0, 0, 0.4, 0));
        Check("damper vel -0.4 -> +0.2", 0.2, damper.Evaluate(0.0, 0, -0.4, 0));
        Check("damper at rest -> 0", 0.0, damper.Evaluate(0.0, 0.7, 0, 0));

        var inertia = MakeCond(PidEffectType.Inertia, 5000, 5000);
        Check("inertia accel +0.2 -> -0.1", -0.1, inertia.Evaluate(0.0, 0, 0, 0.2));

        var friction = MakeCond(PidEffectType.Friction, 4000, 4000);
        Check("friction vel +0.3 -> -0.4", -0.4, friction.Evaluate(0.0, 0, 0.3, 0));
        Check("friction vel -0.3 -> +0.4", 0.4, friction.Evaluate(0.0, 0, -0.3, 0));
        Check("friction at rest -> 0", 0.0, friction.Evaluate(0.0, 0, 0, 0));
    }

    private static void TestDeviceControls()
    {
        Console.WriteLine("Device control");
        var e = new PidFfbEngine();
        StartConstant(e, 1, 8000);
        Check("playing -> 0.8", 0.8, e.Evaluate(0.0, 0, 0, 0));

        Send(e, 0x1A, Operation(1, 3, 0));
        Check("stop -> 0", 0.0, e.Evaluate(0.0, 0, 0, 0));

        Send(e, 0x1A, Operation(1, 1, 0));
        Check("restart -> 0.8", 0.8, e.Evaluate(0.0, 0, 0, 0));

        Send(e, 0x1C, new byte[] { 5 }); // pause
        Check("pause -> 0", 0.0, e.Evaluate(0.0, 0, 0, 0));
        Send(e, 0x1C, new byte[] { 6 }); // continue
        Check("continue -> 0.8", 0.8, e.Evaluate(0.0, 0, 0, 0));

        Send(e, 0x1C, new byte[] { 2 }); // disable actuators
        Check("actuators disabled -> 0", 0.0, e.Evaluate(0.0, 0, 0, 0));
        Send(e, 0x1C, new byte[] { 1 }); // enable
        Check("actuators enabled -> 0.8", 0.8, e.Evaluate(0.0, 0, 0, 0));

        Send(e, 0x1B, new byte[] { 1 }); // block free
        Check("block freed -> 0", 0.0, e.Evaluate(0.0, 0, 0, 0));

        StartConstant(e, 2, 6000);
        Send(e, 0x1C, new byte[] { 4 }); // reset
        Check("device reset -> 0", 0.0, e.Evaluate(0.0, 0, 0, 0));
        Check("device reset clears gain", 255.0, e.GetSnapshot(0).DeviceGain);

        Send(e, 0x1C, new byte[] { 1 });
        StartConstant(e, 3, 6000);
        Send(e, 0x1A, Operation(4, 2, 0)); // start solo on block 4
        Check("start solo stops others", 0.0, e.Evaluate(0.0, 0, 0, 0));
        StartConstant(e, 4, 2000);
        Check("solo block alone -> 0.2", 0.2, e.Evaluate(0.0, 0, 0, 0));
    }

    private static void TestSumAndClamp()
    {
        Console.WriteLine("Effect mixing");
        var e = new PidFfbEngine();
        StartConstant(e, 1, 8000);
        StartConstant(e, 2, 5000);
        Check("sum clamps to +1", 1.0, e.Evaluate(0.0, 0, 0, 0));
        Send(e, 0x15, Constant(1, -8000));
        Check("opposite effects cancel", -0.3, e.Evaluate(0.0, 0, 0, 0), 1e-3);

        var bad = new PidFfbEngine();
        Send(bad, 0x11, new byte[] { 1, 1 }); // truncated
        bad.HandleReport(HMOutputSource.HidOutput, 0x15, new byte[] { 99, 0, 0 }, 0); // invalid EBI
        CheckTrue("malformed reports are counted, not crashing", bad.GetSnapshot(0).Errors >= 2, $"errors={bad.GetSnapshot(0).Errors}");
    }

    private static void TestExtraEffects()
    {
        Console.WriteLine("User extra effects");
        Check("extra spring 100% at +0.5 -> -0.5", -0.5, ForceMath.ExtraEffects(0.5, 0, 100, 0, 0), 1e-3);
        Check("extra damping 50% at vel 2.5 -> -0.5", -0.5, ForceMath.ExtraEffects(0, 2.5, 0, 50, 0), 1e-3);
        Check("extra friction 30% at vel 0.5 -> -0.3", -0.3, ForceMath.ExtraEffects(0, 0.5, 0, 0, 30), 1e-3);
        Check("extra effects at rest -> 0", 0.0, ForceMath.ExtraEffects(0, 0, 50, 50, 50), 1e-3);
    }

    /// <summary>
    /// Stream mode: a game that never creates an effect block (only Set Constant Force with EBI=0,
    /// as captured from the user's game — 4867 frames in 28 s, nothing else) must drive the wheel.
    /// </summary>
    private static void TestDirectStreamMode()
    {
        Console.WriteLine("Stream mode: Set Constant Force EBI=0 without effect blocks");
        var e = new PidFfbEngine();
        Send(e, 0x15, new byte[] { 0x00, 0x88, 0x13 }, now: 1.0); // 5000 -> 0.5
        Check("EBI=0 constant drives force immediately", 0.5, e.Evaluate(1.0, 0, 0, 0));
        Check("stream mode: 0 report errors", 0, e.GetSnapshot(1.0).Errors);
        Check("stream mode: 0 active blocks", 0, e.GetSnapshot(1.0).ActiveEffects);
        CheckTrue("snapshot flags direct stream", e.GetSnapshot(1.0).DirectStream);
        Check("snapshot carries direct magnitude", 5000, e.GetSnapshot(1.0).DirectMagnitude);

        // raw bytes from the real capture: 00FCFF = -4 (0xFFFC), 002306 = 0x0623 = 1571
        Send(e, 0x15, new byte[] { 0x00, 0xFC, 0xFF }, now: 1.002);
        Check("negative value -4 -> -0.0004", -0.0004, e.Evaluate(1.002, 0, 0, 0), 1e-6);
        Send(e, 0x15, new byte[] { 0x00, 0x23, 0x06 }, now: 1.004);
        Check("value 1571 -> 0.1571", 0.1571, e.Evaluate(1.004, 0, 0, 0), 1e-4);

        // silence: stream expires after 0.5 s
        Check("still valid at +0.3 s", 0.1571, e.Evaluate(1.304, 0, 0, 0), 1e-4);
        Check("expired at +0.6 s", 0.0, e.Evaluate(1.604, 0, 0, 0));
        CheckTrue("snapshot no longer direct after expiry", !e.GetSnapshot(1.604).DirectStream);

        // a real effect block takes over when the game uses normal PID effects
        var mix = new PidFfbEngine();
        Send(mix, 0x15, new byte[] { 0x00, 0x88, 0x13 }, now: 1.0);
        StartConstant(mix, 1, -4000, now: 1.0);
        Check("active effect block overrides stream", -0.4, mix.Evaluate(1.0, 0, 0, 0));
        Send(mix, 0x1A, Operation(1, 3, 0), now: 1.0);
        Check("stream resumes when block is stopped", 0.5, mix.Evaluate(1.0, 0, 0, 0));

        // rate estimation: frames at 1 kHz -> ~1000 Hz, 174 frames/s -> ~174
        var r = new PidFfbEngine();
        for (int i = 0; i < 50; i++) Send(r, 0x15, new byte[] { 0x00, 0x10, 0x27 }, now: 2.0 + i * 0.005);
        double rate = r.GetSnapshot(2.25).DirectRateHz;
        Check("rate ~200 Hz for 5 ms frames", 200.0, rate, 20.0);

        // direct frames must not be reported as errors
        var quiet = new PidFfbEngine();
        for (int i = 0; i < 100; i++) Send(quiet, 0x15, new byte[] { 0x00, 0x00, 0x00 }, now: 3.0 + i * 0.01);
        Check("100 zero frames -> 0 errors", 0, quiet.GetSnapshot(4.0).Errors);
    }
    private static byte[] Hex(string s) => Convert.FromHexString(s);

    /// <summary>
    /// Reproduces the exact packet sequence captured from Windows DirectInput (pid.dll) with
    /// SharpDX against the "DIY Formula EX FFB"-style descriptor:
    ///   DeviceReset(0x1C 04), DeviceGain(0x1D FF), SetConstant(EBI=0, 5000), SetEffect(EBI=1, Constant),
    ///   SetConstant(EBI=0, 7000), SetEffect(EBI=1), EffectOperation(EBI=1, Start, 1)
    /// pid.dll always writes type-specific parameters with EBI=0 first — they must be bound
    /// to the effect when Set Effect / Effect Operation Start names the real block index.
    /// </summary>
    private static void TestDirectInputFlow()
    {
        Console.WriteLine("DirectInput (pid.dll) flow: EBI=0 pending parameters");

        var e = new PidFfbEngine();
        Send(e, 0x1C, new byte[] { 0x04 });                              // Device Reset
        Send(e, 0x1D, new byte[] { 0xFF });                              // Device Gain 255
        Send(e, 0x15, new byte[] { 0x00, 0x88, 0x13 });                  // Set Constant EBI=0, 5000
        Send(e, 0x11, Hex("0101FFFF000000000000FFFF04FF1F0000FFFFFFFF")); // Set Effect EBI=1 Constant
        Send(e, 0x15, new byte[] { 0x00, 0x58, 0x1B });                  // Set Constant EBI=0, 7000
        Send(e, 0x11, Hex("0101FFFF000000000000FFFF04FF1F0000FFFFFFFF")); // Set Effect EBI=1 Constant
        Send(e, 0x1A, new byte[] { 0x01, 0x01, 0x01 });                  // Effect Operation Start EBI=1

        Check("pending constant 7000 bound to EBI=1", 0.7, e.Evaluate(1.0, 0, 0, 0));
        var snap = e.GetSnapshot(1.0);
        Check("canonical DirectInput flow: 0 report errors", 0, snap.Errors);
        Check("canonical DirectInput flow: 1 active effect", 1, snap.ActiveEffects);
        CheckTrue("canonical DirectInput flow: effect type Constant", snap.EffectSummary == "Constant", snap.EffectSummary);
        CheckTrue("Device Reset keeps actuators enabled", snap.ActuatorsEnabled);

        // SetParameters(... | Start): pid.dll writes the new magnitude with EBI=0 before Start.
        Send(e, 0x15, new byte[] { 0x00, 0xB8, 0x0B });                  // 3000
        Send(e, 0x1A, new byte[] { 0x01, 0x01, 0x01 });
        Check("update via EBI=0 pending + Start", 0.3, e.Evaluate(1.0, 0, 0, 0));

        // DisableActuators is a mute; EnableActuators restores the running effect.
        Send(e, 0x1C, new byte[] { 0x02 });
        Check("actuators disabled mutes output", 0.0, e.Evaluate(1.0, 0, 0, 0));
        Send(e, 0x1C, new byte[] { 0x01 });
        Check("actuators enabled restores output", 0.3, e.Evaluate(1.0, 0, 0, 0));

        Send(e, 0x1A, new byte[] { 0x01, 0x03, 0x00 });                  // Stop
        Check("stop EBI=1", 0.0, e.Evaluate(1.0, 0, 0, 0));

        // Pending periodic parameters (EBI=0) before Set Effect (type 4 = Sine).
        var p = new PidFfbEngine();
        Send(p, 0x14, new byte[] { 0x00, 0x88, 0x13, 0x00, 0x00, 0x64, 0x00, 0x00, 0x00, 0x00, 0x00 }); // mag 5000, period 100 ms
        Send(p, 0x11, SetEffect(1, PidEffectType.Sine, 0xFFFF));
        Send(p, 0x1A, new byte[] { 0x01, 0x01, 0x01 });
        Check("pending periodic sine: +0.5 at 25 ms", 0.5, p.Evaluate(0.025, 0, 0, 0), 2e-3);
        Check("pending periodic: 0 report errors", 0, p.GetSnapshot(0).Errors);

        // Pending condition parameters (EBI=0) before Set Effect (type 8 = Spring).
        var c = new PidFfbEngine();
        var cond = new byte[14];
        cond[0] = 0x00; // EBI = 0 (pending)
        cond[1] = 0x00; // parameter block offset 0
        PutU16(cond, 2, 0);       // CP offset 0
        PutU16(cond, 4, 5000);    // positive coefficient
        PutU16(cond, 6, 5000);    // negative coefficient
        PutU16(cond, 8, 10000);   // positive saturation
        PutU16(cond, 10, 10000);  // negative saturation
        PutU16(cond, 12, 0);      // dead band
        Send(c, 0x13, cond);
        Send(c, 0x11, SetEffect(1, PidEffectType.Spring, 0xFFFF));
        Send(c, 0x1A, new byte[] { 0x01, 0x01, 0x01 });
        Check("pending spring: pos +0.5 -> -0.25", -0.25, c.Evaluate(1.0, 0.5, 0, 0));
        Check("pending spring: 0 report errors", 0, c.GetSnapshot(0).Errors);

        // pending writes must not create phantom effects by themselves
        var ghost = new PidFfbEngine();
        Send(ghost, 0x15, new byte[] { 0x00, 0x88, 0x13 });
        Check("EBI=0 alone is not an effect", 0.0, ghost.Evaluate(1.0, 0, 0, 0));
        Check("EBI=0 alone is not an error", 0, ghost.GetSnapshot(1.0).Errors);
        Check("EBI=0 pending is tracked", 1, ghost.PendingKinds);
    }
    private static void TestSerialFrames()
    {
        Console.WriteLine("Serial protocol");
        var parser = new WheelFrameParser();
        byte[] payload = { 0x11, 0x22, 0x33, 0x44 };
        var frame = new List<byte> { 0x5A, 0xA5, 0x81, (byte)payload.Length };
        frame.AddRange(payload);
        frame.Add(WheelLink.Crc8(frame.ToArray().AsSpan(2)));

        byte type = 0;
        byte[]? got = null;
        foreach (byte b in frame)
        {
            if (parser.TryFeed(b, out type, out var p)) got = p;
        }
        CheckTrue("valid frame parsed", type == 0x81 && got != null && got.SequenceEqual(payload));

        // corrupted frame must be rejected
        var bad = new List<byte>(frame);
        bad[5] ^= 0xFF;
        bool accepted = false;
        foreach (byte b in bad)
        {
            if (parser.TryFeed(b, out _, out _)) accepted = true;
        }
        CheckTrue("corrupted frame rejected", !accepted);

        // resynchronisation after garbage
        var stream = new List<byte> { 0x00, 0x5A, 0x13, 0x5A };
        stream.AddRange(frame);
        accepted = false;
        foreach (byte b in stream)
        {
            if (parser.TryFeed(b, out type, out var p) && p.SequenceEqual(payload)) accepted = true;
        }
        CheckTrue("resync after garbage", accepted);

        // CRC reference vector: crc8("123456789") = 0xF4 for poly 0x07
        byte crc = WheelLink.Crc8("123456789"u8);
        Check("CRC-8/SMBUS check value 0xF4", 0xF4, crc);
    }
}
