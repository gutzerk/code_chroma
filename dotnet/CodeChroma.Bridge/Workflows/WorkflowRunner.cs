using System.Text.Json;
using System.Text.Json.Nodes;
using CodeChroma.Bridge.Agents;
using CodeChroma.Bridge.Http;
using CodeChroma.Bridge.Skills;
using CodeChroma.Bridge.Workspaces;

namespace CodeChroma.Bridge.Workflows;

/// <summary>A gate the step agent's output reader awaits between events: closing it holds the step without killing its process.</summary>
public sealed class PauseGate
{
    private readonly object _lock = new();
    private volatile TaskCompletionSource? _closed;

    public void Close()
    {
        lock (_lock) _closed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Open()
    {
        TaskCompletionSource? closed;
        lock (_lock) { closed = _closed; _closed = null; }
        closed?.TrySetResult();
    }

    public Task WaitAsync(CancellationToken token)
    {
        var closed = _closed;
        return closed is null ? Task.CompletedTask : closed.Task.WaitAsync(token);
    }
}

/// <summary>Drives one repo's workflow runs: a sequential loop over a SkillAgent per step, one git worktree per run, and the steer commands.</summary>
public sealed partial class WorkflowRunner
{
    private const int MaxOutputChars = 200_000;
    private const int ContextTailChars = 4000;
    private const long OutputSaveIntervalMs = 1000;
    private static readonly string[] ActiveStates = [RunStates.Running, RunStates.Paused, RunStates.Stopping];

    private readonly string _repoRoot;
    private readonly SkillAgent _agent;
    private readonly Action<JsonObject> _emit;
    private readonly SkillAgent? _chat;
    private readonly Func<string, string?>? _mcpUrl;
    private readonly Func<string, string?> _sessionFinder;
    private readonly Func<string, string, TranscriptUsage?> _usageReader;
    private readonly Func<string, IDisposable>? _reserveCleanup;
    private readonly object _lock = new();
    private readonly Dictionary<string, Handle> _handles = [];
    private readonly HashSet<string> _chatBusy = [];

    private sealed class Handle(Run run, WorkflowDef def, string worktree)
    {
        public Run Run { get; } = run;
        public WorkflowDef Def { get; } = def;
        public string Worktree { get; } = worktree;
        public PauseGate Gate { get; set; } = new();
        public TaskCompletionSource StopSignal { get; set; } = NewSignal();
        public Task Loop { get; set; } = Task.CompletedTask;
        public bool StopRequested { get; set; }
        public volatile bool Busy;
        public string? Bypass { get; set; }
        public string? Redo { get; set; }
        public string? Note { get; set; }
        public long LastSave { get; set; }
        public string McpToken { get; } = Guid.NewGuid().ToString("N");
    }

    private static class StepReports
    {
        public const string Done = "done";
        public const string Blocked = "blocked";
        public const string Question = "question";
        public const string Instruction = "\n\nWhen done, call the report_status tool (status done). If you are stuck, blocked or need an answer from the user, call it with status blocked or question and a one-line note instead of finishing.";
    }

    private enum Outcome { Completed, Failed, Stopped }

    public WorkflowRunner(string repoRoot, SkillAgent agent, Action<JsonObject> emit, Func<string, string?>? sessionFinder = null,
        SkillAgent? chatAgent = null, Func<string, string?>? mcpUrl = null, Func<string, string, TranscriptUsage?>? usageReader = null, Func<string, IDisposable>? reserveCleanup = null, string? sharedWorkflowsDir = null)
    {
        _repoRoot = repoRoot;
        _reserveCleanup = reserveCleanup;
        _chat = chatAgent;
        _mcpUrl = mcpUrl;
        _agent = agent;
        _emit = emit;
        _sessionFinder = sessionFinder ?? (worktree => Transcripts.FindSessionId(worktree));
        _usageReader = usageReader ?? ((session, worktree) => Transcripts.ReadUsage(session, worktree));
        Store = new RunStore(repoRoot, sharedWorkflowsDir);
        Recover();
    }

    public RunStore Store { get; }

    private static readonly HashSet<char> InvalidMarkerChars = [.. Path.GetInvalidFileNameChars(), '\\', ':'];

    /// <summary>The scratch file a chat agent is pointed at as its artifact; it lives outside the repo so no rollback touches the code.</summary>
    public static string Marker(string prefix, string key) =>
        Path.Combine(Path.GetTempPath(), "codechroma-workflow-steps", new string($"{prefix}-{key}".Select(c => InvalidMarkerChars.Contains(c) ? '_' : c).ToArray()) + ".json");

    private static void WriteMarker(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
    }

    /// <summary>The workspace root this runner's runs and worktrees belong to.</summary>
    public string RepoRoot => _repoRoot;

    public static string WorktreeFor(string repoRoot, string runId) => WorktreeOps.WorktreePath(repoRoot, "wf-" + runId);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A run left running, paused or stopping by a bridge restart has no agent any more, so it becomes stopped.</summary>
    private void Recover()
    {
        foreach (var run in Store.ListRuns().Where(r => ActiveStates.Contains(r.State)))
        {
            run.State = RunStates.Stopped;
            foreach (var step in run.Steps.Where(s => s.Status is "running" or "paused" or "stopping")) step.Status = "stopped";
            Store.Save(run);
        }
    }

