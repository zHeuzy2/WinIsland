namespace WinIsland;

/// <summary>A simple damped spring integrator for one scalar value.</summary>
internal sealed class Spring
{
    public double Value;
    public double Target;
    private double _vel;

    // Tunable so the island can switch between a calm (floating) and a
    // bouncier, "sticky" (attached) feel at runtime.
    public double Stiffness;
    public double Damping;

    public Spring(double stiffness = 200, double damping = 24, double initial = 0)
    {
        Stiffness = stiffness;
        Damping = damping;
        Value = initial;
        Target = initial;
    }

    /// <summary>Current velocity (units per second).</summary>
    public double Velocity => _vel;

    /// <summary>Advance the spring. Returns true while still moving.</summary>
    public bool Step(double dt)
    {
        double force = -Stiffness * (Value - Target) - Damping * _vel;
        _vel += force * dt;
        Value += _vel * dt;

        if (Math.Abs(Value - Target) < 0.0008 && Math.Abs(_vel) < 0.0008)
        {
            Value = Target;
            _vel = 0;
            return false;
        }
        return true;
    }
}
