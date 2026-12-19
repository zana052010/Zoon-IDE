namespace Zoon.UI.Physics;

/// <summary>
/// Физический решатель затухающей пружины второго порядка (damped harmonic oscillator)
/// для упругого нажатия кнопок жидкого стекла и плавного затухания эффектов.
/// </summary>
public sealed class SpringValue
{
    public double Value { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; set; }
    public double Stiffness { get; set; }
    public double Damping { get; set; }

    public SpringValue(double initial = 0.0, double stiffness = 320.0, double damping = 22.0)
    {
        Value = initial;
        Target = initial;
        Stiffness = stiffness;
        Damping = damping;
    }

    public bool IsSettled =>
        Math.Abs(Target - Value) < 0.001 && Math.Abs(Velocity) < 0.001;

    public void Impulse(double velocityDelta)
    {
        Velocity += velocityDelta;
    }

    public void Snap(double value)
    {
        Value = value;
        Target = value;
        Velocity = 0.0;
    }

    public double Step(double dt)
    {
        dt = Math.Clamp(dt, 0.001, 0.05);

        // Semi-implicit Euler integration with sub-stepping for stability
        const int subSteps = 2;
        var subDt = dt / subSteps;

        for (var i = 0; i < subSteps; i++)
        {
            var displacement = Value - Target;
            var acceleration = (-Stiffness * displacement) - (Damping * Velocity);
            Velocity += acceleration * subDt;
            Value += Velocity * subDt;
        }

        if (IsSettled)
        {
            Value = Target;
            Velocity = 0.0;
        }

        return Value;
    }
}
