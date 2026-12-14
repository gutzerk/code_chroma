using System.Text.Json;
using System.Text.Json.Nodes;
using CodeChroma.Bridge.Agents;
using CodeChroma.Bridge.Http;
using CodeChroma.Bridge.Skills;
using CodeChroma.Bridge.Stores;
using CodeChroma.Bridge.Tests.Support;
using CodeChroma.Bridge.Workflows;
using CodeChroma.Bridge.Workspaces;
using static CodeChroma.Bridge.Tests.Support.FakeCliHarness;

namespace CodeChroma.Bridge.Tests.Workflows;

/// <summary>The workflow runner against a scripted fake CLI in a real throwaway git repo.</summary>
public sealed class WorkflowRunnerTests : IDisposable
{
    private readonly FakeCliHarness _cli = new();
    private readonly GitSandbox _repo = new();
    private readonly List<string> _events = [];
    private string? _session;
    private ProviderStore? _providers;
    private TranscriptUsage? _usage;

    private static string Say(string text) => "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"" + text + "\"}]}}";

    public void Dispose()
    {
        _cli.Dispose();
        _repo.Dispose();
    }

    private WorkflowRunner Runner()
    {
        var paths = UserPaths.Under(_repo.Sibling("stores"));
        var providers = _providers ??= new ProviderStore(paths);
        var resolver = new CliResolver(paths, providers, new CallSiteStore(paths, providers));
        var runtime = new RuntimeEnvironment(() => new RuntimeSettings(null, 10, new Dictionary<string, string> { ["claude"] = _cli.ExePath, ["codex"] = _cli.ExePath }));
        var agents = new SkillAgents(resolver, runtime, new SkillRunSettings { FlushIntervalSeconds = 0.02 });
        return new WorkflowRunner(_repo.Root, agents["workflow-step"], message => { lock (_events) _events.Add(message["event"]!.GetValue<string>()); }, _ => _session,
            agents["workflow-chat"], runId => "http://127.0.0.1:1/mcp/" + runId, (_, _) => _usage);
    }

