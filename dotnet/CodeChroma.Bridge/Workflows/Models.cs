using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeChroma.Bridge.Workflows;

public sealed class WorkflowStep
{
    public string Id { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Kind { get; set; } = StepAgents.AgentKind;
    public string Prompt { get; set; } = "";
    public string? Skill { get; set; }
    /// <summary>new, handoff, continue or continue:&lt;stepId&gt;; null only before <see cref="StepAgents.Normalize"/>.</summary>
    public string? Agent { get; set; }

    /// <summary>Read from older files only (previous or fresh) and mapped to <see cref="Agent"/>; never written.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Context { get; set; }

    /// <summary>Free text appended after the instructions, for this step only.</summary>
    public string? ExtraPrompt { get; set; }

    /// <summary>An LLM settings provider id; null runs the workflow-step call-site assignment.</summary>
    public string? Provider { get; set; }

    public string? Model { get; set; }
    public bool PauseBefore { get; set; }
    public bool ShowDiff { get; set; }
    public bool ShowSummary { get; set; }
    public string? SendBackTo { get; set; }

    /// <summary>On an answer step: the earlier agent step whose questions it shows; null is the nearest earlier agent step.</summary>
    public string? AskFrom { get; set; }
    public WorkflowInput? Input { get; set; }
}

public sealed class WorkflowInput
{
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class WorkflowDef
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<WorkflowStep> Steps { get; set; } = [];
    public List<WorkflowInput> Inputs { get; set; } = [];

    /// <summary>Every value a run must be given: each step's own input, then any older workflow-level ones.</summary>
    public List<WorkflowInput> AllInputs() =>
        Steps.Where(s => s.Input is not null).Select(s => s.Input!).Concat(Inputs).GroupBy(i => i.Name).Select(g => g.First()).ToList();
}

public sealed class RunAttempt
{
    public int N { get; set; }
    public string? Branch { get; set; }
    public List<StepRecord>? Steps { get; set; }
}

public sealed class StepRecord
{
    public string StepId { get; set; } = "";
    public int Attempt { get; set; } = 1;
    public string Status { get; set; } = "pending";
    public string Output { get; set; } = "";
    public string? DiffStat { get; set; }
    public string? CheckpointRef { get; set; }
    public string? SessionId { get; set; }
    public int? FromAttempt { get; set; }
    public StepUsage? Usage { get; set; }

    /// <summary>The agent's closing prose (no tool or status lines), set when the step finishes; what a hand-off and the next review step show.</summary>
    public string? Result { get; set; }

    /// <summary>What the step agent said through report_status (blocked or question parks the step for the user).</summary>
    public StepReport? Report { get; set; }

    /// <summary>What the user wrote when approving this gate step; the next agent step gets it in its prompt (<see cref="ReviewNotes"/>).</summary>
    public string? ReviewNote { get; set; }

    /// <summary>The questions an agent step listed (ask_questions or a questions block), or an answer step's copy of them.</summary>
    public List<StepQuestion>? Questions { get; set; }

    /// <summary>On an answer step: the user's answer to each of <see cref="Questions"/>, in order.</summary>
    public List<string>? Answers { get; set; }

    /// <summary>The step whose session this step resumed (forked), when it did.</summary>
    public string? ResumedFrom { get; set; }

    /// <summary>How many steps the session this step runs in spans (1 unless it continues); recomputed from the definition on every read.</summary>
    public int ChainLength { get; set; } = 1;

