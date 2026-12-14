using CodeChroma.Bridge.Workspaces;

namespace CodeChroma.Bridge.Workflows;

/// <summary>Notes the user wrote when approving a gate step, and the prompt block that carries them to the next agent step.</summary>
public static class ReviewNotes
{
    public const int MaxChars = 4000;

    /// <summary>Longest first line the output trail shows before it is cut.</summary>
    public const int TrailChars = 120;

    /// <summary>The trimmed note, or null when blank; a note over <see cref="MaxChars"/> is a 400.</summary>
    public static string? Normalize(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        var trimmed = note.Trim();
        if (trimmed.Length > MaxChars) throw new BridgeException(400, $"the note is longer than {MaxChars} characters");
        return trimmed;
    }

    /// <summary>The note's first line, cut at <see cref="TrailChars"/>, for the one-line output trail.</summary>
    public static string FirstLine(string note)
    {
        var end = note.IndexOf('\n');
        var line = (end < 0 ? note : note[..end]).TrimEnd();
        if (line.Length > TrailChars) return line[..TrailChars].TrimEnd() + " …";
        return end < 0 ? line : line + " …";
    }

    /// <summary>The notes of the approved gate steps since the previous agent step (that step included when it parked itself), oldest first; null when none.</summary>
    public static string? Build(WorkflowDef def, IReadOnlyList<StepRecord> records, int agentIndex)
    {
        var blocks = new List<string>();
        for (var i = agentIndex - 1; i >= 0; i--)
        {
            var step = def.Steps[i];
            var record = records.FirstOrDefault(r => r.StepId == step.Id);
            if (record is null || record.Status == "skipped") continue;
            if (record.Status == "done" && step.Kind == StepAgents.AnswerKind && record.Answers is { Count: > 0 }) blocks.Insert(0, AnswerBlock(def, i, record));
            else if (record.Status == "done" && record.ReviewNote is { } note) blocks.Insert(0, Block(step, record, note));
            if (step.Kind == StepAgents.AgentKind) break;
        }
        return blocks.Count == 0 ? null : string.Join("\n\n", blocks);
    }

    private static string Block(WorkflowStep step, StepRecord record, string note) => record.Report switch
    {
        { Status: "question" } report => $"{step.Slug} asked the user:\n{Indent(report.Note)}\nThe user's answer:\n{note}",
        { Status: "blocked" } report => $"{step.Slug} was blocked and told the user:\n{Indent(report.Note)}\nThe user's reply:\n{note}",
        _ => $"Reviewer notes (approved {step.Slug}):\n{note}",
    };

    /// <summary>Every question of an answer step with the user's answer, then the user's extra note when there is one.</summary>
    private static string AnswerBlock(WorkflowDef def, int index, StepRecord record)
    {
        var asker = StepAgents.AskerIndex(def, index);
        var sb = new System.Text.StringBuilder($"Questions from {(asker < 0 ? "the previous step" : def.Steps[asker].Slug)} and the user's answers:");
        var questions = record.Questions ?? [];
        for (var q = 0; q < record.Answers!.Count; q++)
        {
            var text = q < questions.Count ? questions[q].Text : "(question missing)";
            sb.Append($"\n{q + 1}. Q:\n").Append(Indent(text)).Append("\n   A: ").Append(record.Answers[q].Replace("\n", "\n      "));
        }
        if (record.ReviewNote is { } note) sb.Append("\nAlso:\n").Append(note);
        return sb.ToString();
    }

    /// <summary>The agent's report note set off by "> " on every line, so its quotes and line breaks cannot blur into the answer.</summary>
    private static string Indent(string? text) =>
        string.Join("\n", (string.IsNullOrWhiteSpace(text) ? "(no details)" : text.Trim()).Split('\n').Select(l => "> " + l.TrimEnd('\r')));
}
