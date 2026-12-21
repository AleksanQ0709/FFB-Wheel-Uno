namespace FFBWheel;

/// <summary>Pure output pipeline: user effects, gain, deadzone, inversion and smoothing.</summary>
public static class ForceMath
{
    public const double MaxGainPct = 150.0;

    /// <summary>Extra "always on" user effects added to the game's FFB.</summary>
    public static double ExtraEffects(double pos, double vel, double springPct, double dampingPct, double frictionPct)
    {
        double spring = -(springPct / 100.0) * pos;
        double damping = -(dampingPct / 100.0) * Math.Clamp(vel / 2.5, -1.0, 1.0);
        double friction = -(frictionPct / 100.0) * Math.Tanh(vel / 0.15);
        return spring + damping + friction;
    }

    /// <summary>
    /// Applies gain, force deadzone, inversion and low-pass smoothing.
    /// invert flips ONLY the force, never the steering axis.
    /// </summary>
    public static double Shape(
        double force,
        bool invert,
        double gainPct,
        double deadzonePct,
        double smoothingMs,
        double dt,
        ref double smoothed)
    {
        double f = force * (Math.Clamp(gainPct, 0, MaxGainPct) / 100.0);

        double dz = Math.Clamp(deadzonePct, 0, 50) / 100.0;
        if (dz > 0)
        {
            double a = Math.Abs(f);
            f = a <= dz ? 0.0 : Math.Sign(f) * (a - dz) / (1.0 - dz);
        }

        if (invert) f = -f;
        f = Math.Clamp(f, -1.0, 1.0);

        if (smoothingMs > 0.01 && dt > 0)
        {
            double tau = smoothingMs / 1000.0;
            double alpha = Math.Clamp(dt / (tau + dt), 0.0, 1.0);
            smoothed += (f - smoothed) * alpha;
            f = smoothed;
        }
        else
        {
            smoothed = f;
        }

        return Math.Clamp(f, -1.0, 1.0);
    }

    /// <summary>Normalized force (-1..+1) to the signed per-mille command sent to the wheel.</summary>
    public static short ToPermille(double normalized)
    {
        return (short)Math.Round(Math.Clamp(normalized, -1.0, 1.0) * 1000.0);
    }
}