    /// <summary>The chain is long or the context is near the model's window (<see cref="WorkflowLimits"/>); recomputed on every read.</summary>
    public bool ChainWarning { get; set; }
}

/// <summary>The agent's own word on its step: done, blocked or question, with a one-line note.</summary>
public sealed class StepReport
{
    public string Status { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <summary>One question an agent step left for the user, with optional suggested answers.</summary>
public sealed class StepQuestion
{
    public string Text { get; set; } = "";
    public List<string>? Options { get; set; }
}

/// <summary>Token counts of a step's session as its CLI transcript reports them; context = input + cache read + cache creation.</summary>
public sealed class StepUsage
{
    public long ContextTokens { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CacheReadTokens { get; set; }
    public string? Model { get; set; }

    /// <summary>The context window of <see cref="Model"/> per <see cref="Agents.ModelSpecs.ContextWindow"/>.</summary>
    public long ContextWindow { get; set; }
}

/// <summary>The per-step agent modes and how a continue step finds its source.</summary>
public static class StepAgents
{
    public const string AgentKind = "agent";
    public const string ReviewKind = "review";
    public const string AnswerKind = "answer";

    public const string New = "new";
    public const string Handoff = "handoff";
    public const string Continue = "continue";
    private const string ContinuePrefix = "continue:";

    public static bool IsContinue(string? agent) => agent == Continue || (agent?.StartsWith(ContinuePrefix, StringComparison.Ordinal) ?? false);

    public static bool IsValid(string? agent) => agent is New or Handoff or Continue || (agent is not null && agent.StartsWith(ContinuePrefix, StringComparison.Ordinal) && agent.Length > ContinuePrefix.Length);

    /// <summary>Maps an older context field to an agent mode (previous or missing is handoff, fresh is new) and blanks empty provider/model.</summary>
    public static void Normalize(WorkflowDef def)
    {
        foreach (var step in def.Steps)
        {
            if (step is null) continue;
            step.Agent ??= step.Context == "fresh" ? New : Handoff;
            step.Context = null;
            if (string.IsNullOrWhiteSpace(step.Provider)) step.Provider = null;
            if (string.IsNullOrWhiteSpace(step.Model)) step.Model = null;
            if (string.IsNullOrWhiteSpace(step.ExtraPrompt)) step.ExtraPrompt = null;
        }
    }

    /// <summary>The index of the agent step a continue step at <paramref name="index"/> resumes, or -1 when it has none.</summary>
    public static int SourceIndex(WorkflowDef def, int index)
    {
        var agent = def.Steps[index].Agent;
        if (agent == Continue) return NearestAgentBefore(def, index);
        if (agent is null || !agent.StartsWith(ContinuePrefix, StringComparison.Ordinal)) return -1;
        var id = agent[ContinuePrefix.Length..];
        return def.Steps.FindIndex(0, index, s => s.Id == id && s.Kind == AgentKind);
    }

    /// <summary>The index of the last agent step before <paramref name="index"/>, or -1.</summary>
    public static int NearestAgentBefore(WorkflowDef def, int index)
    {
        for (var i = index - 1; i >= 0; i--)
            if (def.Steps[i].Kind == AgentKind) return i;
        return -1;
    }

    /// <summary>Whether a step of <paramref name="kind"/> waits on the user instead of running an agent (review or answer).</summary>
    public static bool WaitsForUser(string? kind) => kind is ReviewKind or AnswerKind;

    /// <summary>The index of the agent step an answer step at <paramref name="index"/> asks from, or -1.</summary>
    public static int AskerIndex(WorkflowDef def, int index)
    {
        var from = def.Steps[index].AskFrom;
        return from is null ? NearestAgentBefore(def, index) : def.Steps.FindIndex(0, index, s => s.Id == from && s.Kind == AgentKind);
    }

    /// <summary>Every step's chain length in one forward pass (a source always comes before the step that continues it).</summary>
    public static int[] ChainLengths(WorkflowDef def)
    {
        var lengths = new int[def.Steps.Count];
        for (var i = 0; i < lengths.Length; i++)
            lengths[i] = SourceIndex(def, i) is >= 0 and var source ? lengths[source] + 1 : 1;
        return lengths;
    }

    /// <summary>How many steps a continue chain ending at <paramref name="index"/> spans (1 for a step that does not continue).</summary>
    public static int ChainLength(WorkflowDef def, int index)
    {
        var length = 1;
        for (var i = SourceIndex(def, index); i >= 0; i = SourceIndex(def, i)) length++;
        return length;
    }
}

public sealed class RunChip
{
    public string Label { get; set; } = "";
    public string NodeId { get; set; } = "";
}

public sealed class RunMessage
{
    public string Id { get; set; } = "";
    public string Target { get; set; } = "run";
    public string Role { get; set; } = "user";
    public string Text { get; set; } = "";
    public string At { get; set; } = "";
    public List<RunChip>? Chips { get; set; }
}

public sealed class RedoCard
{
    public List<string> Reruns { get; set; } = [];
    public List<string> Keeps { get; set; } = [];
    public List<string> SetsAside { get; set; } = [];
    public string Note { get; set; } = "";
}

public sealed class RedoProposal
{
    public string From { get; set; } = "";
    public RedoCard Card { get; set; } = new();
}

public sealed class StepEdit
{
    public string Prompt { get; set; } = "";
    public bool SaveToWorkflow { get; set; }
}

public sealed class MessageReply
{
    public string Reply { get; set; } = "";
    public string MessageId { get; set; } = "";
}

public sealed class Run
{
    public string Id { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public string State { get; set; } = RunStates.Running;
    public string? CurrentStepId { get; set; }
    public string? StopAfter { get; set; }
    public int Attempt { get; set; } = 1;
    public List<RunAttempt> Attempts { get; set; } = [];
    public List<string> Breakpoints { get; set; } = [];
    public List<StepRecord> Steps { get; set; } = [];
    public List<RunMessage> Messages { get; set; } = [];
    public RedoProposal? RedoProposal { get; set; }
    public Dictionary<string, string> PromptOverrides { get; set; } = [];
    public Dictionary<string, string> Inputs { get; set; } = [];
}

/// <summary>The camelCase wire and disk shape of definitions and run records.</summary>
public static class WorkflowJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}

/// <summary>Picks an agent's final answer out of a step's rendered output lines.</summary>
public static class StepResults
{
    private const int MaxChars = 4000;

    /// <summary>The prose after the last tool/status line, preserving Markdown within the answer, or null when empty.</summary>
    public static string? Extract(string output)
    {
        var lines = output.Split('\n');
        var end = lines.Length;
        while (end > 0 && (string.IsNullOrWhiteSpace(lines[end - 1]) || IsBoundary(lines[end - 1]))) end--;
        var start = end;
        while (start > 0 && !IsBoundary(lines[start - 1])) start--;
        if (start == end) return null;
        var text = string.Join('\n', lines[start..end]).Trim();
        return text.Length <= MaxChars ? text : "..." + text[^MaxChars..];
    }

    private static bool IsBoundary(string line)
    {
        var text = line.Trim();
        return text.StartsWith("⏺ ", StringComparison.Ordinal)
            || text.StartsWith("↳ error: ", StringComparison.Ordinal)
            || text.StartsWith("✗ ", StringComparison.Ordinal)
            || text == "✓ done"
            || System.Text.RegularExpressions.Regex.IsMatch(text, @"\A✓ done in [0-9]+s\z");
    }
}
