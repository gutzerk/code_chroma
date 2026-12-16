using System.Text.Json.Nodes;
using CodeChroma.Bridge.Agents;
using CodeChroma.Bridge.Terminal;
using CodeChroma.Bridge.Tests.Support;
using static CodeChroma.Bridge.Tests.Support.FakeCliHarness;

namespace CodeChroma.Bridge.Tests.Agents;

/// <summary>A hooked session reads its status from hooks, so polling it never forks `ps`.</summary>
public sealed class HookedPollSkipsPsTests : IDisposable
{
    private readonly FakeCliHarness _cli = new();
    private int _psCalls;

    public void Dispose() => _cli.Dispose();

    private AgentSession Start()
    {
        _cli.Script(Hang());
        return new AgentSession(
            "hooked", new PtyLaunch([_cli.ExePath], _cli.Directory), "claude",
            foreground: pid => new ForegroundProcess(pid, args => { Interlocked.Increment(ref _psCalls); return args.Contains("tpgid=") ? "7" : "claude"; }));
    }

    [Fact]
    public async Task Hooked_session_polls_without_spawning_ps()
    {
        using var session = Start();
        session.ApplyHook(new JsonObject { ["hook_event_name"] = "UserPromptSubmit" });

        for (var i = 0; i < 5; i++) { session.PollStatus(); await Task.Delay(30); }

        Assert.Equal(0, _psCalls);
    }

    [Fact]
    public async Task Unhooked_session_still_probes_the_foreground()
    {
        using var session = Start();

        session.PollStatus();
        await Task.Delay(300);

        Assert.True(_psCalls > 0);
    }
}