    public List<Run> List()
    {
        lock (_lock)
        {
            var runs = new List<Run>();
            var defs = new Dictionary<string, WorkflowDef?>();
            foreach (var id in Store.RunIds())
            {
                if (_handles.TryGetValue(id, out var h)) runs.Add(View(h));
                else if (Store.GetRun(id) is { } saved)
                {
                    if (!defs.TryGetValue(saved.WorkflowId, out var def)) defs[saved.WorkflowId] = def = Store.GetWorkflow(saved.WorkflowId);
                    if (def is not null) Decorate(saved, def);
                    runs.Add(saved);
                }
            }
            return runs;
        }
    }

    public Run Get(string runId)
    {
        lock (_lock) return View(Require(runId));
    }

    /// <summary>Completes when the run's current driving loop has parked or finished.</summary>
    public Task Idle(string runId)
    {
        lock (_lock) return Require(runId).Loop;
    }

    /// <summary>Deletes a workflow definition; a run still in progress blocks it.</summary>
    public void DeleteWorkflow(string workflowId)
    {
        if (Store.GetWorkflow(workflowId) is null) throw new BridgeException(404, $"unknown workflow: {workflowId}");
        if (List().Any(r => r.WorkflowId == workflowId && r.State is RunStates.Running or RunStates.Paused or RunStates.Stopping or RunStates.Held or RunStates.NeedsYou))
            throw new BridgeException(409, "the workflow has a run in progress; stop it first");
        Store.DeleteWorkflow(workflowId);
    }

    /// <summary>Removes a done or stopped run: its record, worktree and branches (the git cleanup is best-effort and runs outside the lock).</summary>
    public void DeleteRun(string runId)
    {
        using var reservation = _reserveCleanup?.Invoke(WorktreeFor(_repoRoot, runId));
        string id;
        lock (_lock)
        {
            id = runId;
            if (_handles.TryGetValue(runId, out var h))
            {
                if (h.Busy || !RunStates.IsFinished(h.Run.State)) throw new BridgeException(409, $"cannot delete a run that is {h.Run.State}");
                Detach(runId, h);
            }
            else
            {
                var saved = Store.GetRun(runId) ?? throw new BridgeException(404, $"unknown run: {runId}");
                if (!RunStates.IsFinished(saved.State)) throw new BridgeException(409, $"cannot delete a run that is {saved.State}");
                Detach(runId, null);
            }
        }
        WipeGit(id, WorktreeFor(_repoRoot, id));
    }

    /// <summary>Removes finished runs whose workspaces are free, skipping attached agents or concurrent mutations.</summary>
    public List<string> ClearFinished()
    {
        var deleted = new List<string>();
        foreach (var id in Store.RunIds())
        {
            try
            {
                DeleteRun(id);
                deleted.Add(id);
            }
            catch (BridgeException error) when (error.Status is 404 or 409) { }
        }
        return deleted;
    }

    /// <summary>Drops the run's handle and record and announces it; the caller wipes git outside the lock.</summary>
    private void Detach(string id, Handle? h)
    {
        if (h is not null) h.Busy = true;
        _handles.Remove(id);
        Store.DeleteRun(id);
        _emit(new JsonObject { ["type"] = "run", ["runId"] = id, ["event"] = "run.deleted" });
    }

    /// <summary>Best-effort removal of the run worktree and its workflow/ and attempt branches.</summary>
    private void WipeGit(string id, string worktree)
    {
        try { WorktreeOps.Remove(_repoRoot, worktree, force: true); } catch (Exception) { }
        try { if (Directory.Exists(worktree)) Directory.Delete(worktree, true); } catch (Exception) { }
        try { WorktreeOps.Prune(_repoRoot); } catch (Exception) { }
        var listed = GitRunner.Run(_repoRoot, "branch", "--list", "--format=%(refname:short)", $"workflow/{id}", $"{id}/attempt-*") ?? "";
        foreach (var branch in listed.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(b => b.Trim()).Where(b => b.Length > 0))
            try { WorktreeOps.DeleteBranch(_repoRoot, branch); } catch (Exception) { }
    }

    /// <summary>Wipes a finished run's attempt (worktree, branches, outputs, messages) and starts the same run again from step one.</summary>
    public async Task<Run> Restart(string runId)
    {
        Handle h;
        lock (_lock)
        {
            h = Require(runId);
            if (h.Busy || !RunStates.IsFinished(h.Run.State)) throw Illegal(h, "restart");
        }
        await h.Loop;
        using var reservation = _reserveCleanup?.Invoke(h.Worktree);
        lock (_lock)
        {
            if (h.Busy || !RunStates.IsFinished(h.Run.State)) throw Illegal(h, "restart");
            h.Busy = true;
        }
        var branch = "workflow/" + runId;
        try
        {
            await Task.Run(() =>
            {
                WipeGit(runId, h.Worktree);
                WorktreeOps.Add(_repoRoot, branch, h.Worktree);
            });
        }
        catch
        {
            lock (_lock) h.Busy = false;
            throw;
        }
        lock (_lock)
        {
            h.Busy = false;
            // A restart picks up the stored definition, so edits made since the run began apply.
            var def = Store.GetWorkflow(h.Run.WorkflowId) ?? h.Def;
            var run = NewRun(runId, def, branch, CarryInputs(h.Def, def, h.Run.Inputs));
            var fresh = new Handle(run, def, h.Worktree);
            _handles[runId] = fresh;
            Store.Save(run);
            Emit(fresh, "run.step");
            Drive(fresh, 0);
            return View(fresh);
        }
    }

