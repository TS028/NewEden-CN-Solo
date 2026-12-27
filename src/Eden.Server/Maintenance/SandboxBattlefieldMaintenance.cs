using Eden.Gameplay.Combat;
using Eden.Infrastructure.Diagnostics;
using Eden.Infrastructure.Registration;

namespace Eden.Server.Maintenance;

[Injectable(InjectionType.Singleton)]
internal sealed class SandboxBattlefieldMaintenance(ISandboxBattlefield sandbox, TimeProvider clock) : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private ITimer? _timer;
    private int _running;

    internal void Start() => _timer ??= clock.CreateTimer(_ => Advance(), null, Interval, Interval);

    private void Advance()
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
        {
            return;
        }
        try
        {
            sandbox.Advance();
        }
        catch (Exception error)
        {
            ServerLog.Console.Error($"Sandbox battlefield tick failed: {error.Message}");
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    public void Dispose() => _timer?.Dispose();
}
