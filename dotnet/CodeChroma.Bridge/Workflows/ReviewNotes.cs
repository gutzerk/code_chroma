using CodeChroma.Bridge.Workspaces;

namespace CodeChroma.Bridge.Workflows;

/// <summary>Notes the user wrote when approving a gate step, and the prompt block that carries them to the next agent step.</summary>
public static class ReviewNotes
{
    public const int MaxChars = 4000;

    /// <summary>The trimmed note, or null when blank; a note over <see cref="MaxChars"/> is a 400.</summary>
    public static string? Normalize(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        var trimmed = note.Trim();
        if (trimmed.Length > MaxChars) throw new BridgeException(400, $"the note is longer than {MaxChars} characters");
        return trimmed;
    }

    /// <summary>The note's first line, for the one-line output trail.</summary>
    public static string FirstLine(string note)
    {
        var end = note.IndexOf('\n');
        return end < 0 ? note : note[..end].TrimEnd() + " …";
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
            if (record.Status == "done" && record.ReviewNote is { } note) blocks.Insert(0, Block(step, record, note));
            if (step.Kind == "agent") break;
        }
        return blocks.Count == 0 ? null : string.Join("\n\n", blocks);
    }

    private static string Block(WorkflowStep step, StepRecord record, string note) => record.Report switch
    {
        { Status: "question" } report => $"Answer from the user to {step.Slug}'s question \"{report.Note}\":\n{note}",
        { Status: "blocked" } report => $"Reply from the user to {step.Slug}, which was blocked (\"{report.Note}\"):\n{note}",
        _ => $"Reviewer notes (approved {step.Slug}):\n{note}",
    };
}
