# 030 — Workflow review notes: approve with a note that reaches the next step

Status: Specification

Current-state reference: [`docs/architecture/workflows.md`](../architecture/workflows.md) ("Review step", "Step agent", "report_status").

## Problem

A run parks as `needs_you` in two places: a "You" (review) step, and an agent step that called `report_status` with `blocked`/`question`. The user can only **Approve** (move on, nothing said) or **Send back** (reset the worktree to the target step's checkpoint and rerun it with the note).

There is no way to say "this is fine, go on, but keep X in mind" or to answer the agent's question and let the run continue. Today:

- `POST /runs/{id}/review {decision:"approve", note}`: the route passes `note`, but `WorkflowRunner.Review` drops it on the approve branch (`WorkflowRunner.cs:415`).
- The UI has a "Send-back note" textarea (`StepRail.tsx` `StepControls`), and `perform("approve")` never sends it.
- A hand-off step's context (`WithContext`) skips review steps entirely, so even a stored note would not reach the next agent.

## Goal

At a `needs_you` gate the user can write a note (remarks, or answers to the agent's question) and press **Approve**. The run continues and the next agent step gets that note in its prompt. Send back is unchanged.

Done means: approve with a note on a review step or on a question-parked agent step → the next agent step's launch prompt contains the note, whatever its agent mode; the note is stored on the run record, shown on the step card, survives a bridge restart and a redo of the next step.

## Decisions

| Topic | Decision |
|---|---|
| Where the note lives | New `StepRecord.ReviewNote` (string?, trimmed, null when empty) on the gate step's record: the review step, or the agent step parked by `report_status`. Persisted with the run; no new run-level field. |
| Who receives it | The next non-skipped **agent** step after the gate. If the next step is another review step, notes accumulate and go to the first agent step after them all. Approving the last step only stores the note. |
| How it is computed | At launch, from records, not from a one-shot handle field (unlike `Handle.Note` for send back): collect `ReviewNote`s of `done` gate steps between the previous agent step and this one. So a redo/restart-from of the next step, or `Recover` after a bridge restart, re-reads the same notes. |
| Agent modes | All modes receive it: `handoff` (added to the context block), `new` and `continue` (prepended as their own block). `new` means "no previous agent's output", not "ignore the user"; a reviewer's note is addressed to the next stage. |
| Prompt shape | `Reviewer notes (approved <slug>):\n<note>\n\n` before the task; for a question-parked agent step: `Answer from the user to <slug>'s question "<report.note>":\n<note>`. One block per gate, in step order. Built by a pure static helper (`ReviewNotes.Build`) so it is unit-tested without FakeCli. |
| Length | Cap at 4000 chars per note (same as `ContextTailChars`); the route 400s above it. The UI textarea gets `maxLength`. |
| Send back | Unchanged (resets and reruns with the note). The textarea is shared: one "Note" field feeds whichever button is pressed. |
| Output trail | Approve with a note appends `--- approved with note: <first line> ---` to the gate step's output, mirroring `--- sent back: ... ---`. |
| Python bridge | Workflows are C#-only; no Python port and no `bridge_contract` case (allowed exception in `AGENTS.md`). |
| Same-agent answer | Out of scope: answering a question by resuming **the same** step's session without a reset (no rerun, no new attempt). Possible follow-up: a third decision `answer` that resumes `--resume <sessionId>` with the note. |

## Stages

### Stage 1 — C# bridge (production path)

1. `Workflows/Models.cs`: add `StepRecord.ReviewNote` (one-line doc comment). Clear it when the step's record is reset for a new attempt (records built fresh in `RerunFrom` already start empty; check `ResumeFrom`/restart paths too).
2. `Workflows/WorkflowRunner.cs` `Review`: on `approve`, store the trimmed note on `review` (the current step record) and append the output trail line, before `Transition`/`Drive`. Reject notes over the cap with `BridgeException(400, ...)`.
3. New `Workflows/ReviewNotes.cs`: `static string? Build(WorkflowDef def, IReadOnlyList<StepRecord> records, int agentIndex)` — walks back from `agentIndex - 1` to the previous non-skipped agent step **that is not itself the gate**, collecting `done` records with a `ReviewNote` (a question-parked agent step is both the gate and the previous agent: its own note is included, then the walk stops).
4. `RunAgentStep`: prepend `ReviewNotes.Build(...)` to the task for every launch mode, after `WithContext` and before `RedoPrompt`/`BuildPrompt`. For a redo, keep the redo note first (it is the more recent instruction), reviewer notes after.
5. `Routes/WorkflowRoutes.cs`: no shape change; the note already flows. Validate length there or in `Review` (one place).

Tests in `dotnet/CodeChroma.Bridge.Tests/Workflows/`:
- `ReviewNotesTests` (pure): handoff/new/continue next step; two consecutive review steps → both notes in order; skipped review step ignored; question-parked agent step → "Answer from the user" block; no notes → null.
- `WorkflowRunnerTests`: `Approving_a_review_with_a_note_passes_it_to_the_next_agent_step` (`Define(("build","agent"),("check","review"),("ship","agent"))`, approve with note, assert `_cli.Invocations()[1]["args"]` contains it and `Step(..., "check").ReviewNote` is set); approve of a question-parked agent step with an answer; approve without a note leaves the prompt unchanged; approving the last step stores the note and finishes; redo of the next step still carries the note; note over the cap → 400.

### Stage 2 — Web canvas

1. `types.ts`: `StepRecord.reviewNote?: string | null`.
2. `StepRail.tsx` `StepControls`: rename the field to "Note" (placeholder: "Remarks or answers for the next step — or what to change when sending back"), `maxLength` = 4000; `perform("approve")` passes `note.trim() || undefined`. The Approve button reads "Approve with note" when the field is non-empty, with a hint naming the receiving step ("Goes to step N · <slug>", from a new `runControls.noteTarget(def, index)`; "Stored only — this is the last step" when none). Keep `data-testid="sendback-note-<slug>"` or rename to `step-note-<slug>` and update tests/e2e together.
3. Finished gate step card: show "Your note: …" (`review-note-<slug>`); on the receiving agent step, a small "Got reviewer notes from <slug>" line next to the hand-off pill (`betweenLabel` stays as is).
4. `mockWorkflows.ts` / `mockBridge.ts`: store `reviewNote` on approve so the mock-backed canvas behaves the same.

Tests: `StepRail.test.tsx` (approve sends the note; label switches; hint text; stored note rendered), `runControls.test.ts` (`noteTarget`), `mockWorkflows.test.ts` (approve stores the note), `workflowClient.test.ts` if the request body assertion lives there.

### Stage 3 — Docs

- `docs/architecture/workflows.md`: "Review step" bullet (approve with note, `ReviewNote`, who receives it and the prompt block), run detail paragraph (Note field, hint, stored note), tests list.
- Mark this plan Done and point it at `workflows.md` per the planning hand-off rule.

## Open questions

1. Should `new` steps really receive notes? (Proposed: yes.) Alternative: a per-step toggle "Receives reviewer notes" in the editor — more control, more UI.
2. Should a question-parked agent step's answer go to the **next** step (this plan) or back to the **same** agent (follow-up `answer` decision)? For "the agent asked which DB to use" the same agent is usually the right recipient.
3. Should notes also be offered to the agent's next step when the user approves a *breakpoint* (`held`) gate? Proposed: no — breakpoints are "pause before", not review.

## Out of scope

Editing a note after approval, threaded discussion at a gate, notes on Skip, Python bridge parity.