    /// <summary>The run's original answers keyed by the edited definition's input names: same name, else the same step's input, else the same question.</summary>
    public static Dictionary<string, string> CarryInputs(WorkflowDef before, WorkflowDef after, Dictionary<string, string> inputs)
    {
        var carried = new Dictionary<string, string>(inputs);
        foreach (var input in after.AllInputs())
        {
            if (carried.ContainsKey(input.Name)) continue;
            var owner = after.Steps.Find(s => s.Input?.Name == input.Name);
            var oldName = before.Steps.Find(s => s.Id == owner?.Id)?.Input?.Name
                ?? before.AllInputs().Find(i => i.Label.Trim() == input.Label.Trim() && inputs.ContainsKey(i.Name))?.Name;
            if (oldName is not null && inputs.TryGetValue(oldName, out var value)) carried[input.Name] = value;
        }
        return carried;
    }

    private static Run NewRun(string runId, WorkflowDef def, string branch, Dictionary<string, string> inputs) => new()
    {
        Id = runId, WorkflowId = def.Id, State = RunStates.Running, CurrentStepId = def.Steps[0].Id, Attempt = 1,
        Attempts = [new RunAttempt { N = 1, Branch = branch }],
        Steps = def.Steps.Select(s => new StepRecord { StepId = s.Id, Attempt = 1, Status = "pending" }).ToList(),
        Inputs = inputs, Breakpoints = PauseBeforeIds(def),
    };

    public async Task<Run> Start(string workflowId, IReadOnlyDictionary<string, string>? inputs = null)
    {
        var def = Store.GetWorkflow(workflowId) ?? throw new BridgeException(404, $"unknown workflow: {workflowId}");
        if (def.Steps.Count == 0) throw new BridgeException(409, "the workflow has no steps");
        var given = new Dictionary<string, string>();
        foreach (var input in def.AllInputs())
        {
            var value = inputs is not null && inputs.TryGetValue(input.Name, out var v) ? v.Trim() : "";
            if (value.Length == 0) throw new BridgeException(400, $"input is required: {(string.IsNullOrWhiteSpace(input.Label) ? input.Name : input.Label)}");
            given[input.Name] = value;
        }
        var runId = "run-" + Guid.NewGuid().ToString("N")[..10];
        var branch = "workflow/" + runId;
        var worktree = WorktreeFor(_repoRoot, runId);
        await Task.Run(() => WorktreeOps.Add(_repoRoot, branch, worktree));
        var run = NewRun(runId, def, branch, given);
        lock (_lock)
        {
            var handle = new Handle(run, def, worktree);
            _handles[runId] = handle;
            Store.Save(run);
            Drive(handle, 0);
        }
        return Get(runId);
    }

    public Run Pause(string runId) => Command(runId, "run.paused", h =>
    {
        Transition(h, RunCommand.Pause);
        h.Gate.Close();
        SetCurrentStatus(h, "paused", from: "running");
    });

    public Run Resume(string runId)
    {
        lock (_lock)
        {
            var h = Require(runId);
            if (h.Run.State == RunStates.Held) return ResumeHeld(h);
            Transition(h, RunCommand.Resume);
            SetCurrentStatus(h, "running", from: "paused");
            h.Gate.Open();
            Persist(h, "run.resumed");
            return View(h);
        }
    }

    public Run ResumeFrom(string runId, string stepId)
    {
        lock (_lock)
        {
            var h = Require(runId);
            if (!RunStateMachine.IsLegal(h.Run.State, RunCommand.ResumeFrom)) throw Illegal(h, "resume-from");
            if (h.Run.CurrentStepId != stepId) throw new BridgeException(409, "a run can only resume from its current step; use redo for earlier steps");
            return ResumeHeld(h);
        }
    }

    private Run ResumeHeld(Handle h)
    {
        Transition(h, RunCommand.ResumeFrom);
        h.Bypass = h.Run.CurrentStepId;
        var index = IndexOf(h, h.Run.CurrentStepId!);
        Persist(h, "run.resumed");
        Drive(h, index);
        return View(h);
    }

