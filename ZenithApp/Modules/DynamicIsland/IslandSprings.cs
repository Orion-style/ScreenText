using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ZenithApp.Modules.DynamicIsland;

/// <summary>
/// Physics-driven motion adapted from WinOrbit (GPL-3.0): every animated property behaves as a mass on a damped
/// spring rather than a fixed-duration curve, preserving velocity when retargeted mid-flight and unhooking from
/// <see cref="CompositionTarget.Rendering"/> automatically once all springs come to rest.
/// </summary>
internal static class IslandSprings
{
    private sealed class State
    {
        public required DependencyObject Target;
        public required DependencyProperty Property;
        public double X, V, To, Omega, Zeta, Rest, Delay;
        public Action? Done;
    }

    private readonly struct RefKey : IEquatable<RefKey>
    {
        public readonly DependencyObject Target;
        public readonly DependencyProperty Property;

        public RefKey(DependencyObject target, DependencyProperty property)
        {
            Target = target;
            Property = property;
        }

        public bool Equals(RefKey other) => ReferenceEquals(other.Target, Target) && other.Property == Property;
        public override bool Equals(object? obj) => obj is RefKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Target), Property.GlobalIndex);
    }

    private static readonly Dictionary<RefKey, State> Active = new();
    private static readonly List<KeyValuePair<RefKey, State>> ThisFrame = new();
    private static bool _hooked;
    private static TimeSpan _last = TimeSpan.Zero;
    private static double _frame = 1.0 / 60.0;
    private static int _late;
    private static double _least;

    public const double Smooth = 1.0;
    public const double Snappy = 0.74;

    public static void To(
        DependencyObject target,
        DependencyProperty property,
        double to,
        double response = 0.42,
        double damping = Snappy,
        Action? done = null,
        int delayMs = 0)
    {
        var key = new RefKey(target, property);
        if (response <= 0)
        {
            Active.Remove(key);
            (target as IAnimatable)?.BeginAnimation(property, null);
            target.SetValue(property, Fit(property, to));
            done?.Invoke();
            return;
        }

        if (!Active.ContainsKey(key) &&
            target.GetValue(property) is double current &&
            Math.Abs(current - to) < 0.001 &&
            done is null &&
            target is not IAnimatable { HasAnimatedProperties: true })
        {
            return;
        }

        var s = Begin(key);
        s.Delay = Math.Max(0, delayMs) / 1000.0;
        s.To = to;
        Tune(s, response, damping);
        s.Done = done;
        Hook();
    }

    public static double Within(double damping, double distance, double most)
    {
        distance = Math.Abs(distance);
        if (most <= 0) return 1.0;
        if (distance <= most) return damping;
        var share = Math.Log(distance / most);
        return Math.Max(damping, share / Math.Sqrt(Math.PI * Math.PI + share * share));
    }

    public static void Kick(
        DependencyObject target,
        DependencyProperty property,
        double velocity,
        double rest,
        double response = 0.34,
        double damping = 0.5)
    {
        var s = Begin(new RefKey(target, property));
        s.Delay = 0;
        s.To = rest;
        s.V += velocity;
        Tune(s, response, damping);
        Hook();
    }

    public static void Scale(
        ScaleTransform scaleTransform,
        double to,
        double response = 0.36,
        double damping = Snappy,
        Action? done = null)
    {
        To(scaleTransform, ScaleTransform.ScaleXProperty, to, response, damping, done);
        To(scaleTransform, ScaleTransform.ScaleYProperty, to, response, damping);
    }

    public static void Stop(DependencyObject target, DependencyProperty property) =>
        Active.Remove(new RefKey(target, property));

    public static void StopAllFor(DependencyObject target)
    {
        var keys = new List<RefKey>();
        foreach (var key in Active.Keys)
        {
            if (ReferenceEquals(key.Target, target))
            {
                keys.Add(key);
            }
        }
        foreach (var key in keys)
        {
            Active.Remove(key);
        }
        if (Active.Count == 0)
        {
            Unhook();
        }
    }

    private static State Begin(RefKey key)
    {
        if (Active.TryGetValue(key, out var s)) return s;
        var current = key.Target.GetValue(key.Property) is double d && !double.IsNaN(d) ? d : 0;
        (key.Target as IAnimatable)?.BeginAnimation(key.Property, null);
        key.Target.SetValue(key.Property, current);
        s = new State { Target = key.Target, Property = key.Property, X = current, To = current };
        Active[key] = s;
        return s;
    }

    private static void Tune(State s, double response, double damping)
    {
        s.Omega = 2 * Math.PI / Math.Max(0.05, response);
        s.Zeta = Math.Clamp(damping, 0.05, 1.0);
        var span = Math.Max(Math.Abs(s.To), Math.Abs(s.X - s.To));
        s.Rest = span <= 2.5 ? 0.002 : 0.4;
    }

    private static void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        _last = TimeSpan.Zero;
        _late = 0;
        CompositionTarget.Rendering += OnFrame;
    }

    private static void Unhook()
    {
        if (!_hooked) return;
        _hooked = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    private static void OnFrame(object? sender, EventArgs e)
    {
        var now = e is RenderingEventArgs r ? r.RenderingTime : TimeSpan.FromTicks(DateTime.UtcNow.Ticks);
        if (now == _last) return;
        var gap = _last == TimeSpan.Zero ? _frame : (now - _last).TotalSeconds;
        _last = now;
        if (gap <= 0) return;

        Learn(ref _frame, ref _late, ref _least, gap);
        var dt = Math.Min(gap, _frame);

        List<Action>? callbacks = null;
        ThisFrame.Clear();
        ThisFrame.AddRange(Active);

        foreach (var (key, s) in ThisFrame)
        {
            if (!Active.TryGetValue(key, out var current) || current != s) continue;
            if (s.Delay > 0 && (s.Delay -= dt) > 0) continue;

            Advance(ref s.X, ref s.V, s.To, s.Omega, s.Zeta, dt);
            if (Math.Abs(s.X - s.To) < s.Rest && Math.Abs(s.V) < s.Rest * 12)
            {
                s.X = s.To;
                s.V = 0;
                Active.Remove(key);
                if (s.Done is not null) (callbacks ??= new()).Add(s.Done);
            }

            s.Target.SetValue(s.Property, Fit(s.Property, s.X));
        }

        ThisFrame.Clear();
        if (Active.Count == 0) Unhook();
        if (callbacks is not null)
        {
            foreach (var callback in callbacks)
            {
                callback();
            }
        }
    }

    private static double Fit(DependencyProperty property, double value) =>
        value < 0 && (property == FrameworkElement.WidthProperty || property == FrameworkElement.HeightProperty)
            ? 0
            : value;

    private static void Learn(ref double frame, ref int late, ref double least, double gap)
    {
        if (gap < frame * 1.5)
        {
            frame += (gap - frame) * 0.1;
            late = 0;
        }
        else
        {
            least = late == 0 ? gap : Math.Min(least, gap);
            if (++late >= 6)
            {
                frame = least;
                late = 0;
            }
        }
        frame = Math.Clamp(frame, 1.0 / 240.0, 1.0 / 30.0);
    }

    private static void Advance(ref double x, ref double v, double to, double omega, double zeta, double dt)
    {
        var d = x - to;
        if (zeta >= 0.999)
        {
            var b = v + omega * d;
            var e = Math.Exp(-omega * dt);
            x = to + (d + b * dt) * e;
            v = (v - omega * b * dt) * e;
            return;
        }

        var wd = omega * Math.Sqrt(1 - zeta * zeta);
        var decay = Math.Exp(-zeta * omega * dt);
        var c = Math.Cos(wd * dt);
        var sn = Math.Sin(wd * dt);
        x = to + decay * (d * c + (v + zeta * omega * d) / wd * sn);
        v = decay * (v * c - (zeta * omega * v + omega * omega * d) / wd * sn);
    }
}
