using CodeChroma.Bridge.Workspaces;

namespace CodeChroma.Bridge.Workflows;

/// <summary>Answer steps (plan 031): which questions an answer step shows, skipping it when none, and storing the user's answers.</summary>
public sealed partial class WorkflowRunner
{
    /// <summary>Stores the user's answers on the waiting answer step and moves the run on, like approve.</summary>
    public Run Answer(string runId, IReadOnlyList<string?> answers, string? note)
    {
        lock (_lock)
        {
            var h = Require(runId);
            if (h.Run.State != RunStates.NeedsYou || h.Run.CurrentStepId is not { } id || h.Def.Steps[IndexOf(h, id)].Kind != StepAgents.AnswerKind)
                throw new BridgeException(409, "the run is not waiting for answers");
            var record = Record(h, id);
            var normalized = StepQuestions.NormalizeAnswers(answers, record.Questions?.Count ?? 0);
            var extra = ReviewNotes.Normalize(note);
            record.Answers = normalized;
            record.ReviewNote = extra;
            AppendOutput(record, $"--- answered {normalized.Count(a => a != StepQuestions.NoAnswer)} of {normalized.Count} questions ---");
            return FinishGate(h, IndexOf(h, id), record);
        }
    }

    /// <summary>The questions the answer step at <paramref name="index"/> shows: the asker's list, else its question report as one question; null when none.</summary>
    private static List<StepQuestion>? AskedQuestions(Handle h, int index)
    {
        var asker = StepAgents.AskerIndex(h.Def, index);
        if (asker < 0) return null;
        var record = Record(h, h.Def.Steps[asker].Id);
        if (record.Status == "skipped") return null;
        if (record.Questions is { Count: > 0 } questions) return StepQuestions.Copy(questions);
        return record.Report is { Status: StepReports.Question or StepReports.Blocked, Note.Length: > 0 } report ? [new StepQuestion { Text = report.Note }] : null;
    }

    /// <summary>Marks a pending answer step skipped when its asker left no questions; true when it did. Caller holds the lock.</summary>
    private bool SkipUnasked(Handle h, int index)
    {
        var step = h.Def.Steps[index];
        var record = Record(h, step.Id);
        if (record.Status != "pending" || AskedQuestions(h, index) is not null) return false;
        var asker = StepAgents.AskerIndex(h.Def, index);
        record.Status = "skipped";
        AppendOutput(record, $"--- {(asker < 0 ? "the earlier step" : h.Def.Steps[asker].Slug)} asked no questions ---");
        Persist(h, "run.step");
        return true;
    }

    /// <summary>Whether the next non-skipped step is an answer step that shows this agent step's questions.</summary>
    private static bool FeedsAnswerStep(Handle h, WorkflowStep step)
    {
        var index = IndexOf(h, step.Id);
        var next = NextIndex(h, index);
        return next >= 0 && h.Def.Steps[next].Kind == StepAgents.AnswerKind && StepAgents.AskerIndex(h.Def, next) == index;
    }
}
