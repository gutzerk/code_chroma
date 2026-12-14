using System.Text.Json.Nodes;
using CodeChroma.Bridge.Stores;
using CodeChroma.Bridge.Workspaces;

namespace CodeChroma.Bridge.Workflows;

/// <summary>The questions an agent step leaves for an answer step: read from ask_questions or a fenced questions block, and the answers' limits.</summary>
public static class StepQuestions
{
    public const int MaxQuestions = 20;
    public const int MaxQuestionChars = 1000;
    public const int MaxOptions = 6;
    public const int MaxOptionChars = 200;
    public const int MaxAnswerChars = 4000;
    public const string NoAnswer = "no answer, decide yourself";
    private const string Fence = "```";
    private const string BlockTag = "questions";

    /// <summary>The prompt suffix for an agent step whose questions the next step shows to the user.</summary>
    public const string AskInstruction = "\n\nThe next step shows your open questions to the user and passes the answers on. Do not ask in chat and do not use AskUserQuestion. " +
        "Before you finish, list every question you need answered: call the ask_questions tool if you have it, otherwise end your reply with a block like\n" +
        "```questions\n- First question?\n  * a suggested answer\n  * another suggested answer\n- Second question?\n```\n" +
        "If you have no questions, leave the block out.";

    /// <summary>The questions in the last ```questions block of <paramref name="output"/>, or null when there is none or it is empty.</summary>
    public static List<StepQuestion>? Parse(string? output)
    {
        if (string.IsNullOrEmpty(output) || !output.Contains(Fence + BlockTag, StringComparison.Ordinal)) return null;
        var lines = output.Replace("\r", "").Split('\n');
        List<StepQuestion>? found = null;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() != Fence + BlockTag) continue;
            var block = new List<StepQuestion>();
            for (i++; i < lines.Length && lines[i].Trim() != Fence; i++) AddLine(block, lines[i]);
            if (block.Count > 0) found = block;
        }
        return found is null ? null : Clamp(found);
    }

    /// <summary>The questions in an ask_questions call; a 400 when the list is missing, empty or too long.</summary>
    public static List<StepQuestion> FromJson(JsonNode? node)
    {
        if (node is not JsonArray items || items.Count == 0) throw new BridgeException(400, "questions must be a non-empty list");
        if (items.Count > MaxQuestions) throw new BridgeException(400, $"at most {MaxQuestions} questions");
        var questions = new List<StepQuestion>();
        foreach (var item in items)
        {
            var text = item is JsonValue ? Json.Str(item) : Json.Str(item?["text"]);
            if (string.IsNullOrWhiteSpace(text)) throw new BridgeException(400, "every question needs text");
            var options = ((item as JsonObject)?["options"] as JsonArray)?.Select(o => Json.Str(o)).Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o!).ToList();
            questions.Add(new StepQuestion { Text = text.Trim(), Options = options is { Count: > 0 } ? options : null });
        }
        return Clamp(questions);
    }

    /// <summary>The trimmed answers, one per question: a blank or missing one becomes <see cref="NoAnswer"/>; a 400 when one is too long or there are more than questions.</summary>
    public static List<string> NormalizeAnswers(IReadOnlyList<string?> answers, int questionCount)
    {
        if (answers.Count > questionCount) throw new BridgeException(400, "more answers than questions");
        var normalized = new List<string>();
        for (var i = 0; i < questionCount; i++)
        {
            var text = i < answers.Count ? answers[i]?.Trim() : null;
            if (text is { Length: > MaxAnswerChars }) throw new BridgeException(400, $"an answer is longer than {MaxAnswerChars} characters");
            normalized.Add(string.IsNullOrEmpty(text) ? NoAnswer : text);
        }
        return normalized;
    }

    private static void AddLine(List<StepQuestion> block, string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith("* ", StringComparison.Ordinal) && block.Count > 0 && char.IsWhiteSpace(line, 0))
        {
            (block[^1].Options ??= []).Add(trimmed[2..].Trim());
            return;
        }
        if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal)) trimmed = trimmed[2..].Trim();
        else if (trimmed.Length == 0) return;
        else if (block.Count > 0 && char.IsWhiteSpace(line, 0))
        {
            block[^1].Text += " " + trimmed;
            return;
        }
        block.Add(new StepQuestion { Text = trimmed });
    }

    /// <summary>Caps the count and lengths so one agent cannot flood the form or the next prompt.</summary>
    private static List<StepQuestion> Clamp(List<StepQuestion> questions) => questions.Take(MaxQuestions).Select(q => new StepQuestion
    {
        Text = Cut(q.Text, MaxQuestionChars),
        Options = q.Options?.Take(MaxOptions).Select(o => Cut(o, MaxOptionChars)).ToList() is { Count: > 0 } options ? options : null,
    }).ToList();

    /// <summary>A deep copy, so a record never shares its list with another record.</summary>
    public static List<StepQuestion> Copy(IEnumerable<StepQuestion> questions) =>
        questions.Select(q => new StepQuestion { Text = q.Text, Options = q.Options?.ToList() }).ToList();

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd() + " …";
}
