using System.Text.Json.Nodes;
using CodeChroma.Bridge.Workflows;
using CodeChroma.Bridge.Workspaces;

namespace CodeChroma.Bridge.Tests.Workflows;

/// <summary>Reading an agent step's questions from its output or ask_questions, and the answers' limits.</summary>
public sealed class StepQuestionsTests
{
    [Fact]
    public void The_last_questions_block_is_read_with_its_options_and_wrapped_lines()
    {
        var output = "plan ready\n```questions\n- old?\n```\nmore work\n```questions\n- Which database?\n  * postgres\n  * sqlite\n- Keep the old API\n  for clients?\n```\ndone";

        var questions = StepQuestions.Parse(output)!;

        Assert.Equal(2, questions.Count);
        Assert.Equal("Which database?", questions[0].Text);
        Assert.Equal(["postgres", "sqlite"], questions[0].Options!);
        Assert.Equal("Keep the old API for clients?", questions[1].Text);
        Assert.Null(questions[1].Options);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no block here")]
    [InlineData("```questions\n```")]
    public void Output_without_questions_gives_null(string output)
    {
        var questions = StepQuestions.Parse(output);

        Assert.Null(questions);
    }

    [Fact]
    public void Too_many_or_too_long_questions_are_cut()
    {
        var output = "```questions\n" + string.Join("\n", Enumerable.Range(0, 30).Select(i => "- q" + i + new string('x', 1200))) + "\n```";

        var questions = StepQuestions.Parse(output)!;

        Assert.Equal(StepQuestions.MaxQuestions, questions.Count);
        Assert.EndsWith(" …", questions[0].Text);
        Assert.True(questions[0].Text.Length <= StepQuestions.MaxQuestionChars + 2);
    }

    [Fact]
    public void An_ask_questions_call_takes_objects_or_plain_strings()
    {
        var node = JsonNode.Parse("""[{"text":" Which db? ","options":["pg",""]},"Ship today?"]""");

        var questions = StepQuestions.FromJson(node);

        Assert.Equal("Which db?", questions[0].Text);
        Assert.Equal(["pg"], questions[0].Options!);
        Assert.Equal("Ship today?", questions[1].Text);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"one\"")]
    [InlineData("[{\"text\":\" \"}]")]
    public void A_bad_ask_questions_call_is_a_400(string json)
    {
        var node = JsonNode.Parse(json);

        var error = Assert.Throws<BridgeException>(() => StepQuestions.FromJson(node));

        Assert.Equal(400, error.Status);
    }

    [Fact]
    public void Blank_and_missing_answers_become_no_answer()
    {
        var answers = StepQuestions.NormalizeAnswers([" pg ", "  "], 3);

        Assert.Equal(["pg", StepQuestions.NoAnswer, StepQuestions.NoAnswer], answers);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(1, 1)]
    public void Too_many_or_too_long_answers_are_a_400(int answerCount, int questionCount)
    {
        var text = answerCount == 1 ? new string('a', StepQuestions.MaxAnswerChars + 1) : "a";

        var error = Assert.Throws<BridgeException>(() => StepQuestions.NormalizeAnswers(Enumerable.Repeat<string?>(text, answerCount).ToList(), questionCount));

        Assert.Equal(400, error.Status);
    }
}
