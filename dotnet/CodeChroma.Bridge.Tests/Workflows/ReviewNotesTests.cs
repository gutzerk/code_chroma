using CodeChroma.Bridge.Workspaces;
using CodeChroma.Bridge.Workflows;
using Xunit;

namespace CodeChroma.Bridge.Tests.Workflows;

public class ReviewNotesTests
{
    private static WorkflowDef Def(params (string Id, string Kind)[] steps) => new()
    {
        Id = "wf", Name = "wf",
        Steps = steps.Select(s => new WorkflowStep { Id = s.Id, Slug = s.Id, Kind = s.Kind, Prompt = "do " + s.Id }).ToList(),
    };

    private static StepRecord Rec(string id, string status = "done", string? note = null, StepReport? report = null) =>
        new() { StepId = id, Status = status, ReviewNote = note, Report = report };

    [Fact]
    public void An_approved_review_note_reaches_the_next_agent_step()
    {
        var def = Def(("build", "agent"), ("check", "review"), ("ship", "agent"));
        List<StepRecord> records = [Rec("build"), Rec("check", note: "keep the old API"), Rec("ship", "pending")];

        var notes = ReviewNotes.Build(def, records, 2);

        Assert.Equal("Reviewer notes (approved check):\nkeep the old API", notes);
    }

    [Fact]
    public void Consecutive_reviews_pass_every_note_oldest_first_and_skip_skipped_steps()
    {
        var def = Def(("build", "agent"), ("a", "review"), ("b", "review"), ("c", "review"), ("ship", "agent"));
        List<StepRecord> records = [Rec("build"), Rec("a", note: "first"), Rec("b", "skipped", note: "ignored"), Rec("c", note: "second"), Rec("ship", "pending")];

        var notes = ReviewNotes.Build(def, records, 4);

        Assert.Equal("Reviewer notes (approved a):\nfirst\n\nReviewer notes (approved c):\nsecond", notes);
    }

    [Fact]
    public void Notes_before_the_previous_agent_step_are_not_passed_again()
    {
        var def = Def(("one", "agent"), ("r1", "review"), ("two", "agent"), ("three", "agent"));
        List<StepRecord> records = [Rec("one"), Rec("r1", note: "for two"), Rec("two"), Rec("three", "pending")];

        var notes = ReviewNotes.Build(def, records, 3);

        Assert.Null(notes);
    }

    [Theory]
    [InlineData("question", "one asked the user:\n> which db?\nThe user's answer:\nuse postgres")]
    [InlineData("blocked", "one was blocked and told the user:\n> which db?\nThe user's reply:\nuse postgres")]
    public void An_answer_to_a_parked_agent_step_reaches_the_next_step(string status, string expected)
    {
        var def = Def(("one", "agent"), ("two", "agent"));
        List<StepRecord> records = [Rec("one", note: "use postgres", report: new StepReport { Status = status, Note = "which db?" }), Rec("two", "pending")];

        var notes = ReviewNotes.Build(def, records, 1);

        Assert.Equal(expected, notes);
    }

    [Fact]
    public void A_question_with_quotes_and_line_breaks_is_set_off_line_by_line()
    {
        var def = Def(("one", "agent"), ("two", "agent"));
        var report = new StepReport { Status = "question", Note = "Which DB?\r\nOptions: \"pg\" or \"mysql\"" };
        List<StepRecord> records = [Rec("one", note: "pg", report: report), Rec("two", "pending")];

        var notes = ReviewNotes.Build(def, records, 1);

        Assert.Equal("one asked the user:\n> Which DB?\n> Options: \"pg\" or \"mysql\"\nThe user's answer:\npg", notes);
    }

    [Theory]
    [InlineData("short", "short")]
    [InlineData("first\nsecond", "first …")]
    public void FirstLine_keeps_the_first_line(string note, string expected)
    {
        var line = ReviewNotes.FirstLine(note);

        Assert.Equal(expected, line);
    }

    [Fact]
    public void FirstLine_cuts_a_long_single_line()
    {
        var note = new string('x', ReviewNotes.TrailChars + 50);

        var line = ReviewNotes.FirstLine(note);

        Assert.Equal(new string('x', ReviewNotes.TrailChars) + " …", line);
    }

    [Fact]
    public void A_note_over_the_cap_is_refused()
    {
        var note = new string('x', ReviewNotes.MaxChars + 1);

        var error = Assert.Throws<BridgeException>(() => ReviewNotes.Normalize(note));

        Assert.Equal(400, error.Status);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("  ok  ", "ok")]
    public void Normalize_trims_and_blanks_to_null(string? note, string? expected)
    {
        var normalized = ReviewNotes.Normalize(note);

        Assert.Equal(expected, normalized);
    }

    [Fact]
    public void An_answer_step_passes_every_question_with_its_answer_and_the_extra_note()
    {
        var def = Def(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        var ask = new StepRecord
        {
            StepId = "ask", Status = "done", ReviewNote = "be quick",
            Questions = [new StepQuestion { Text = "Which db?" }, new StepQuestion { Text = "Keep API?\nfor clients" }],
            Answers = ["postgres\nversion 16", StepQuestions.NoAnswer],
        };
        List<StepRecord> records = [Rec("plan"), ask, Rec("build", "pending")];

        var notes = ReviewNotes.Build(def, records, 2);

        Assert.Equal(
            "Questions from plan and the user's answers:\n1. Q:\n> Which db?\n   A: postgres\n      version 16\n2. Q:\n> Keep API?\n> for clients\n   A: " +
            StepQuestions.NoAnswer + "\nAlso:\nbe quick", notes);
    }

    [Fact]
    public void A_skipped_answer_step_adds_nothing()
    {
        var def = Def(("plan", "agent"), ("ask", "answer"), ("build", "agent"));
        List<StepRecord> records = [Rec("plan"), Rec("ask", "skipped"), Rec("build", "pending")];

        var notes = ReviewNotes.Build(def, records, 2);

        Assert.Null(notes);
    }
}