    public async Task<Run> Stop(string runId, string mode)
    {
        if (mode == "afterStep")
        {
            return Command(runId, "run.step", h =>
            {
                Transition(h, RunCommand.StopAfter);
                h.Run.StopAfter = h.Run.CurrentStepId;
            });
        }
        if (mode != "now") throw new BridgeException(400, "mode must be now or afterStep");
        Handle handle;
        lock (_lock)
        {
            handle = Require(runId);
            var before = handle.Run.State;
            Transition(handle, RunCommand.StopNow);
            if (handle.Run.State == RunStates.Stopped)
            {
                if (handle.Run.CurrentStepId is { } waiting && Record(handle, waiting) is { Status: "held" or "needs_you" } unstarted) unstarted.Status = "pending";
                else SetCurrentStatus(handle, "stopped");
                Persist(handle, "run.stopped");
                return View(handle);
            }
            SetCurrentStatus(handle, "stopping", from: before == RunStates.Paused ? "paused" : "running");
            handle.StopRequested = true;
            Persist(handle, "run.stopping");
            handle.StopSignal.TrySetResult();
            handle.Gate.Open();
        }
        await _agent.Stop(runId);
        await handle.Loop;
        return Get(runId);
    }

    public Run KeepRunning(string runId) => Command(runId, "run.step", h => h.Run.StopAfter = null);

    public Run SetBreakpoint(string runId, string stepId, bool on) => Command(runId, "run.step", h =>
    {
        var record = h.Run.Steps.FirstOrDefault(s => s.StepId == stepId) ?? throw new BridgeException(404, $"unknown step: {stepId}");
        if (on)
        {
            if (record.Status != "pending") throw new BridgeException(409, "a breakpoint can only be set on a step that has not started");
            if (!h.Run.Breakpoints.Contains(stepId)) h.Run.Breakpoints.Add(stepId);
        }
        else
        {
            h.Run.Breakpoints.Remove(stepId);
        }
    });

    public async Task<Run> Review(string runId, string decision, string? note)
    {
        Handle h;
        string target;
        lock (_lock)
        {
            h = Require(runId);
            if (h.Run.State != RunStates.NeedsYou) throw Illegal(h, "review");
            var index = IndexOf(h, h.Run.CurrentStepId!);
            var review = Record(h, h.Run.CurrentStepId!);
            if (decision == "approve")
            {
                if (h.Def.Steps[index].Kind == StepAgents.AnswerKind) throw new BridgeException(409, "send the answers to finish an answer step");
                var approvedNote = ReviewNotes.Normalize(note);
                review.ReviewNote = approvedNote;
                if (approvedNote is not null) AppendOutput(review, $"--- approved with note: {ReviewNotes.FirstLine(approvedNote)} ---");
                return FinishGate(h, index, review);
            }
            if (decision != "sendBack") throw new BridgeException(400, "decision must be approve or sendBack");
            var configured = h.Def.Steps[index].SendBackTo;
            var found = configured is not null ? h.Def.Steps.FindIndex(0, index, x => x.Id == configured && x.Kind == StepAgents.AgentKind) : -1;
            if (h.Def.Steps[index].Kind == StepAgents.AgentKind) found = index;
            if (found < 0 && h.Def.Steps[index].Kind == StepAgents.AnswerKind) found = StepAgents.AskerIndex(h.Def, index);
            if (found < 0) found = StepAgents.NearestAgentBefore(h.Def, index);
            if (found < 0) throw new BridgeException(409, "there is no earlier agent step to send back to");
            target = h.Def.Steps[found].Id;
        }
        await h.Loop;
        // Send back is a redo of the target step: a new attempt, the code reset to its checkpoint, the note in its prompt.
        return await RerunFrom(h, target, string.IsNullOrWhiteSpace(note) ? "Please revise your work." : note, null, RunCommand.SendBack, "send back");
    }

    /// <summary>Marks a waiting gate step done and moves the run on: finished when it was the last step, else the next step starts. Caller holds the lock.</summary>
    private Run FinishGate(Handle h, int index, StepRecord record)
    {
        record.Status = "done";
        var nextIndex = NextIndex(h, index);
        if (nextIndex < 0)
        {
            Transition(h, RunCommand.ApproveLast);
            h.Run.CurrentStepId = null;
            Persist(h, "run.done");
            return View(h);
        }
        Transition(h, RunCommand.Approve);
        Persist(h, "run.step");
        Drive(h, nextIndex);
        return View(h);
    }

    private Run Command(string runId, string eventName, Action<Handle> body)
    {
        lock (_lock)
        {
            var h = Require(runId);
            body(h);
            Persist(h, eventName);
            return View(h);
        }
    }

    private Handle Require(string runId)
    {
        if (_handles.TryGetValue(runId, out var existing)) return existing;
        var run = Store.GetRun(runId) ?? throw new BridgeException(404, $"unknown run: {runId}");
        var def = Store.GetWorkflow(run.WorkflowId) ?? throw new BridgeException(409, $"the workflow {run.WorkflowId} no longer exists");
        foreach (var (stepId, prompt) in run.PromptOverrides)
            if (def.Steps.Find(x => x.Id == stepId) is { } overridden) overridden.Prompt = prompt;
        return _handles[runId] = new Handle(run, def, WorktreeFor(_repoRoot, runId));
    }

    private static BridgeException Illegal(Handle h, string command) => new(409, $"cannot {command} a run that is {h.Run.State}");

    private static void Transition(Handle h, RunCommand command)
    {
        if (h.Busy) throw new BridgeException(409, "the run is being redone; try again in a moment");
        h.Run.State = RunStateMachine.TryApply(h.Run.State, command) ?? throw Illegal(h, command.ToString());
    }

