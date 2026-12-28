using System;
using System.Threading;
using System.Threading.Tasks;

namespace CloudDock.Core;

/// <summary>
/// Fires <see cref="Idle"/> once after mounted file handles have been closed and no further closes
/// occur for a short quiet period. Used to return memory that was used for transient I/O buffers
/// after a burst of file access, even while the main window stays visible.
/// </summary>
public static class HandleActivityMonitor
{
    public const int QuietMilliseconds = 4000;

    private static long _lastActivityTicks = Environment.TickCount64;
    private static int _loopRunning;

    /// <summary>Raised on a thread-pool thread after handle-close activity has been quiet for <see cref="QuietMilliseconds"/>.</summary>
    public static event Action? Idle;

    public static void NotifyClosed()
    {
        Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);
        if (Interlocked.Exchange(ref _loopRunning, 1) == 0)
            _ = Task.Run(MonitorLoopAsync);
    }

    private static async Task MonitorLoopAsync()
    {
        while (true)
        {
            long quietFor = Environment.TickCount64 - Interlocked.Read(ref _lastActivityTicks);
            if (quietFor >= QuietMilliseconds)
            {
                Interlocked.Exchange(ref _loopRunning, 0);
                // Activity may have arrived between the check and the reset: continue monitoring.
                if (Environment.TickCount64 - Interlocked.Read(ref _lastActivityTicks) < QuietMilliseconds &&
                    Interlocked.Exchange(ref _loopRunning, 1) == 0)
                    continue;
                break;
            }
            int delay = (int)Math.Min(500, QuietMilliseconds - quietFor + 50);
            try { await Task.Delay(Math.Max(50, delay)).ConfigureAwait(false); }
            catch { break; }
        }

        try { Idle?.Invoke(); }
        catch (Exception ex) { Log.Write("HandleActivityMonitor.Idle handler error: " + ex.Message); }
    }
}
