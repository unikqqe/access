using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Access.Views;

/// <summary>
/// A damped spring that drives one number towards <see cref="Target"/>, stepped on every frame WPF renders.
/// Springs keep their velocity when the target changes mid-flight, so interrupted motion (a second click, a
/// flick while the wheel is still settling) carries on smoothly instead of restarting from rest. Only
/// springs that are moving are stepped, and the frame hook is removed when none are.
/// </summary>
public sealed class Spring
{
    public double Value { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; private set; }

    /// <summary>Stiffness k (mass 1). Higher = quicker.</summary>
    public double Stiffness { get; set; }
    /// <summary>Damping ratio: 1 = critically damped (no overshoot), below 1 overshoots a little.</summary>
    public double DampingRatio { get; set; }
    /// <summary>Considered at rest once within this distance of the target (and nearly still).</summary>
    public double Precision { get; set; }

    public bool IsMoving { get; private set; }

    /// <summary>Raised after every step (and on <see cref="Snap"/>), with the new value.</summary>
    public event Action<double>? Changed;
    /// <summary>Raised once when the spring comes to rest on its target.</summary>
    public event Action? Settled;

    public Spring(double value = 0, double stiffness = 260, double dampingRatio = 1, double precision = 0.0005)
    {
        Value = Target = value;
        Stiffness = stiffness;
        DampingRatio = dampingRatio;
        Precision = precision;
    }

    /// <summary>Moves to <paramref name="target"/>, optionally replacing the current velocity (units per second).</summary>
    public void AnimateTo(double target, double? velocity = null)
    {
        Target = target;
        if (velocity is { } v) Velocity = v;
        if (Math.Abs(Value - Target) < Precision && Math.Abs(Velocity) < Precision * 10)
        {
            Snap(target);
            Settled?.Invoke();
            return;
        }
        if (!IsMoving)
        {
            IsMoving = true;
            SpringClock.Add(this);
        }
    }

    /// <summary>Jumps to <paramref name="value"/> and stops.</summary>
    public void Snap(double value)
    {
        Value = Target = value;
        Velocity = 0;
        Stop();
        Changed?.Invoke(Value);
    }

    /// <summary>Sets the value without stopping motion tracking (used while the pointer drags it).</summary>
    public void Hold(double value, double velocity)
    {
        Value = Target = value;
        Velocity = velocity;
        Stop();
        Changed?.Invoke(Value);
    }

    void Stop()
    {
        if (!IsMoving) return;
        IsMoving = false;
        SpringClock.Remove(this);
    }

    /// <summary>Advances <paramref name="dt"/> seconds. Returns false once at rest.</summary>
    internal bool Step(double dt)
    {
        var k = Stiffness * SpringClock.SpeedFactor;
        var c = 2 * Math.Sqrt(k) * DampingRatio;
        // Semi-implicit Euler in small fixed substeps: stable for stiff springs at any frame rate.
        var steps = Math.Max(1, (int)Math.Ceiling(dt / (1 / 480.0)));
        var h = dt / steps;
        for (var i = 0; i < steps; i++)
        {
            var a = -k * (Value - Target) - c * Velocity;
            Velocity += a * h;
            Value += Velocity * h;
        }
        if (Math.Abs(Value - Target) < Precision && Math.Abs(Velocity) < Precision * 10)
        {
            Value = Target;
            Velocity = 0;
            IsMoving = false;
            Changed?.Invoke(Value);
            Settled?.Invoke();
            return false;
        }
        Changed?.Invoke(Value);
        return true;
    }
}

/// <summary>Steps every moving <see cref="Spring"/> once per rendered frame, using the real time between frames.</summary>
static class SpringClock
{
    static readonly List<Spring> Active = new();
    static readonly List<Spring> Stepping = new();
    static TimeSpan _last;
    static bool _hooked;
#if DEBUG
    /// <summary>Debug benchmark: milliseconds spent stepping springs (and the layout they drive) per frame.</summary>
    public static readonly List<double> WorkMs = new();
#endif

    /// <summary>4× stiffer springs when Windows' "Show animations" is off: same motion, over quickly.</summary>
    public static double SpeedFactor { get; set; } = 1;

    public static void Add(Spring s)
    {
        if (!Active.Contains(s)) Active.Add(s);
        if (_hooked) return;
        _hooked = true;
        _last = TimeSpan.Zero;
        CompositionTarget.Rendering += OnRendering;
    }

    public static void Remove(Spring s) => Active.Remove(s);

    static void OnRendering(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        double dt;
        if (_last == TimeSpan.Zero) dt = 1 / 60.0;
        else
        {
            dt = (now - _last).TotalSeconds;
            if (dt <= 0) return;   // Rendering can fire more than once for the same frame
        }
        _last = now;
        dt = Math.Min(dt, 1 / 24.0);   // after a stall, don't jump: slow down instead

#if DEBUG
        var watch = System.Diagnostics.Stopwatch.StartNew();
#endif
        Stepping.Clear();
        Stepping.AddRange(Active);
        foreach (var s in Stepping)
            // A Settled handler may set the spring going again; only drop it if it is really at rest.
            if (s.IsMoving && !s.Step(dt) && !s.IsMoving) Active.Remove(s);

#if DEBUG
        var ms = watch.Elapsed.TotalMilliseconds;
        WorkMs.Add(ms);
#endif
        if (Active.Count == 0)
        {
            CompositionTarget.Rendering -= OnRendering;
            _hooked = false;
        }
    }

    /// <summary>
    /// WPF clocks its own animations at 60 fps unless told otherwise. Match the monitor, so storyboard fades
    /// keep up with the spring-driven motion on 120/144 Hz screens.
    /// </summary>
    public static void UseDisplayRefreshRate()
    {
        try
        {
            var mode = new DEVMODE { dmSize = (short)System.Runtime.InteropServices.Marshal.SizeOf<DEVMODE>() };
            var hz = EnumDisplaySettings(null, -1, ref mode) && mode.dmDisplayFrequency > 1 ? mode.dmDisplayFrequency : 60;
            Timeline.DesiredFrameRateProperty.OverrideMetadata(typeof(Timeline), new FrameworkPropertyMetadata { DefaultValue = Math.Clamp(hz, 60, 240) });
        }
        catch { /* keep WPF's default */ }
        if (!SystemParameters.ClientAreaAnimation) SpeedFactor = 4;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    struct DEVMODE
    {
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }
}

/// <summary>Small interpolation helpers for frame-driven motion.</summary>
static class Ease
{
    public static double Lerp(double a, double b, double t) => a + (b - a) * t;
    public static double Clamp01(double t) => t < 0 ? 0 : t > 1 ? 1 : t;
    /// <summary>0 until <paramref name="from"/>, 1 from <paramref name="to"/>, linear between.</summary>
    public static double Range(double t, double from, double to) => Clamp01((t - from) / (to - from));
    public static double OutCubic(double t) { t = Clamp01(t); return 1 - Math.Pow(1 - t, 3); }
    public static Rect Lerp(Rect a, Rect b, double t) =>
        new(Lerp(a.X, b.X, t), Lerp(a.Y, b.Y, t), Math.Max(0, Lerp(a.Width, b.Width, t)), Math.Max(0, Lerp(a.Height, b.Height, t)));
}