    /// <summary>Only the claude CLI takes the --resume/--fork-session/--tools/--strict-mcp-config flags the runner passes.</summary>
    private static bool IsClaude(SkillAgent agent)
    {
        try { return agent.ResolveCli().AdapterKey == "claude"; }
        catch (CliLookupException) { return false; }
    }

    private static int IndexOf(Handle h, string stepId) => h.Def.Steps.FindIndex(s => s.Id == stepId);

    private static StepRecord Record(Handle h, string stepId)
    {
        var record = h.Run.Steps.Find(s => s.StepId == stepId);
        if (record is not null) return record;
        record = new StepRecord { StepId = stepId, Attempt = h.Run.Attempt };
        h.Run.Steps.Add(record);
        return record;
    }

    /// <summary>Moves the current step to a status: only from `from` when given, otherwise from anything but done.</summary>
    private static void SetCurrentStatus(Handle h, string to, string? from = null)
    {
        if (h.Run.CurrentStepId is not { } id) return;
        var record = Record(h, id);
        if (from is null ? record.Status != "done" : record.Status == from) record.Status = to;
    }

    private static void AppendOutput(StepRecord record, string text)
    {
        var joined = record.Output.Length == 0 || text.StartsWith('\n') ? record.Output + text : record.Output + "\n" + text;
        record.Output = joined.Length > MaxOutputChars ? joined[^MaxOutputChars..] : joined;
    }

    private void Persist(Handle h, string eventName)
    {
        Store.Save(h.Run);
        h.LastSave = Environment.TickCount64;
        Emit(h, eventName);
    }

    /// <summary>Output flushes always notify the canvas but save at most once per second; every state change saves in full.</summary>
    private void PersistOutput(Handle h)
    {
        if (Environment.TickCount64 - h.LastSave >= OutputSaveIntervalMs) Persist(h, "run.step");
        else Emit(h, "run.step");
    }

    private void Emit(Handle h, string eventName) => _emit(new JsonObject { ["type"] = "run", ["runId"] = h.Run.Id, ["event"] = eventName });

    /// <summary>A copy of the run for callers, with each step's chain length and warning computed from the definition.</summary>
    private static Run View(Handle h)
    {
        var run = Clone(h.Run);
        Decorate(run, h.Def);
        return run;
    }

    private static void Decorate(Run run, WorkflowDef def)
    {
        var lengths = StepAgents.ChainLengths(def);
        var indexOf = def.Steps.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i);
        foreach (var record in run.Steps)
        {
            record.ChainLength = indexOf.TryGetValue(record.StepId, out var index) ? lengths[index] : 1;
            record.ChainWarning = WorkflowLimits.ChainWarning(record.ChainLength, record.Usage);
        }
    }

    private static Run Clone(Run run) => JsonSerializer.Deserialize<Run>(JsonSerializer.Serialize(run, WorkflowJson.Options), WorkflowJson.Options)!;

    private void Drive(Handle h, int index)
    {
        h.StopRequested = false;
        h.Gate = new PauseGate();
        h.StopSignal = NewSignal();
        var previous = h.Loop;
        h.Loop = Task.Run(async () =>
        {
            await previous;
            await LoopAsync(h, index);
        });
    }

    private async Task LoopAsync(Handle h, int index)
    {
        try
        {
            for (var i = index; i < h.Def.Steps.Count; i++)
            {
                var step = h.Def.Steps[i];
                lock (_lock)
                {
                    if (Record(h, step.Id).Status == "skipped") continue;
                    if (step.Kind == StepAgents.AnswerKind && SkipUnasked(h, i)) continue;
                    h.Run.CurrentStepId = step.Id;
                }
                bool parked, rerun, redo;
                while (true)
                {
                    await h.Gate.WaitAsync(CancellationToken.None);
                    if (h.StopRequested) { FinishStop(h); return; }
                    if (TryBegin(h, step, out parked, out rerun, out redo)) break;
                }
                if (parked) return;

                var outcome = await RunAgentStep(h, step, rerun, redo);
                if (outcome == Outcome.Stopped) { FinishStop(h); return; }
                bool? ended;
                while (true)
                {
                    await h.Gate.WaitAsync(CancellationToken.None);
                    if (h.StopRequested) { FinishStop(h); return; }
                    if (outcome == Outcome.Failed) { FailRun(h, step); return; }
                    ended = CompleteStep(h, i);
                    if (ended is not null) break;
                }
                if (ended == true) return;
            }
        }
        catch (Exception error)
        {
            lock (_lock)
            {
                if (h.Run.CurrentStepId is { } id)
                {
                    var record = Record(h, id);
                    AppendOutput(record, "✗ " + error.Message);
                    record.Status = "stopped";
                }
                h.Run.State = RunStates.Stopped;
                Persist(h, "run.stopped");
            }
        }
    }