    private void Define(params (string Id, string Kind)[] steps)
    {
        var def = new WorkflowDef
        {
            Id = "wf", Name = "Test flow",
            Steps = steps.Select(s => new WorkflowStep { Id = s.Id, Slug = s.Id, Kind = s.Kind, Prompt = s.Kind == "answer" ? "" : "do " + s.Id }).ToList(),
        };
        var dir = Path.Combine(_repo.Root, ".codechroma", "workflows");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "wf.json"), JsonSerializer.Serialize(def, WorkflowJson.Options));
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 800; i++)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        throw new TimeoutException("timed out waiting for " + what);
    }

    private static Task UntilState(WorkflowRunner runner, string runId, string state) =>
        Until(() => runner.Get(runId).State == state, "state " + state);

    private static StepRecord Step(Run run, string id) => run.Steps.Single(s => s.StepId == id);

    private string Worktree(string runId) => WorkflowRunner.WorktreeFor(_repo.Root, runId);

    [Fact]
    public async Task A_run_walks_its_steps_and_parks_on_the_review_gate_until_approved()
    {
        Define(("build", "agent"), ("check", "review"));
        _cli.Script(Stdout(Say("built")), Write("out.txt", "built\n"), ResultEvent(), Exit(0));
        var runner = Runner();

        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");
        var parked = runner.Get(started.Id);
        var approved = await runner.Review(started.Id, "approve", null);

        Assert.Equal("done", approved.State);
        Assert.Equal("done", Step(approved, "build").Status);
        Assert.Equal("done", Step(approved, "check").Status);
        Assert.Equal("check", parked.CurrentStepId);
        Assert.Equal("needs_you", Step(parked, "check").Status);
        Assert.Contains("built", Step(approved, "build").Output);
        Assert.NotNull(Step(approved, "build").CheckpointRef);
        Assert.Contains("1 file changed", Step(approved, "build").DiffStat);
        Assert.Contains("run.done", _events);
        Assert.Single(approved.Attempts);
        Assert.Null(approved.CurrentStepId);
    }

    [Fact]
    public async Task Sending_a_review_back_reruns_the_agent_step_with_the_note_and_returns_to_the_gate()
    {
        Define(("build", "agent"), ("check", "review"));
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        var sent = await runner.Review(started.Id, "sendBack", "rename the helper");
        await Until(() => _cli.Invocations().Count == 2, "second launch");
        await UntilState(runner, started.Id, "needs_you");

        Assert.Equal("running", sent.State);
        Assert.Contains("rename the helper", _cli.Invocations()[1]["args"]!.ToJsonString());
        Assert.Contains("sent back: rename the helper", Step(runner.Get(started.Id), "build").Output);
    }

    [Fact]
    public async Task Stop_now_kills_the_step_and_keeps_the_partial_diff_uncommitted()
    {
        Define(("build", "agent"), ("later", "agent"));
        _cli.Script(Write("partial.txt", "half\n"), Stdout(Say("working")), Hang());
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => File.Exists(Path.Combine(Worktree(started.Id), "partial.txt")), "partial file");
        var headBefore = GitSandbox.GitIn(Worktree(started.Id), "rev-parse", "HEAD").Trim();

        var stopped = await runner.Stop(started.Id, "now");

        Assert.Equal("stopped", stopped.State);
        Assert.Equal("stopped", Step(stopped, "build").Status);
        Assert.Equal("pending", Step(stopped, "later").Status);
        Assert.True(File.Exists(Path.Combine(Worktree(started.Id), "partial.txt")));
        Assert.Contains("partial.txt", GitSandbox.GitIn(Worktree(started.Id), "status", "--porcelain"));
        Assert.Equal(headBefore, GitSandbox.GitIn(Worktree(started.Id), "rev-parse", "HEAD").Trim());
        Assert.Contains("1 file changed", Step(stopped, "build").DiffStat);
        Assert.Contains("run.stopping", _events);
        Assert.Contains("run.stopped", _events);
    }

    [Fact]
    public async Task A_stopped_step_resumes_in_its_saved_session_and_finishes_the_run()
    {
        Define(("build", "agent"));
        _session = "sess-42";
        _cli.ScriptRuns([Write("partial.txt", "half\n"), Hang()], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => File.Exists(Path.Combine(Worktree(started.Id), "partial.txt")), "partial file");
        var stopped = await runner.Stop(started.Id, "now");

        var resumed = runner.ResumeFrom(started.Id, "build");
        await UntilState(runner, started.Id, "done");

        Assert.Equal("sess-42", Step(stopped, "build").SessionId);
        Assert.Equal("running", resumed.State);
        Assert.Contains("--resume", _cli.Invocations()[1]["args"]!.ToJsonString());
        Assert.Contains("sess-42", _cli.Invocations()[1]["args"]!.ToJsonString());
    }

    [Fact]
    public async Task Stop_after_the_step_holds_the_run_at_the_next_step_and_keep_running_clears_the_flag()
    {
        Define(("one", "agent"), ("two", "agent"), ("three", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(BlockUntilFile(release), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "first launch");

        var armed = await runner.Stop(started.Id, "afterStep");
        File.WriteAllText(release, "go");
        await UntilState(runner, started.Id, "held");
        var held = runner.Get(started.Id);
        var cleared = runner.KeepRunning(started.Id);

        Assert.Equal("one", armed.StopAfter);
        Assert.Equal("running", armed.State);
        Assert.Equal("two", held.CurrentStepId);
        Assert.Equal("done", Step(held, "one").Status);
        Assert.Equal("held", Step(held, "two").Status);
        Assert.Null(held.StopAfter);
        Assert.Null(cleared.StopAfter);
        Assert.Contains("run.held", _events);
        runner.Resume(started.Id);
        await UntilState(runner, started.Id, "done");
    }

    [Fact]
    public async Task A_breakpoint_holds_the_run_before_its_step_and_survives_the_resume()
    {
        Define(("one", "agent"), ("two", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(BlockUntilFile(release), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        runner.SetBreakpoint(started.Id, "two", true);
        File.WriteAllText(release, "go");

        await UntilState(runner, started.Id, "held");
        var held = runner.Get(started.Id);
        runner.Resume(started.Id);
        await UntilState(runner, started.Id, "done");

        Assert.Equal("two", held.CurrentStepId);
        Assert.Equal("held", Step(held, "two").Status);
        Assert.Equal(["two"], runner.Get(started.Id).Breakpoints);
        Assert.Equal(2, _cli.Invocations().Count);
    }

    [Fact]
    public async Task A_skipped_pending_step_is_passed_over_and_a_skipped_last_step_still_finishes_the_run()
    {
        Define(("one", "agent"), ("two", "agent"), ("three", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(BlockUntilFile(release), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "first launch");

        runner.Skip(started.Id, "two");
        runner.Skip(started.Id, "three");
        File.WriteAllText(release, "go");
        await UntilState(runner, started.Id, "done");

        var done = runner.Get(started.Id);
        Assert.Equal("skipped", Step(done, "two").Status);
        Assert.Equal("skipped", Step(done, "three").Status);
        Assert.Equal(1, _cli.Invocations().Count);
    }

    [Fact]
    public async Task Skipping_a_started_step_is_refused()
    {
        Define(("one", "agent"), ("two", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(BlockUntilFile(release), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "first launch");

        var error = Assert.Throws<BridgeException>(() => runner.Skip(started.Id, "one"));
        File.WriteAllText(release, "go");

        Assert.Equal(409, error.Status);
        await UntilState(runner, started.Id, "done");
    }

    [Fact]
    public async Task Skipping_the_held_step_moves_the_run_on_to_the_next_one()
    {
        Define(("one", "agent"), ("two", "agent"), ("three", "agent"));
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        runner.SetBreakpoint(started.Id, "two", true);
        await UntilState(runner, started.Id, "held");

        runner.Skip(started.Id, "two");
        await UntilState(runner, started.Id, "done");

        Assert.Equal("skipped", Step(runner.Get(started.Id), "two").Status);
        Assert.Equal("done", Step(runner.Get(started.Id), "three").Status);
    }

    [Fact]
    public async Task A_workflow_with_inputs_refuses_a_run_without_them()
    {
        Define(("one", "agent"));
        var path = Path.Combine(_repo.Root, ".codechroma", "workflows", "wf.json");
        var def = JsonSerializer.Deserialize<WorkflowDef>(File.ReadAllText(path), WorkflowJson.Options)!;
        def.Inputs = [new WorkflowInput { Name = "pr", Label = "PR number" }];
        File.WriteAllText(path, JsonSerializer.Serialize(def, WorkflowJson.Options));
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();

        var error = await Assert.ThrowsAsync<BridgeException>(() => runner.Start("wf"));
        var started = await runner.Start("wf", new Dictionary<string, string> { ["pr"] = "42" });
        await UntilState(runner, started.Id, "done");

        Assert.Equal(400, error.Status);
        Assert.Equal("42", runner.Get(started.Id).Inputs["pr"]);
    }

    private void DefineSteps(params WorkflowStep[] steps)
    {
        var def = new WorkflowDef { Id = "wf", Name = "Test flow", Steps = steps.ToList() };
        var dir = Path.Combine(_repo.Root, ".codechroma", "workflows");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "wf.json"), JsonSerializer.Serialize(def, WorkflowJson.Options));
    }

    private static WorkflowStep Agent(string id, string agent = StepAgents.Handoff) => new() { Id = id, Slug = id, Kind = "agent", Prompt = "do " + id, Agent = agent };

    private ProviderStore Providers() => _providers ??= new ProviderStore(UserPaths.Under(_repo.Sibling("stores")));

    private string AddProvider(JsonObject payload) => Json.Str(Providers().Create(payload)["id"])!;

    [Fact]
    public async Task Each_agent_mode_launches_with_its_own_argv_and_a_continue_forks_its_source()
    {
        _session = "sess-1";
        DefineSteps(Agent("one", StepAgents.New), Agent("two", StepAgents.Continue), Agent("three", "continue:one"), Agent("four"));
        _cli.Script(Stdout(Say("marker-from-earlier")), ResultEvent(), Exit(0));
        var runner = Runner();

        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "done");
        var calls = _cli.Invocations();
        var run = runner.Get(started.Id);

        Assert.DoesNotContain("--resume", Args(calls[0]));
        Assert.Contains("\"--resume\",\"sess-1\",\"--fork-session\"", Args(calls[1]));
        Assert.DoesNotContain("Context from the previous step", Args(calls[1]));
        Assert.Contains("\"--resume\",\"sess-1\",\"--fork-session\"", Args(calls[2]));
        Assert.DoesNotContain("--resume", Args(calls[3]));
        Assert.Contains("marker-from-earlier", Args(calls[3]));
        Assert.Null(Step(run, "one").ResumedFrom);
        Assert.Equal("one", Step(run, "two").ResumedFrom);
        Assert.Equal("one", Step(run, "three").ResumedFrom);
        Assert.Null(Step(run, "four").ResumedFrom);
    }

    [Fact]
    public async Task A_finished_step_records_its_session_usage_and_each_step_its_chain_length()
    {
        _session = "sess-1";
        _usage = new TranscriptUsage(130_000, 1000, 400, 120_000, "claude-haiku-4-5");
        DefineSteps(Agent("one", StepAgents.New), Agent("two"), Agent("three", StepAgents.Continue), Agent("four", "continue:three"), Agent("five", "continue:one"));
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();

        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "done");
        var run = runner.Get(started.Id);
        var usage = Step(run, "one").Usage;

        Assert.NotNull(usage);
        Assert.Equal(130_000, usage.ContextTokens);
        Assert.Equal(120_000, usage.CacheReadTokens);
        Assert.Equal("claude-haiku-4-5", usage.Model);
        Assert.Equal(ModelSpecs.DefaultContextWindow, usage.ContextWindow);
        Assert.Equal([1, 1, 2, 3, 2], run.Steps.Select(s => s.ChainLength));
        Assert.All(run.Steps, s => Assert.True(s.ChainWarning));
    }

    [Theory]
    [InlineData(1, 100_000, false)]
    [InlineData(2, 120_000, false)]
    [InlineData(2, 120_001, true)]
    [InlineData(3, 0, false)]
    [InlineData(4, 0, true)]
    public void A_chain_warns_past_three_steps_or_sixty_percent_of_the_window(int chainLength, long contextTokens, bool warns)
    {
        var usage = new StepUsage { ContextTokens = contextTokens, ContextWindow = ModelSpecs.ContextWindow("claude-haiku-4-5") };

        var warning = WorkflowLimits.ChainWarning(chainLength, usage);

        Assert.Equal(warns, warning);
    }

    [Fact]
    public async Task A_step_input_is_appended_after_the_instructions_with_run_inputs_filled()
    {
        var step = new WorkflowStep { Id = "one", Slug = "one", Kind = "agent", Agent = StepAgents.New, Prompt = "look at {{pr}}", ExtraPrompt = "focus on the tests of {{pr}}", Input = new WorkflowInput { Name = "pr", Label = "PR" } };
        DefineSteps(step);
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();

        var started = await runner.Start("wf", new Dictionary<string, string> { ["pr"] = "42" });
        await UntilState(runner, started.Id, "done");

        Assert.Contains("look at 42\\n\\nfocus on the tests of 42", Args(_cli.Invocations()[0]));
    }

    [Fact]
    public async Task A_step_provider_and_model_reach_the_cli_env_and_argv()
    {
        var provider = AddProvider(new JsonObject { ["label"] = "Gateway", ["kind"] = "cli", ["adapter"] = "claude", ["base_url"] = "http://llm.local" });
        var onProvider = Agent("one", StepAgents.New);
        onProvider.Provider = provider;
        onProvider.Model = "gateway-model";
        var onModel = Agent("two", StepAgents.New);
        onModel.Model = "other-model";
        DefineSteps(onProvider, onModel);
        _cli.Script(["ANTHROPIC_BASE_URL", "ANTHROPIC_MODEL"], ResultEvent(), Exit(0));
        var runner = Runner();

        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "done");
        var calls = _cli.Invocations();

        Assert.Equal("http://llm.local", Json.Str(calls[0]["env"]!["ANTHROPIC_BASE_URL"]));
        Assert.Equal("gateway-model", Json.Str(calls[0]["env"]!["ANTHROPIC_MODEL"]));
        Assert.NotEqual("http://llm.local", Json.Str(calls[1]["env"]!["ANTHROPIC_BASE_URL"]));
        Assert.Contains("\"--model\",\"other-model\"", Args(calls[1]));
    }

    [Fact]
    public async Task A_continue_whose_source_has_no_session_stops_the_run_without_a_launch()
    {
        DefineSteps(Agent("one", StepAgents.New), Agent("two", StepAgents.Continue));
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();

        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "stopped");
        var run = runner.Get(started.Id);

        Assert.Single(_cli.Invocations());
        Assert.Equal("stopped", Step(run, "two").Status);
        Assert.Contains("✗ cannot continue two: one has no agent session", Step(run, "two").Output);
    }

    [Fact]
    public async Task A_continue_from_a_skipped_step_stops_the_run_without_a_launch()
    {
        _session = "sess-1";
        DefineSteps(Agent("one", StepAgents.New), Agent("two", StepAgents.New), Agent("three", "continue:two"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(BlockUntilFile(release), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "first launch");

        runner.Skip(started.Id, "two");
        File.WriteAllText(release, "go");
        await UntilState(runner, started.Id, "stopped");
        var run = runner.Get(started.Id);

        Assert.Single(_cli.Invocations());
        Assert.Contains("✗ cannot continue three: two was skipped", Step(run, "three").Output);
    }

    [Fact]
    public async Task A_provider_changed_to_a_non_claude_cli_after_save_stops_a_continue_at_run_time()
    {
        _session = "sess-1";
        var provider = AddProvider(new JsonObject { ["label"] = "Switching", ["kind"] = "cli", ["adapter"] = "claude" });
        var first = Agent("one", StepAgents.New);
        first.Provider = provider;
        var second = Agent("two", StepAgents.Continue);
        second.Provider = provider;
        DefineSteps(first, second);
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(BlockUntilFile(release), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "first launch");

        Providers().Update(provider, new JsonObject { ["adapter"] = "codex" });
        File.WriteAllText(release, "go");
        await UntilState(runner, started.Id, "stopped");
        var run = runner.Get(started.Id);

        Assert.Single(_cli.Invocations());
        Assert.Contains("✗ cannot continue two: only claude can continue a session", Step(run, "two").Output);
    }

    [Fact]
    public async Task A_handoff_step_gets_the_prior_output_while_a_new_one_does_not()
    {
        DefineSteps(Agent("one"), Agent("two"), Agent("three", StepAgents.New));
        _cli.Script(Stdout(Say("marker-from-earlier")), ResultEvent(), Exit(0));
        var runner = Runner();

        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "done");
        var calls = _cli.Invocations();

        Assert.DoesNotContain("marker-from-earlier", calls[0]["args"]!.ToJsonString());
        Assert.Contains("marker-from-earlier", calls[1]["args"]!.ToJsonString());
        Assert.DoesNotContain("marker-from-earlier", calls[2]["args"]!.ToJsonString());
    }

    [Fact]
    public async Task A_step_input_is_required_and_only_fills_its_own_step()
    {
        var first = new WorkflowStep { Id = "one", Slug = "one", Kind = "agent", Prompt = "look at {{pr}}", Input = new WorkflowInput { Name = "pr", Label = "PR number" } };
        var second = new WorkflowStep { Id = "two", Slug = "two", Kind = "agent", Prompt = "again {{pr}}" };
        DefineSteps(first, second);
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();

        var error = await Assert.ThrowsAsync<BridgeException>(() => runner.Start("wf"));
        var started = await runner.Start("wf", new Dictionary<string, string> { ["pr"] = "42" });
        await UntilState(runner, started.Id, "done");
        var calls = _cli.Invocations();

        Assert.Equal(400, error.Status);
        Assert.Contains("look at 42", calls[0]["args"]!.ToJsonString());
        Assert.Contains("again {{pr}}", calls[1]["args"]!.ToJsonString());
    }

    [Fact]
    public async Task A_review_step_may_have_an_empty_prompt_and_pause_before_becomes_a_breakpoint()
    {
        DefineSteps(Agent("one"), new WorkflowStep { Id = "two", Slug = "two", Kind = "agent", Prompt = "do two", PauseBefore = true }, new WorkflowStep { Id = "check", Slug = "check", Kind = "review" });
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();

        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "held");

        Assert.Equal(["two"], started.Breakpoints);
        Assert.Equal("two", runner.Get(started.Id).CurrentStepId);
    }

    [Fact]
    public async Task Send_back_reruns_the_configured_agent_step_instead_of_the_nearest_one()
    {
        DefineSteps(Agent("one"), Agent("two"), new WorkflowStep { Id = "check", Slug = "check", Kind = "review", SendBackTo = "one" });
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        await runner.Review(started.Id, "sendBack", "again");
        await Until(() => _cli.Invocations().Count == 3, "third launch");
        await UntilState(runner, started.Id, "needs_you");

        Assert.Contains("sent back: again", Step(runner.Get(started.Id), "one").Output);
        Assert.DoesNotContain("sent back", Step(runner.Get(started.Id), "two").Output);
    }

    [Fact]
    public async Task A_run_is_deleted_only_when_done_or_stopped_and_clear_finished_removes_the_rest()
    {
        Define(("one", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(BlockUntilFile(release), ResultEvent(), Exit(0));
        var runner = Runner();
        var running = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "first launch");

        var refused = Assert.Throws<BridgeException>(() => runner.DeleteRun(running.Id));
        File.WriteAllText(release, "go");
        await UntilState(runner, running.Id, "done");
        var other = await runner.Start("wf");
        await UntilState(runner, other.Id, "done");
        var cleared = runner.ClearFinished();

        Assert.Equal(409, refused.Status);
        Assert.Equal(2, cleared.Count);
        Assert.Empty(runner.List());
        Assert.False(Directory.Exists(Worktree(running.Id)));
        Assert.Contains("run.deleted", _events);
    }

    [Fact]
    public async Task Restart_wipes_the_attempt_and_runs_the_same_run_again_from_step_one()
    {
        Define(("one", "agent"));
        _cli.Script(Write("out.txt", "x\n"), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf", new Dictionary<string, string>());
        await UntilState(runner, started.Id, "done");

        var restarted = await runner.Restart(started.Id);
        await Until(() => _cli.Invocations().Count == 2, "restart launch");
        await UntilState(runner, started.Id, "done");

        Assert.Equal(started.Id, restarted.Id);
        Assert.Equal(1, runner.Get(started.Id).Attempt);
        Assert.Single(runner.Get(started.Id).Attempts);
        Assert.Equal("done", Step(runner.Get(started.Id), "one").Status);
    }

    [Fact]
    public void A_restart_maps_the_original_answers_onto_renamed_inputs()
    {
        var before = new WorkflowDef { Id = "wf", Name = "W", Steps = [new WorkflowStep { Id = "a", Slug = "a", Input = new WorkflowInput { Name = "i", Label = "Number" } }] };
        var after = new WorkflowDef { Id = "wf", Name = "W", Steps = [new WorkflowStep { Id = "a", Slug = "a", Input = new WorkflowInput { Name = "Number", Label = "Number" } }] };

        var carried = WorkflowRunner.CarryInputs(before, after, new Dictionary<string, string> { ["i"] = "2" });

        Assert.Equal("2", carried["Number"]);
    }

    [Fact]
    public async Task A_running_run_cannot_be_restarted()
    {
        Define(("one", "agent"));
        _cli.Script(Hang());
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "first launch");

        var refused = await Assert.ThrowsAsync<BridgeException>(() => runner.Restart(started.Id));
        await runner.Stop(started.Id, "now");

        Assert.Equal(409, refused.Status);
    }

    [Fact]
    public async Task A_workflow_is_deleted_only_when_none_of_its_runs_is_in_progress()
    {
        Define(("one", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(BlockUntilFile(release), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "first launch");

        var refused = Assert.Throws<BridgeException>(() => runner.DeleteWorkflow("wf"));
        File.WriteAllText(release, "go");
        await UntilState(runner, started.Id, "done");
        runner.DeleteWorkflow("wf");

        Assert.Equal(409, refused.Status);
        Assert.Null(runner.Store.GetWorkflow("wf"));
    }

    [Fact]
    public async Task A_breakpoint_on_a_started_step_is_refused()
    {
        Define(("one", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(BlockUntilFile(release), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "first launch");

        var error = Assert.Throws<BridgeException>(() => runner.SetBreakpoint(started.Id, "one", true));
        File.WriteAllText(release, "go");

        Assert.Equal(409, error.Status);
        await UntilState(runner, started.Id, "done");
    }

    [Fact]
    public async Task Pause_holds_the_step_output_and_resume_lets_it_finish()
    {
        Define(("one", "agent"));
        var lines = Enumerable.Range(1, 12).Select(i => Say("line" + i)).ToArray();
        _cli.Script(StdoutSlow(150, lines), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => Step(runner.Get(started.Id), "one").Output.Contains("line1"), "first line");

        var paused = runner.Pause(started.Id);
        await Task.Delay(400);
        var settled = Step(runner.Get(started.Id), "one").Output.Length;
        await Task.Delay(700);
        var later = Step(runner.Get(started.Id), "one").Output.Length;
        runner.Resume(started.Id);
        await UntilState(runner, started.Id, "done");

        Assert.Equal("paused", paused.State);
        Assert.Equal("paused", Step(paused, "one").Status);
        Assert.Equal(settled, later);
        Assert.Contains("line12", Step(runner.Get(started.Id), "one").Output);
        Assert.Contains("run.paused", _events);
        Assert.Contains("run.resumed", _events);
    }

    [Fact]
    public async Task A_failing_step_stops_the_run_with_the_error_in_its_output()
    {
        Define(("one", "agent"));
        _cli.Script(Stderr("boom"), Exit(3));
        var runner = Runner();

        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "stopped");

        Assert.Equal("stopped", Step(runner.Get(started.Id), "one").Status);
        Assert.Contains("boom", Step(runner.Get(started.Id), "one").Output);
    }

    [Fact]
    public async Task An_illegal_command_is_a_conflict_and_an_unknown_run_is_not_found()
    {
        Define(("one", "agent"), ("check", "review"));
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        var pause = Assert.Throws<BridgeException>(() => runner.Pause(started.Id));
        var missing = Assert.Throws<BridgeException>(() => runner.Get("run-nope"));

        Assert.Equal(409, pause.Status);
        Assert.Equal(404, missing.Status);
    }

    [Fact]
    public async Task A_restart_turns_an_active_persisted_run_into_a_stopped_one()
    {
        Define(("one", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(BlockUntilFile(release), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "first launch");

        var reborn = Runner();
        File.WriteAllText(release, "go");

        Assert.Equal("stopped", reborn.Get(started.Id).State);
        Assert.Equal(started.Id, reborn.List().Single().Id);
        Assert.True(File.Exists(Path.Combine(_repo.Root, ".codechroma", "runs", started.Id + ".json")));
        await runner.Idle(started.Id);
    }

    private static string Args(JsonObject invocation) => invocation["args"]!.ToJsonString();

    [Fact]
    public async Task A_message_resumes_the_last_step_session_without_changing_the_run()
    {
        Define(("implement", "agent"));
        _session = "sess-7";
        _cli.ScriptRuns([ResultEvent(), Exit(0)], [Stdout(Say("the answer")), ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "done");

        var reply = await runner.Message(started.Id, "run", "how did it go?");
        var calls = _cli.Invocations();
        var after = runner.Get(started.Id);

        Assert.Contains("the answer", reply.Reply);
        Assert.Equal(2, calls.Count);
        Assert.Contains("\"--resume\",\"sess-7\"", Args(calls[1]));
        Assert.DoesNotContain("--fork-session", Args(calls[1]));
        Assert.Contains("--mcp-config", Args(calls[1]));
        Assert.Equal("done", after.State);
        Assert.Equal(["user", "agent"], after.Messages.Select(m => m.Role));
        Assert.Contains("run.message", _events);
    }

    private const string AskOutput = "plan ready\\n```questions\\n- Which database?\\n  * postgres\\n  * sqlite\\n- Keep the old API?\\n```";

    private static List<string> ArgList(JsonObject invocation) => invocation["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();

    [Fact]
    public async Task An_answer_step_shows_the_asked_questions_and_the_next_step_gets_every_answer()
    {
        Define(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        _cli.ScriptRuns([Stdout(Say(AskOutput)), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");
        var parked = runner.Get(started.Id);

        runner.Answer(started.Id, ["use postgres", " "], "be quick");
        await UntilState(runner, started.Id, "done");

        var asking = ArgList(_cli.Invocations()[0]);
        var next = string.Join("\n", ArgList(_cli.Invocations()[1]));
        Assert.Equal("ask", parked.CurrentStepId);
        Assert.Equal(["Which database?", "Keep the old API?"], Step(parked, "ask").Questions!.Select(q => q.Text));
        Assert.Equal(["postgres", "sqlite"], Step(parked, "ask").Questions![0].Options!);
        Assert.Contains(asking, a => a.Contains("```questions") && a.Contains("ask_questions"));
        Assert.Equal("AskUserQuestion", asking[asking.IndexOf("--disallowedTools") + 1]);
        Assert.True(asking.FindIndex(a => a.Contains("do plan")) < asking.IndexOf("--disallowedTools"));
        Assert.True(asking.IndexOf("--disallowedTools") < asking.IndexOf("--mcp-config"));
        Assert.Contains("Questions from plan and the user's answers:\n1. Q:\n> Which database?\n   A: use postgres\n2. Q:\n> Keep the old API?\n   A: " + StepQuestions.NoAnswer + "\nAlso:\nbe quick", next);
        Assert.Contains("Context from the previous step (plan)", next);
        Assert.Equal(["use postgres", StepQuestions.NoAnswer], Step(runner.Get(started.Id), "ask").Answers!);
    }

    [Fact]
    public async Task An_answer_step_is_skipped_when_the_agent_asked_nothing()
    {
        Define(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        _cli.ScriptRuns([Stdout(Say("all clear")), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();

        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "done");
        var finished = runner.Get(started.Id);

        Assert.Equal("skipped", Step(finished, "ask").Status);
        Assert.Contains("plan asked no questions", Step(finished, "ask").Output);
        Assert.Equal(2, _cli.Invocations().Count);
    }

    [Fact]
    public async Task Questions_sent_through_ask_questions_win_over_a_questions_block()
    {
        Define(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.ScriptRuns([BlockUntilFile(release), Stdout(Say(AskOutput)), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "step launch");
        await CallStepTool(runner, started.Id, 0, "ask_questions", new JsonObject { ["questions"] = new JsonArray(new JsonObject { ["text"] = "Ship today?" }) });
        File.WriteAllText(release, "go");

        await UntilState(runner, started.Id, "needs_you");

        Assert.Equal(["Ship today?"], Step(runner.Get(started.Id), "ask").Questions!.Select(q => q.Text));
    }

    [Fact]
    public async Task A_question_report_becomes_the_answer_steps_question()
    {
        Define(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.ScriptRuns([BlockUntilFile(release), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "step launch");
        await ReportFromStep(runner, started.Id, 0, "question", "which database?");
        File.WriteAllText(release, "go");
        await UntilState(runner, started.Id, "needs_you");

        await runner.Review(started.Id, "approve", null);
        await Until(() => runner.Get(started.Id).CurrentStepId == "ask", "answer step");

        Assert.Equal(["which database?"], Step(runner.Get(started.Id), "ask").Questions!.Select(q => q.Text));
    }

    [Fact]
    public async Task An_answer_step_refuses_approve_and_bad_answers_and_stays_parked()
    {
        Define(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        _cli.ScriptRuns([Stdout(Say(AskOutput)), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        var approve = await Assert.ThrowsAsync<BridgeException>(() => runner.Review(started.Id, "approve", "ok"));
        var tooMany = Assert.Throws<BridgeException>(() => runner.Answer(started.Id, ["a", "b", "c"], null));
        var tooLong = Assert.Throws<BridgeException>(() => runner.Answer(started.Id, [new string('a', StepQuestions.MaxAnswerChars + 1)], null));

        Assert.Equal(409, approve.Status);
        Assert.Equal(400, tooMany.Status);
        Assert.Equal(400, tooLong.Status);
        Assert.Equal("needs_you", runner.Get(started.Id).State);
        Assert.Null(Step(runner.Get(started.Id), "ask").Answers);
    }

    [Fact]
    public async Task Answers_are_refused_when_the_run_is_not_waiting_on_an_answer_step()
    {
        Define(("build", "agent"), ("check", "review"));
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        var error = Assert.Throws<BridgeException>(() => runner.Answer(started.Id, ["x"], null));

        Assert.Equal(409, error.Status);
    }

    [Fact]
    public async Task Sending_an_answer_step_back_reruns_the_asking_step_and_clears_its_old_questions()
    {
        Define(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        _cli.ScriptRuns([Stdout(Say(AskOutput)), ResultEvent(), Exit(0)], [Stdout(Say("now clear")), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        await runner.Review(started.Id, "sendBack", "postgres, and rethink the plan");
        await UntilState(runner, started.Id, "done");
        var finished = runner.Get(started.Id);

        Assert.Contains("postgres, and rethink the plan", Args(_cli.Invocations()[1]));
        Assert.Null(Step(finished, "plan").Questions);
        Assert.Equal("skipped", Step(finished, "ask").Status);
    }

    [Fact]
    public async Task A_resent_asking_step_parks_the_answer_step_again_with_its_new_questions()
    {
        Define(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        _cli.ScriptRuns([Stdout(Say(AskOutput)), ResultEvent(), Exit(0)], [Stdout(Say("```questions\\n- Ship today?\\n```")), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        await runner.Review(started.Id, "sendBack", "rethink");
        await Until(() => _cli.Invocations().Count == 2, "asker rerun");
        await UntilState(runner, started.Id, "needs_you");
        var reparked = Step(runner.Get(started.Id), "ask");

        Assert.Equal("needs_you", reparked.Status);
        Assert.Equal(["Ship today?"], reparked.Questions!.Select(q => q.Text));
        Assert.Null(reparked.Answers);
    }

    [Fact]
    public async Task A_redo_of_the_next_step_still_gets_the_answers()
    {
        Define(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        _cli.ScriptRuns([Stdout(Say(AskOutput)), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");
        runner.Answer(started.Id, ["use postgres"], null);
        await UntilState(runner, started.Id, "done");

        await runner.Redo(started.Id, "build", "shorter", null);
        await Until(() => _cli.Invocations().Count == 3, "redo launch");
        await UntilState(runner, started.Id, "done");

        Assert.Contains("use postgres", Args(_cli.Invocations()[2]));
    }

    private static WorkflowStep AnswerStep(string id) => new() { Id = id, Slug = id, Kind = StepAgents.AnswerKind, Prompt = "" };

    [Theory]
    [InlineData(StepAgents.New)]
    [InlineData(StepAgents.Continue)]
    public async Task The_next_step_gets_the_answers_in_new_and_continue_mode(string mode)
    {
        _session = "sess-1";
        DefineSteps(Agent("plan", StepAgents.New), AnswerStep("ask"), Agent("build", mode));
        _cli.ScriptRuns([Stdout(Say(AskOutput)), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        runner.Answer(started.Id, ["use postgres", "yes"], null);
        await UntilState(runner, started.Id, "done");

        var next = string.Join("\n", ArgList(_cli.Invocations()[1]));
        Assert.Contains("A: use postgres", next);
        Assert.Contains("A: yes", next);
    }

    [Fact]
    public async Task A_codex_step_asks_through_a_questions_block_without_claude_flags()
    {
        var provider = AddProvider(new JsonObject { ["label"] = "Codex", ["kind"] = "cli", ["adapter"] = "codex" });
        var plan = Agent("plan", StepAgents.New);
        plan.Provider = provider;
        DefineSteps(plan, AnswerStep("ask"), Agent("build", StepAgents.New));
        var said = "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"" + AskOutput + "\"}}";
        _cli.ScriptRuns([Stdout(said), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();

        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");
        var asking = ArgList(_cli.Invocations()[0]);

        Assert.Equal("ask", runner.Get(started.Id).CurrentStepId);
        Assert.Equal(["Which database?", "Keep the old API?"], Step(runner.Get(started.Id), "ask").Questions!.Select(q => q.Text));
        Assert.Contains(asking, a => a.Contains("```questions"));
        Assert.DoesNotContain("--disallowedTools", asking);
        Assert.DoesNotContain("--mcp-config", asking);
    }

    [Fact]
    public async Task Questions_and_answers_survive_a_bridge_restart()
    {
        Define(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        _cli.ScriptRuns([Stdout(Say(AskOutput)), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");
        await runner.Idle(started.Id);

        var reborn = Runner();
        var parked = reborn.Get(started.Id);
        reborn.Answer(started.Id, ["use postgres"], null);
        await UntilState(reborn, started.Id, "done");
        await reborn.Idle(started.Id);

        Assert.Equal("needs_you", parked.State);
        Assert.Equal(2, Step(parked, "ask").Questions!.Count);
        Assert.Contains("use postgres", Args(_cli.Invocations()[1]));
        Assert.Equal(["use postgres", StepQuestions.NoAnswer], Step(Runner().Get(started.Id), "ask").Answers!);
    }

    [Fact]
    public async Task A_run_view_returns_copies_of_the_questions_and_answers()
    {
        Define(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        _cli.ScriptRuns([Stdout(Say(AskOutput)), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");
        runner.Answer(started.Id, ["use postgres"], null);
        await UntilState(runner, started.Id, "done");
        var view = Step(runner.Get(started.Id), "ask");

        view.Questions!.Clear();
        view.Answers!.Clear();

        var fresh = Step(runner.Get(started.Id), "ask");
        Assert.Equal(2, fresh.Questions!.Count);
        Assert.Equal(2, fresh.Answers!.Count);
    }

    private async Task CallStepTool(WorkflowRunner runner, string runId, int invocation, string tool, JsonObject arguments)
    {
        var args = ArgList(_cli.Invocations()[invocation]);
        var config = JsonNode.Parse(args[args.IndexOf("--mcp-config") + 1])!["mcpServers"]![WorkflowRunner.McpServerName]!;
        await runner.HandleMcp(runId, config["headers"]!["Authorization"]!.GetValue<string>(), new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments },
        });
    }

    private Task ReportFromStep(WorkflowRunner runner, string runId, int invocation, string status, string note) =>
        CallStepTool(runner, runId, invocation, "report_status", new JsonObject { ["status"] = status, ["note"] = note });

    [Fact]
    public async Task A_step_that_reports_blocked_waits_for_the_user_and_approve_continues()
    {
        Define(("one", "agent"), ("two", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.ScriptRuns([BlockUntilFile(release), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "step launch");
        await ReportFromStep(runner, started.Id, 0, "blocked", "need the API key");
        File.WriteAllText(release, "go");

        await UntilState(runner, started.Id, "needs_you");
        var parked = runner.Get(started.Id);
        await runner.Review(started.Id, "approve", null);
        await UntilState(runner, started.Id, "done");

        Assert.Equal("needs_you", Step(parked, "one").Status);
        Assert.Contains("need the API key", Step(parked, "one").Output);
        Assert.Equal("pending", Step(parked, "two").Status);
        Assert.Equal("done", Step(runner.Get(started.Id), "one").Status);
        Assert.Equal("done", Step(runner.Get(started.Id), "two").Status);
    }

    [Fact]
    public async Task Approving_a_review_with_a_note_passes_it_to_the_next_agent_step()
    {
        Define(("build", "agent"), ("check", "review"), ("ship", "agent"));
        _cli.ScriptRuns([ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        await runner.Review(started.Id, "approve", "  keep the old API  ");
        await UntilState(runner, started.Id, "done");
        var finished = runner.Get(started.Id);

        Assert.Equal(2, _cli.Invocations().Count);
        Assert.Contains("Reviewer notes (approved check):\\nkeep the old API", Args(_cli.Invocations()[1]));
        Assert.Equal("keep the old API", Step(finished, "check").ReviewNote);
        Assert.Contains("--- approved with note: keep the old API ---", Step(finished, "check").Output);
    }

    [Fact]
    public async Task Approving_without_a_note_leaves_the_next_prompt_unchanged()
    {
        Define(("build", "agent"), ("check", "review"), ("ship", "agent"));
        _cli.ScriptRuns([ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        await runner.Review(started.Id, "approve", "   ");
        await UntilState(runner, started.Id, "done");

        Assert.DoesNotContain("Reviewer notes", Args(_cli.Invocations()[1]));
        Assert.Null(Step(runner.Get(started.Id), "check").ReviewNote);
    }

    [Fact]
    public async Task Approving_the_last_step_with_a_note_stores_it_and_finishes()
    {
        Define(("build", "agent"), ("check", "review"));
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        var approved = await runner.Review(started.Id, "approve", "looks good");

        Assert.Equal("done", approved.State);
        Assert.Equal("looks good", Step(approved, "check").ReviewNote);
    }

    [Fact]
    public async Task A_note_over_the_cap_is_refused_and_the_run_stays_parked()
    {
        Define(("build", "agent"), ("check", "review"));
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        var error = await Assert.ThrowsAsync<BridgeException>(() => runner.Review(started.Id, "approve", new string('x', ReviewNotes.MaxChars + 1)));

        Assert.Equal(400, error.Status);
        Assert.Equal("needs_you", runner.Get(started.Id).State);
        Assert.Null(Step(runner.Get(started.Id), "check").ReviewNote);
    }

    [Fact]
    public async Task A_redo_of_the_next_step_still_carries_the_review_note()
    {
        Define(("build", "agent"), ("check", "review"), ("ship", "agent"));
        _cli.ScriptRuns([ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");
        await runner.Review(started.Id, "approve", "keep the old API");
        await UntilState(runner, started.Id, "done");

        await runner.Redo(started.Id, "ship", "shorter", null);
        await Until(() => _cli.Invocations().Count == 3, "redo launch");
        await UntilState(runner, started.Id, "done");

        Assert.Contains("keep the old API", Args(_cli.Invocations()[2]));
        Assert.Contains("shorter", Args(_cli.Invocations()[2]));
    }

    [Fact]
    public async Task A_resumed_step_does_not_get_the_review_note_twice()
    {
        Define(("build", "agent"), ("check", "review"), ("ship", "agent"));
        _session = "sess-9";
        _cli.ScriptRuns([ResultEvent(), Exit(0)], [Write("partial.txt", "half\n"), Hang()], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");
        await runner.Review(started.Id, "approve", "keep the old API");
        await Until(() => File.Exists(Path.Combine(Worktree(started.Id), "partial.txt")), "partial file");
        await runner.Stop(started.Id, "now");

        runner.ResumeFrom(started.Id, "ship");
        await UntilState(runner, started.Id, "done");

        Assert.Contains("keep the old API", Args(_cli.Invocations()[1]));
        Assert.Contains("--resume", Args(_cli.Invocations()[2]));
        Assert.DoesNotContain("keep the old API", Args(_cli.Invocations()[2]));
    }

    [Fact]
    public async Task Approving_a_question_with_an_answer_passes_it_to_the_next_step()
    {
        Define(("one", "agent"), ("two", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.ScriptRuns([BlockUntilFile(release), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "step launch");
        await ReportFromStep(runner, started.Id, 0, "question", "which database?");
        File.WriteAllText(release, "go");
        await UntilState(runner, started.Id, "needs_you");

        await runner.Review(started.Id, "approve", "use postgres");
        await UntilState(runner, started.Id, "done");

        Assert.Contains(_cli.Invocations()[1]["args"]!.AsArray(), a => a!.GetValue<string>().Contains("one asked the user:\n> which database?\nThe user's answer:\nuse postgres"));
        Assert.Equal("use postgres", Step(runner.Get(started.Id), "one").ReviewNote);
    }

    [Fact]
    public async Task Sending_a_blocked_step_back_reruns_that_step_with_the_note()
    {
        Define(("one", "agent"), ("two", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.ScriptRuns([BlockUntilFile(release), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "step launch");
        await ReportFromStep(runner, started.Id, 0, "question", "which database?");
        File.WriteAllText(release, "go");
        await UntilState(runner, started.Id, "needs_you");

        await runner.Review(started.Id, "sendBack", "use postgres");
        await UntilState(runner, started.Id, "done");

        Assert.Equal(3, _cli.Invocations().Count);
        Assert.Contains("use postgres", _cli.Invocations()[1]["args"]!.ToJsonString() + _cli.Invocations()[1].ToJsonString());
        Assert.Null(Step(runner.Get(started.Id), "one").Report);
    }

    [Fact]
    public async Task A_done_report_or_no_report_completes_the_step_as_before()
    {
        Define(("one", "agent"), ("two", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.ScriptRuns([BlockUntilFile(release), ResultEvent(), Exit(0)], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "step launch");
        await ReportFromStep(runner, started.Id, 0, "done", "finished");
        File.WriteAllText(release, "go");

        await UntilState(runner, started.Id, "done");
        var finished = runner.Get(started.Id);

        Assert.Equal("done", Step(finished, "one").Status);
        Assert.Equal("done", Step(finished, "two").Status);
        Assert.Equal("done", Step(finished, "one").Report!.Status);
    }

    [Fact]
    public async Task A_claude_step_gets_the_mcp_config_and_the_report_instruction()
    {
        Define(("one", "agent"));
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();

        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "done");

        var invocation = _cli.Invocations()[0];
        Assert.Contains("--mcp-config", Args(invocation));
        Assert.Contains("report_status", invocation.ToJsonString());
    }

    [Fact]
    public async Task A_message_to_a_step_that_is_still_running_is_refused()
    {
        Define(("implement", "agent"), ("hello", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.ScriptRuns([BlockUntilFile(release), ResultEvent(), Exit(0)], [Stdout(Say("ok")), ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "step launch");

        var error = await Assert.ThrowsAsync<BridgeException>(() => runner.Message(started.Id, "run", "what will you do?"));
        var after = runner.Get(started.Id);
        var launches = _cli.Invocations().Count;
        File.WriteAllText(release, "go");
        await UntilState(runner, started.Id, "done");

        Assert.Equal(409, error.Status);
        Assert.Equal(1, launches);
        Assert.Empty(after.Messages);
    }

    [Fact]
    public async Task The_run_agent_mcp_can_pause_stop_and_only_propose_a_redo()
    {
        Define(("one", "agent"), ("two", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.ScriptRuns([BlockUntilFile(release), ResultEvent(), Exit(0)], [Stdout(Say("ok")), ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "step launch");
        var args = _cli.Invocations()[0]["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
        var config = JsonNode.Parse(args[args.IndexOf("--mcp-config") + 1])!["mcpServers"]![WorkflowRunner.McpServerName]!;
        var bearer = config["headers"]!["Authorization"]!.GetValue<string>();

        async Task<JsonObject> Call(string name, JsonObject arguments) => (await runner.HandleMcp(started.Id, bearer, new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = name, ["arguments"] = arguments },
        }))!;

        var listed = (await runner.HandleMcp(started.Id, bearer, new JsonObject { ["id"] = 1, ["method"] = "tools/list" }))!;
        var proposed = await Call("propose_redo", new JsonObject { ["from"] = "one", ["note"] = "better" });
        var paused = await Call("pause", []);
        var state = runner.Get(started.Id);
        var denied = await Assert.ThrowsAsync<BridgeException>(() => runner.HandleMcp(started.Id, "Bearer nope", new JsonObject { ["id"] = 1, ["method"] = "ping" }));
        var unknown = await Call("redo", []);
        runner.Resume(started.Id);
        File.WriteAllText(release, "go");
        await UntilState(runner, started.Id, "done");

        Assert.Equal(["pause", "stop", "propose_redo", "report_status", "ask_questions"], listed["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()));
        Assert.False(proposed["result"]!["isError"]!.GetValue<bool>());
        Assert.False(paused["result"]!["isError"]!.GetValue<bool>());
        Assert.True(unknown["result"]!["isError"]!.GetValue<bool>());
        Assert.Equal("paused", state.State);
        Assert.Equal("one", state.RedoProposal!.From);
        Assert.Equal(["one", "two"], state.RedoProposal.Card.Reruns);
        Assert.Equal("better", state.RedoProposal.Card.Note);
        Assert.Equal(401, denied.Status);
        Assert.Contains("run.redo.proposed", _events);
    }

    [Fact]
    public async Task Redo_sets_the_attempt_aside_keeps_earlier_steps_and_preserves_breakpoints()
    {
        Define(("one", "agent"), ("two", "agent"), ("three", "agent"));
        _cli.ScriptRuns([Write("one.txt", "1\n"), ResultEvent(), Exit(0)], [Write("two.txt", "2\n"), ResultEvent(), Exit(0)], [Write("two_v2.txt", "2b\n"), ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        runner.SetBreakpoint(started.Id, "three", true);
        await UntilState(runner, started.Id, "held");
        var before = runner.Get(started.Id);

        var redone = await runner.Redo(started.Id, "two", "use b", null);
        await Until(() => runner.Get(started.Id) is { State: "held", Attempt: 2 }, "second hold");
        var after = runner.Get(started.Id);
        var worktree = Worktree(started.Id);

        Assert.Equal("running", redone.State);
        Assert.Equal(2, after.Attempt);
        Assert.Equal([1, 2], after.Attempts.Select(a => a.N));
        Assert.Equal(started.Id + "/attempt-1", after.Attempts[0].Branch);
        Assert.Equal("workflow/" + started.Id, after.Attempts[1].Branch);
        Assert.Contains(started.Id + "/attempt-1", GitSandbox.GitIn(_repo.Root, "branch", "--list"));
        Assert.Contains("2", GitSandbox.GitIn(_repo.Root, "show", started.Id + "/attempt-1:two.txt"));
        Assert.Equal(3, after.Attempts[0].Steps!.Count);
        Assert.Equal("done", after.Attempts[0].Steps!.Single(s => s.StepId == "two").Status);
        Assert.Equal(["three"], after.Breakpoints);
        Assert.Equal("held", Step(after, "three").Status);
        Assert.Equal(1, Step(after, "one").FromAttempt);
        Assert.Equal(2, Step(after, "one").Attempt);
        Assert.Equal(Step(before, "one").Output, Step(after, "one").Output);
        Assert.Equal(Step(before, "one").CheckpointRef, Step(after, "one").CheckpointRef);
        Assert.StartsWith("--- redo note: use b ---", Step(after, "two").Output);
        Assert.Equal(2, Step(after, "two").Attempt);
        Assert.Null(Step(after, "two").FromAttempt);
        Assert.Equal("done", Step(after, "two").Status);
        Assert.True(File.Exists(Path.Combine(worktree, "one.txt")));
        Assert.False(File.Exists(Path.Combine(worktree, "two.txt")));
        Assert.True(File.Exists(Path.Combine(worktree, "two_v2.txt")));
        Assert.Equal(3, _cli.Invocations().Count);
        Assert.Contains("use b", Args(_cli.Invocations()[2]));
        Assert.Contains("run.redo.started", _events);
    }

    [Fact]
    public async Task Redo_forks_the_nearest_earlier_step_session_with_the_note_and_the_step_task()
    {
        _session = "sess-1";
        DefineSteps(Agent("one", StepAgents.New), Agent("two", StepAgents.New));
        _cli.Script(ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "done");

        await runner.Redo(started.Id, "two", "use b", null);
        await Until(() => runner.Get(started.Id) is { State: "done", Attempt: 2 }, "second attempt");
        var calls = _cli.Invocations();

        Assert.Equal(3, calls.Count);
        Assert.Contains("\"--resume\",\"sess-1\",\"--fork-session\"", Args(calls[2]));
        Assert.Contains("use b", Args(calls[2]));
        Assert.Contains("do two", Args(calls[2]));
        Assert.Equal("one", Step(runner.Get(started.Id), "two").ResumedFrom);
    }

    [Fact]
    public async Task Redo_without_an_earlier_session_starts_a_fresh_agent_in_the_step_mode()
    {
        DefineSteps(Agent("one", StepAgents.New), Agent("two"));
        _cli.Script(Stdout(Say("marker-from-one")), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "done");

        await runner.Redo(started.Id, "two", "use b", null);
        await Until(() => runner.Get(started.Id) is { State: "done", Attempt: 2 }, "second attempt");
        var calls = _cli.Invocations();

        Assert.Equal(3, calls.Count);
        Assert.DoesNotContain("--resume", Args(calls[2]));
        Assert.Contains("use b", Args(calls[2]));
        Assert.Contains("marker-from-one", Args(calls[2]));
        Assert.Null(Step(runner.Get(started.Id), "two").ResumedFrom);
    }

    [Fact]
    public async Task Send_back_resets_the_worktree_to_the_checkpoint_in_a_new_attempt_and_forks_the_earlier_session()
    {
        _session = "sess-1";
        DefineSteps(Agent("prep", StepAgents.New), Agent("build", StepAgents.New), new WorkflowStep { Id = "check", Slug = "check", Kind = "review" });
        _cli.ScriptRuns([ResultEvent(), Exit(0)], [Write("bad.txt", "bad\n"), ResultEvent(), Exit(0)], [Write("good.txt", "good\n"), ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "needs_you");

        var sent = await runner.Review(started.Id, "sendBack", "try again");
        await Until(() => runner.Get(started.Id) is { State: "needs_you", Attempt: 2 }, "back at the gate");
        var run = runner.Get(started.Id);
        var worktree = Worktree(started.Id);
        var calls = _cli.Invocations();

        Assert.Equal("running", sent.State);
        Assert.Equal([1, 2], run.Attempts.Select(a => a.N));
        Assert.Contains("bad", GitSandbox.GitIn(_repo.Root, "show", started.Id + "/attempt-1:bad.txt"));
        Assert.False(File.Exists(Path.Combine(worktree, "bad.txt")));
        Assert.True(File.Exists(Path.Combine(worktree, "good.txt")));
        Assert.StartsWith("--- sent back: try again ---", Step(run, "build").Output);
        Assert.Equal("prep", Step(run, "build").ResumedFrom);
        Assert.Equal(3, calls.Count);
        Assert.Contains("try again", Args(calls[2]));
        Assert.All(calls.Where(c => Args(c).Contains("--resume")), c => Assert.Contains("--fork-session", Args(c)));
    }

    [Fact]
    public async Task Redo_is_refused_while_running_and_a_cancelled_proposal_leaves_the_run_stopped()
    {
        Define(("one", "agent"));
        _cli.Script(Hang());
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "step launch");

        var refused = await Assert.ThrowsAsync<BridgeException>(() => runner.Redo(started.Id, "one", null, null));
        await runner.Stop(started.Id, "now");
        runner.ProposeRedo(started.Id, "one", "again");
        var cancelled = runner.CancelRedo(started.Id);

        Assert.Equal(409, refused.Status);
        Assert.Equal("stopped", cancelled.State);
        Assert.Null(cancelled.RedoProposal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_step_edit_applies_to_the_run_and_reaches_the_workflow_only_when_asked(bool save)
    {
        Define(("one", "agent"));
        _cli.ScriptRuns([Hang()], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "step launch");
        await runner.Stop(started.Id, "now");

        await runner.Redo(started.Id, "one", null, new StepEdit { Prompt = "do it differently", SaveToWorkflow = save });
        await UntilState(runner, started.Id, "done");
        var run = runner.Get(started.Id);
        var workflowFile = File.ReadAllText(Path.Combine(_repo.Root, ".codechroma", "workflows", "wf.json"));

        Assert.Contains("do it differently", Args(_cli.Invocations()[1]));
        Assert.Equal(save, workflowFile.Contains("do it differently"));
        Assert.Equal(!save, run.PromptOverrides.ContainsKey("one"));
    }

    [Fact]
    public async Task Stopping_a_held_run_keeps_its_step_unstarted_so_resuming_it_is_not_an_interrupted_attempt()
    {
        Define(("one", "agent"), ("two", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(BlockUntilFile(release), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        runner.SetBreakpoint(started.Id, "two", true);
        File.WriteAllText(release, "go");
        await UntilState(runner, started.Id, "held");

        var stopped = await runner.Stop(started.Id, "now");
        runner.ResumeFrom(started.Id, "two");
        await UntilState(runner, started.Id, "done");

        Assert.Equal("pending", Step(stopped, "two").Status);
        Assert.DoesNotContain("interrupted", Args(_cli.Invocations()[1]));
    }

    [Fact]
    public async Task Saving_a_step_edit_to_the_workflow_leaves_other_steps_temporary_prompts_out_of_it()
    {
        Define(("one", "agent"), ("two", "agent"));
        _cli.ScriptRuns([ResultEvent(), Exit(0)], [Hang()], [ResultEvent(), Exit(0)], [Hang()], [ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 2, "step two launch");
        await runner.Stop(started.Id, "now");
        await runner.Redo(started.Id, "one", null, new StepEdit { Prompt = "temporary one", SaveToWorkflow = false });
        await Until(() => _cli.Invocations().Count == 4, "second step two launch");
        await runner.Stop(started.Id, "now");

        await runner.Redo(started.Id, "two", null, new StepEdit { Prompt = "saved two", SaveToWorkflow = true });
        await UntilState(runner, started.Id, "done");
        var workflowFile = File.ReadAllText(Path.Combine(_repo.Root, ".codechroma", "workflows", "wf.json"));

        Assert.Contains("saved two", workflowFile);
        Assert.DoesNotContain("temporary one", workflowFile);
        Assert.Equal("temporary one", runner.Get(started.Id).PromptOverrides["one"]);
    }

    [Fact]
    public async Task Two_simultaneous_messages_to_one_agent_let_exactly_one_through()
    {
        Define(("one", "agent"));
        _session = "sess-1";
        var release = Path.Combine(_cli.Directory, "release");
        _cli.ScriptRuns([ResultEvent(), Exit(0)], [BlockUntilFile(release), Stdout(Say("answer")), ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "done");

        var first = Task.Run(() => runner.Message(started.Id, "run", "a"));
        var second = Task.Run(() => runner.Message(started.Id, "run", "b"));
        await Task.Delay(500);
        File.WriteAllText(release, "go");
        var outcomes = await Task.WhenAll(Settle(first), Settle(second));

        Assert.Single(outcomes, outcome => outcome == "ok");
        Assert.Single(outcomes, outcome => outcome == "409");
        Assert.Equal(2, _cli.Invocations().Count);
    }

    private static async Task<string> Settle(Task<MessageReply> message)
    {
        try
        {
            await message;
            return "ok";
        }
        catch (BridgeException error)
        {
            return error.Status.ToString();
        }
    }

    [Fact]
    public async Task The_run_mcp_answers_malformed_requests_as_errors_and_does_not_reveal_which_runs_exist()
    {
        Define(("one", "agent"));
        _cli.ScriptRuns([Hang()], [Stdout(Say("ok")), ResultEvent(), Exit(0)]);
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => _cli.Invocations().Count == 1, "step launch");
        var args = _cli.Invocations()[0]["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
        var bearer = JsonNode.Parse(args[args.IndexOf("--mcp-config") + 1])!["mcpServers"]![WorkflowRunner.McpServerName]!["headers"]!["Authorization"]!.GetValue<string>();

        var unknownRun = await Assert.ThrowsAsync<BridgeException>(() => runner.HandleMcp("run-nope", bearer, new JsonObject { ["id"] = 1, ["method"] = "ping" }));
        var numericMethod = await runner.HandleMcp(started.Id, bearer, new JsonObject { ["id"] = 1, ["method"] = 5 });
        var scalarParams = await runner.HandleMcp(started.Id, bearer, new JsonObject { ["id"] = 2, ["method"] = "tools/call", ["params"] = 7 });
        var objectMode = await runner.HandleMcp(started.Id, bearer, new JsonObject
        {
            ["id"] = 3, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = "stop", ["arguments"] = new JsonObject { ["mode"] = new JsonObject() } },
        });
        await runner.Stop(started.Id, "now");

        Assert.Equal(401, unknownRun.Status);
        Assert.Equal(-32601, numericMethod!["error"]!["code"]!.GetValue<int>());
        Assert.True(scalarParams!["result"]!["isError"]!.GetValue<bool>());
        Assert.True(objectMode!["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Output_that_arrives_while_the_run_is_paused_is_held_until_resume()
    {
        Define(("one", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(Stdout(Say("early")), BlockUntilFile(release), Stdout(Say("late")), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => Step(runner.Get(started.Id), "one").Output.Contains("early"), "early line");

        var paused = runner.Pause(started.Id);
        File.WriteAllText(release, "go");
        await Task.Delay(700);
        var held = runner.Get(started.Id);
        runner.Resume(started.Id);
        await UntilState(runner, started.Id, "done");

        Assert.Equal("paused", paused.State);
        Assert.Equal("paused", Step(held, "one").Status);
        Assert.DoesNotContain("late", Step(held, "one").Output);
        Assert.Contains("late", Step(runner.Get(started.Id), "one").Output);
        Assert.Equal(1, Step(runner.Get(started.Id), "one").Output.Split("late").Length - 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_now_while_paused_with_a_silent_or_gated_cli_does_not_hang(bool lineArrivesWhilePaused)
    {
        Define(("one", "agent"));
        var release = Path.Combine(_cli.Directory, "release");
        _cli.Script(Stdout(Say("firstline")), BlockUntilFile(release), Stdout(Say("secondline")), Hang());
        var runner = Runner();
        var started = await runner.Start("wf");
        await Until(() => Step(runner.Get(started.Id), "one").Output.Contains("firstline"), "first line");
        runner.Pause(started.Id);
        if (lineArrivesWhilePaused)
        {
            File.WriteAllText(release, "go");
            await Task.Delay(500);
        }

        var whilePaused = Step(runner.Get(started.Id), "one").Output;
        var stopped = await runner.Stop(started.Id, "now").WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal("stopped", stopped.State);
        Assert.Equal("stopped", Step(stopped, "one").Status);
        Assert.DoesNotContain("secondline", whilePaused);
    }

    [Fact]
    public void A_marker_key_never_leaves_the_marker_directory()
    {
        var path = WorkflowRunner.Marker("chat", "run:1\\..\\x/y");

        Assert.Equal("codechroma-workflow-steps", Path.GetFileName(Path.GetDirectoryName(path)));
        Assert.DoesNotContain('\\', Path.GetFileName(path));
        Assert.DoesNotContain('/', Path.GetFileName(path));
        Assert.DoesNotContain(':', Path.GetFileName(path));
    }

    [Fact]
    public async Task Redo_keeps_the_attempt_on_a_suffixed_branch_when_the_name_is_taken()
    {
        Define(("one", "agent"));
        _cli.Script(Write("one.txt", "1\n"), ResultEvent(), Exit(0));
        var runner = Runner();
        var started = await runner.Start("wf");
        await UntilState(runner, started.Id, "done");
        GitSandbox.GitIn(_repo.Root, "branch", started.Id + "/attempt-1");

        await runner.Redo(started.Id, "one", null, null);
        await UntilState(runner, started.Id, "done");
        var run = runner.Get(started.Id);

        Assert.Equal(started.Id + "/attempt-1-2", run.Attempts[0].Branch);
        Assert.Contains(started.Id + "/attempt-1-2", GitSandbox.GitIn(_repo.Root, "branch", "--list"));
    }

    [Fact]
    public void A_failed_reset_removes_the_attempt_branch_again()
    {
        var error = Assert.Throws<WorktreeException>(() => WorktreeOps.SetAside(_repo.Root, _repo.Root, "aside", "0000000000000000000000000000000000000000", "set aside"));

        Assert.Contains("aside", error.Message);
        Assert.DoesNotContain("aside", GitSandbox.GitIn(_repo.Root, "branch", "--list"));
    }

    [Fact]
    public void Simultaneous_fake_cli_launches_get_distinct_launch_indexes()
    {
        const int count = 8;
        var runs = Enumerable.Range(0, count).Select(i => new[] { Write(Path.Combine(_cli.Directory, $"out-{i}"), "x"), Exit(0) }).ToArray();
        _cli.ScriptRuns(runs);

        var processes = Enumerable.Range(0, count).Select(_ => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_cli.ExePath) { UseShellExecute = false, CreateNoWindow = true })!).ToList();
        foreach (var process in processes) { process.WaitForExit(); process.Dispose(); }

        Assert.Equal(count, Directory.GetFiles(_cli.Directory, "out-*").Length);
    }
}
