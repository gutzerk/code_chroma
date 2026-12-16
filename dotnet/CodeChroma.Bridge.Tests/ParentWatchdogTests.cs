using Xunit;

namespace CodeChroma.Bridge.Tests;

public class ParentWatchdogTests
{
    [Fact]
    public async Task Fires_once_the_parent_is_gone()
    {
        var alive = true;
        var fired = new TaskCompletionSource();

        var watch = ParentWatchdog.Start(1234, () => fired.TrySetResult(), TimeSpan.FromMilliseconds(10), _ => alive);
        alive = false;
        await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await watch;
        Assert.True(fired.Task.IsCompleted);
    }

    [Fact]
    public async Task Stays_quiet_while_the_parent_lives()
    {
        var fired = false;
        using var cts = new CancellationTokenSource();

        var watch = ParentWatchdog.Start(1234, () => fired = true, TimeSpan.FromMilliseconds(10), _ => true, cts.Token);
        await Task.Delay(100);
        cts.Cancel();

        await watch.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(fired);
    }

    [Fact]
    public void Reports_the_current_process_alive_and_a_bogus_pid_dead()
    {
        var self = ParentWatchdog.IsAlive(Environment.ProcessId);
        var bogus = ParentWatchdog.IsAlive(int.MaxValue);

        Assert.True(self);
        Assert.False(bogus);
    }
}