    /// <summary>Starts or parks the step; false when a pause or stop landed since the gate check (the caller waits and tries again).</summary>
    private bool TryBegin(Handle h, WorkflowStep step, out bool parked, out bool rerun, out bool redo)
    {
        parked = false;
        rerun = false;
        redo = false;
        lock (_lock)
        {
            if (h.Run.State != RunStates.Running) return false;
            var record = Record(h, step.Id);
            var bypass = h.Bypass == step.Id;
            h.Bypass = null;
            redo = h.Redo == step.Id;
            if (redo) h.Redo = null;
            rerun = !redo && record.Status == "stopped";
            if (!bypass && !rerun && h.Run.Breakpoints.Contains(step.Id) && record.Status == "pending")
            {
                Transition(h, RunCommand.ReachBreakpoint);
                record.Status = "held";
                Persist(h, "run.held");
                parked = true;
            }
            else if (StepAgents.WaitsForUser(step.Kind))
            {
                if (step.Kind == StepAgents.AnswerKind) record.Questions = AskedQuestions(h, IndexOf(h, step.Id)) ?? record.Questions;
                Transition(h, RunCommand.ReviewStep);
                record.Status = "needs_you";
                Persist(h, "run.step");
                parked = true;
            }
            else
            {
                record.Status = "running";
                Persist(h, "run.step");
            }
            return true;
        }
    }

    /// <summary>The worktree diff stat, CLI session id and its token usage, read outside the lock because they shell out or read files.</summary>
    private (string? Diff, string? Session, StepUsage? Usage) Capture(Handle h)
    {
        var session = _sessionFinder(h.Worktree);
        var usage = session is null ? null : _usageReader(session, h.Worktree);
        return (DiffStat(h.Worktree), session, usage is null ? null : new StepUsage
        {
            ContextTokens = usage.ContextTokens, InputTokens = usage.InputTokens, OutputTokens = usage.OutputTokens,
            CacheReadTokens = usage.CacheReadTokens, Model = usage.Model, ContextWindow = ModelSpecs.ContextWindow(usage.Model, usage.ContextTokens),
        });
    }

    private static void Snapshot(StepRecord record, string status, (string? Diff, string? Session, StepUsage? Usage) stats)
    {
        record.Status = status;
        record.DiffStat = stats.Diff;
        record.SessionId = stats.Session ?? record.SessionId;
        record.Usage = stats.Usage ?? record.Usage;
        if (status == "done") record.Result = StepResults.Extract(record.Output);
        if (status is "done" or "needs_you") record.Questions ??= StepQuestions.Parse(record.Output);
    }

    /// <summary>Marks the step done and moves the run on: true when the loop must end (held or finished), false to go on, null when a pause or stop landed first (the caller waits and tries again).</summary>
    private bool? CompleteStep(Handle h, int index)
    {
        var step = h.Def.Steps[index];
        var stats = Capture(h);
        lock (_lock)
        {
            if (h.Run.State != RunStates.Running) return null;
            var record = Record(h, step.Id);
            if (record.Report is { Status: StepReports.Blocked or StepReports.Question } report)
            {
                Snapshot(record, "needs_you", stats);
                AppendOutput(record, $"--- agent needs you ({report.Status}): {report.Note} ---");
                Transition(h, RunCommand.ReviewStep);
                Persist(h, "run.step");
                return true;
            }
            Snapshot(record, "done", stats);
            var nextIndex = NextIndex(h, index);
            if (nextIndex < 0)
            {
                Transition(h, RunCommand.FinishAll);
                h.Run.CurrentStepId = null;
                h.Run.StopAfter = null;
                Persist(h, "run.done");
                return true;
            }
            if (h.Run.StopAfter == step.Id)
            {
                Transition(h, RunCommand.StepEndHeld);
                var next = h.Def.Steps[nextIndex];
                h.Run.StopAfter = null;
                h.Run.CurrentStepId = next.Id;
                Record(h, next.Id).Status = "held";
                Persist(h, "run.held");
                return true;
            }
            Persist(h, "run.step");
            return false;
        }
    }

    private void FailRun(Handle h, WorkflowStep step)
    {
        var stats = Capture(h);
        lock (_lock)
        {
            Snapshot(Record(h, step.Id), "stopped", stats);
            h.Run.State = RunStates.Stopped;
            Persist(h, "run.stopped");
        }
    }

    /// <summary>The partial diff stays uncommitted in the worktree; only the record and state change.</summary>
    private void FinishStop(Handle h)
    {
        var stats = Capture(h);
        lock (_lock)
        {
            if (h.Run.CurrentStepId is { } id && Record(h, id) is { Status: "running" or "paused" or "stopping" } record) Snapshot(record, "stopped", stats);
            if (h.Run.State == RunStates.Stopping) Transition(h, RunCommand.StopComplete);
            h.Run.StopAfter = null;
            Persist(h, "run.stopped");
        }
    }

    /// <summary>How a step launches: extra argv, the step it forks, or why it cannot start (a continue never falls back to a fresh agent).</summary>
    private readonly record struct Launch(IReadOnlyList<string> Args, string? ResumedFrom, bool Fresh, string? Error)
    {
        /// <summary>Resumes <paramref name="session"/> (step <paramref name="fromStepId"/>'s) forked into a new session.</summary>
        public static Launch Fork(string adapter, string session, string fromStepId) => new(CliAdapters.ResumeArgs(adapter, session, true), fromStepId, false, null);
    }

