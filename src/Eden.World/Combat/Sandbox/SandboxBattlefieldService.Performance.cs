using System.Diagnostics;
using Eden.Gameplay.Combat;

namespace Eden.World.Combat.Sandbox;

internal sealed partial class SandboxBattlefieldService
{
    // Owned by _gate. Keep only numeric samples, never references to ships or contacts.
    private readonly TickWindow _ticks = new();

    private sealed class TickWindow
    {
        private const int Capacity = SandboxBattlefieldRules.PerformanceWindow;
        private readonly (double Milliseconds, long Bytes)[] _values = new (double, long)[Capacity];
        private int _count;
        private int _volleys;
        private int _repairs;

        public void Reset()
        {
            Array.Clear(_values);
            _count = _volleys = _repairs = 0;
        }

        public void Record(long start, long bytes, int volleys, int repairs)
        {
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _values[_count++ % Capacity] = (ms, GC.GetAllocatedBytesForCurrentThread() - bytes);
            _volleys = volleys;
            _repairs = repairs;
        }

        public SandboxPerformance Read()
        {
            if (_count == 0)
            {
                return default;
            }
            int n = Math.Min(_count, Capacity);
            Span<double> timings = stackalloc double[n];
            double total = 0;
            long bytes = 0;
            for (int i = 0; i < n; i++)
            {
                var sample = _values[i];
                timings[i] = sample.Milliseconds;
                total += sample.Milliseconds;
                bytes += sample.Bytes;
            }
            timings.Sort();
            return new(_count, n, _values[(_count - 1) % Capacity].Milliseconds, total / n,
                timings[(int)Math.Ceiling(n * 0.95) - 1], timings[^1], (double)bytes / n, _volleys, _repairs);
        }
    }
}
