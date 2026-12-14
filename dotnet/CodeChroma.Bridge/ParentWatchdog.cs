using System.Diagnostics;

namespace CodeChroma.Bridge;

/// <summary>Stops the bridge when the shell that launched it is gone, so a crashed or killed shell leaves no orphan bridge holding agent PTYs.</summary>
public static class ParentWatchdog
{
    /// <summary>Runs <paramref name="onParentGone"/> once the parent process has exited; returns the watch task.</summary>
    public static Task Start(int parentPid, Action onParentGone, TimeSpan? poll = null, Func<int, bool>? isAlive = null, CancellationToken ct = default)
    {
        var alive = isAlive ?? IsAlive;
        var interval = poll ?? TimeSpan.FromSeconds(2);
        return Task.Run(async () =>
        {
            try
            {
                while (alive(parentPid))
                    await Task.Delay(interval, ct);
                onParentGone();
            }
            catch (OperationCanceledException) { }
        }, ct);
    }

    /// <summary>True while the pid names a running process; a reused pid is not detected, but the poll catches the common crash.</summary>
    public static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