    private async Task<Outcome> RunAgentStep(Handle h, WorkflowStep step, bool rerun, bool redo)
    {
        StepRecord record;
        string? session;
        lock (_lock)
        {
            record = Record(h, step.Id);
            session = record.SessionId;
        }
        CliResolution cli;
        try
        {
            cli = _agent.ResolveCli(step.Provider, step.Model);
        }
        catch (CliLookupException error)
        {
            lock (_lock) AppendOutput(record, "✗ " + error.Message);
            return Outcome.Failed;
        }
        Launch launch;
        lock (_lock) launch = redo ? PlanRedo(h, step, cli.AdapterKey) : PlanLaunch(h, step, rerun, session, cli.AdapterKey);
        if (launch.Error is not null)
        {
            lock (_lock) AppendOutput(record, $"✗ cannot continue {step.Slug}: {launch.Error}");
            return Outcome.Failed;
        }
        if (record.CheckpointRef is null)
        {
            var checkpoint = Checkpoint(h.Worktree, step.Slug);
            lock (_lock) record.CheckpointRef = checkpoint;
        }
        lock (_lock)
        {
            record.Report = null;
            record.Questions = null;
        }
        var resolved = ResolvePrompt(h, step);
        var task = launch.Fresh ? WithContext(h, step, resolved, rerun) : resolved;
        // A step resuming its own session already got the reviewer notes on its first launch.
        var ownSession = !redo && rerun && session is not null && CliAdapters.CanResume(cli.AdapterKey);
        string? notes = null;
        if (!ownSession) lock (_lock) notes = ReviewNotes.Build(h.Def, h.Run.Steps, IndexOf(h, step.Id));
        if (notes is not null) task = notes + "\n\n" + task;
        var prompt = redo ? RedoPrompt(task, h.Note) : BuildPrompt(task, rerun, session is not null);
        h.Note = null;
        bool asks;
        lock (_lock) asks = FeedsAnswerStep(h, step);
        var args = launch.Args;
        if (cli.AdapterKey == "claude")
        {
            // Nobody can answer AskUserQuestion in a headless step; questions go to the answer step instead.
            args = [.. args, "--disallowedTools", "AskUserQuestion"];
            if (_mcpUrl?.Invoke(h.Run.Id) is { } mcpUrl)
            {
                prompt += StepReports.Instruction;
                args = [.. args, "--mcp-config", McpConfig(mcpUrl, h.McpToken)];
            }
        }
        if (asks) prompt += StepQuestions.AskInstruction;
        if (launch.ResumedFrom is not null) lock (_lock) record.ResumedFrom = launch.ResumedFrom;
        var done = new TaskCompletionSource<JobState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = h.Gate;
        JobState started;
        try
        {
            started = await _agent.Start(
                h.Run.Id, h.Worktree,
                (_, state) => { if (state.State != "generating") done.TrySetResult(state); return Task.CompletedTask; },
                (_, lines) => { OnLines(h, record, lines); return Task.CompletedTask; },
                prompt, null, new RunOptions(args) { PauseGate = gate.WaitAsync, Bare = false, Cli = cli });
        }
        catch (Exception error)
        {
            lock (_lock) AppendOutput(record, "✗ " + error.Message);
            return Outcome.Failed;
        }
        if (started.State != "generating") done.TrySetResult(started);
        var finished = await Task.WhenAny(done.Task, h.StopSignal.Task);
        if (finished != done.Task) return Outcome.Stopped;
        var result = await done.Task;
        if (result.State == "idle") return Outcome.Completed;
        lock (_lock) AppendOutput(record, "✗ " + result.Error);
        return Outcome.Failed;
    }

    /// <summary>A rerun resumes the step's own session; a continue forks its source's session or fails; anything else starts fresh.</summary>
    private static Launch PlanLaunch(Handle h, WorkflowStep step, bool rerun, string? session, string adapter)
    {
        var canResume = CliAdapters.CanResume(adapter);
        if (rerun && session is not null && canResume) return new Launch(CliAdapters.ResumeArgs(adapter, session, false), null, false, null);
        if (!StepAgents.IsContinue(step.Agent)) return new Launch([], null, true, null);
        var source = StepAgents.SourceIndex(h.Def, IndexOf(h, step.Id));
        if (source < 0) return new Launch([], null, false, "there is no earlier agent step to continue");
        var from = h.Def.Steps[source];
        var fromRecord = Record(h, from.Id);
        if (fromRecord.Status == "skipped") return new Launch([], null, false, $"{from.Slug} was skipped, so it has no agent session");
        if (fromRecord.SessionId is not { } sourceSession) return new Launch([], null, false, $"{from.Slug} has no agent session");
        if (!canResume) return new Launch([], null, false, "only claude can continue a session");
        return Launch.Fork(adapter, sourceSession, from.Id);
    }

    private void OnLines(Handle h, StepRecord record, IReadOnlyList<string> lines)
    {
        lock (_lock)
        {
            foreach (var line in lines) AppendOutput(record, line);
            PersistOutput(h);
        }
    }

