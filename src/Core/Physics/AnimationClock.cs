namespace SkyFawkes.Physics;

/// <summary>
/// The effect's animation clock (DESIGN 2, Motion): how far a frame moves the motion on. It runs at the speed the
/// simulation runs at, so slow motion slows the plasma and time warp quickens it, up to <see cref="MaxSpeed"/> times
/// real time; faster warps hold it there. Paused, it stands still.
/// </summary>
public struct AnimationClock
{
    /// <summary>The fastest the motion runs, in multiples of real time. The sparks flicker 8 to 25 times a second at
    /// 1x, so at 10x most of that flicker is already faster than a frame.</summary>
    public const double MaxSpeed = 10.0;

    /// <summary>Real seconds over which <see cref="MeasuredRate"/> is taken.</summary>
    public const double MeasureSeconds = 1.0;

    private double _windowReal;
    private double _windowAnimation;

    /// <summary>The speed of the last step: animation seconds per real second.</summary>
    public double Speed { get; private set; }

    /// <summary>Animation seconds per real second over the last complete <see cref="MeasureSeconds"/> of steps; 0
    /// until one is complete.</summary>
    public double MeasuredRate { get; private set; }

    /// <summary>The animation's speed for a simulation set to <paramref name="simulationSpeed"/> (0 is paused, 1 is
    /// real time) that reaches <paramref name="achievedFraction"/> of it (0..1; the game's simulation falls behind
    /// when its steps take longer than a frame): their product, from 0 to <see cref="MaxSpeed"/>.</summary>
    public static double SpeedFor(double simulationSpeed, double achievedFraction)
    {
        double fraction = double.IsFinite(achievedFraction) ? Math.Clamp(achievedFraction, 0.0, 1.0) : 1.0;
        double speed = simulationSpeed * fraction;
        return speed > 0.0 ? Math.Min(speed, MaxSpeed) : 0.0;
    }

    /// <summary>Advances the clock by <paramref name="realSeconds"/> of real time at the simulation's speed; returns
    /// the animation seconds to add to every effect's phase.</summary>
    public double Advance(double realSeconds, double simulationSpeed, double achievedFraction)
    {
        Speed = SpeedFor(simulationSpeed, achievedFraction);
        double real = realSeconds > 0.0 && double.IsFinite(realSeconds) ? realSeconds : 0.0;
        double step = real * Speed;
        _windowReal += real;
        _windowAnimation += step;
        if (_windowReal >= MeasureSeconds)
        {
            MeasuredRate = _windowAnimation / _windowReal;
            _windowReal = 0.0;
            _windowAnimation = 0.0;
        }

        return step;
    }
}