    /// <summary>The step prompt plus its step input, with the run's inputs filled in and its skill named first.</summary>
    private static string ResolvePrompt(Handle h, WorkflowStep step)
    {
        var prompt = string.IsNullOrWhiteSpace(step.ExtraPrompt) ? step.Prompt : step.Prompt + "\n\n" + step.ExtraPrompt;
        foreach (var (name, value) in h.Run.Inputs)
        {
            var ownedByOther = h.Def.Steps.Any(s => s.Id != step.Id && s.Input?.Name == name);
            if (!ownedByOther) prompt = prompt.Replace("{{" + name + "}}", value);
        }
        return string.IsNullOrWhiteSpace(step.Skill) ? prompt : $"Use the \"{step.Skill}\" skill for this step.\n\n{prompt}";
    }

    private static List<string> PauseBeforeIds(WorkflowDef def) => def.Steps.Where(s => s.PauseBefore).Select(s => s.Id).ToList();

    /// <summary>A handoff first attempt gets the last finished step's output tail and diff stat ahead of its own prompt.</summary>
    private string WithContext(Handle h, WorkflowStep step, string prompt, bool rerun)
    {
        if (rerun || step.Agent != StepAgents.Handoff) return prompt;
        string slug, output;
        string? diffStat, result;
        lock (_lock)
        {
            var index = IndexOf(h, step.Id);
            StepRecord? previous = null;
            var previousIndex = -1;
            for (var i = index - 1; i >= 0 && previous is null; i--)
            {
                var record = Record(h, h.Def.Steps[i].Id);
                if (record.Status == "skipped" || StepAgents.WaitsForUser(h.Def.Steps[i].Kind)) continue;
                previous = record;
                previousIndex = i;
            }
            if (previous is null) return prompt;
            slug = h.Def.Steps[previousIndex].Slug;
            output = previous.Output;
            diffStat = previous.DiffStat;
            result = previous.Result;
        }
        var sb = new System.Text.StringBuilder("Context from the previous step (" + slug + "):\n");
        if (!string.IsNullOrWhiteSpace(result)) sb.Append("Result:\n").Append(result).Append('\n');
        else if (output.Length > 0) sb.Append("Output tail:\n").Append(output.Length <= ContextTailChars ? output : "..." + output[^ContextTailChars..]).Append('\n');
        if (diffStat is not null) sb.Append("Changes: ").Append(diffStat).Append('\n');
        return sb.Append("\nYour task:\n").Append(prompt).ToString();
    }

    /// <summary>The next step after <paramref name="index"/> that has not been skipped, or -1.</summary>
    private static int NextIndex(Handle h, int index)
    {
        for (var i = index + 1; i < h.Def.Steps.Count; i++)
            if (Record(h, h.Def.Steps[i].Id).Status != "skipped") return i;
        return -1;
    }

    /// <summary>Skips a step that has not run: a later step is just marked, the parked current step also moves the run on.</summary>
    public Run Skip(string runId, string stepId)
    {
        lock (_lock)
        {
            var h = Require(runId);
            if (h.Busy) throw new BridgeException(409, "the run is being redone; try again in a moment");
            var record = h.Run.Steps.FirstOrDefault(s => s.StepId == stepId) ?? throw new BridgeException(404, $"unknown step: {stepId}");
            var index = IndexOf(h, stepId);
            if (h.Run.State == RunStates.Stopping) throw Illegal(h, "skip");
            if (h.Run.CurrentStepId != stepId)
            {
                if (record.Status != "pending") throw new BridgeException(409, "only a step that has not started can be skipped");
                record.Status = "skipped";
                h.Run.Breakpoints.Remove(stepId);
                Persist(h, "run.step");
                return View(h);
            }
            if (h.Run.State is not (RunStates.Held or RunStates.NeedsYou or RunStates.Stopped) || record.Status is "done" or "skipped")
                throw new BridgeException(409, "stop the run at this step before skipping it");
            record.Status = "skipped";
            h.Run.Breakpoints.Remove(stepId);
            var nextIndex = NextIndex(h, index);
            if (nextIndex < 0)
            {
                h.Run.State = RunStates.Done;
                h.Run.CurrentStepId = null;
                h.Run.StopAfter = null;
                Persist(h, "run.done");
                return View(h);
            }
            Transition(h, h.Run.State == RunStates.NeedsYou ? RunCommand.Approve : RunCommand.ResumeFrom);
            h.Run.CurrentStepId = h.Def.Steps[nextIndex].Id;
            Persist(h, "run.step");
            Drive(h, nextIndex);
            return View(h);
        }
    }

    private static string BuildPrompt(string resolved, bool rerun, bool hasSession)
    {
        if (!rerun) return resolved;
        var lead = hasSession
            ? "Your previous attempt at this step was interrupted. Continue and finish it."
            : "A previous attempt at this step was interrupted; its partial changes are in the working tree. Finish the step.";
        return $"{lead}\n\n{resolved}";
    }

    private static string? Checkpoint(string worktree, string slug) => WorktreeOps.CommitAll(worktree, $"workflow checkpoint before {slug}");

    private static string? DiffStat(string worktree)
    {
        GitRunner.RunRaw(worktree, "add", "-N", "-A");
        var stat = GitRunner.Run(worktree, "diff", "--shortstat", "HEAD")?.Trim();
        return string.IsNullOrEmpty(stat) ? null : stat;
    }
}
