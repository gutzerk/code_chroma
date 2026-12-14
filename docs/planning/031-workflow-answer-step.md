# 031 — Workflow answer step: answer the agent's questions in the right panel

Status: Done — current-state reference is [`docs/architecture/workflows.md`](../architecture/workflows.md) ("Answer steps"); this file no longer is the source of truth.

## Problem

Plan 030 made an approve note reach the next agent's prompt, but real runs still lose the user's answers. The last mile (`ReviewNotes.Build` → prompt) works; the run rarely gets to it.

| # | Where the answer is lost | Why |
|---|---|---|
| 1 | The step never parks | A gate exists only when a **claude** step calls `report_status` with `question`/`blocked`. Agents often ask in their final text, or call native `AskUserQuestion` (no answer in `-p` mode), then exit 0. The step is `done`, there is no Note field, and the next step starts with nothing. |
| 2 | codex / kimi / gemini steps | They get no per-run MCP (`WorkflowRunner.cs` adds `--mcp-config` only for `claude`), so they can never park. |
| 3 | Questions squeezed into one line | `StepReports.Instruction` asks for "a one-line note". Several questions become one line; the user answers them in one free-text Note. |
| 4 | "Open agent" | Opens a **forked** session in the Agents tab. Anything typed there stays in the fork. |
| 5 | Step message (`POST /runs/{id}/message`) | The reply is kept only in `Run.Messages`; no launch prompt reads it. |
| 6 | `ask_user` | Wired only for interactive windows (`ICliAdapter.Mcp`); headless steps do not get it, and its answers are typed into a terminal the step does not have. |
| 7 | Note typed in the row | `StepControls` keeps the note in `useState`; a re-mount of the row drops it. |

Tests did not catch it: `WorkflowRunnerTests` call `ReportFromStep(..., "question", ...)` directly, so no test runs an agent that actually asks.

## Goal

A new step kind, **Answer questions** (`kind: "answer"`). The agent step before it ends with a structured list of questions. The run stops on the answer step, and the right panel shows a form: each question with its own answer box. The user presses **Send answers**. The next agent step gets every question with its answer in its prompt, in every agent mode.

Done means: a real claude step and a codex step (FakeCli, no `ReportFromStep` shortcut) each produce questions → the run parks on the answer step → the form shows them → Send answers → the next agent's launch prompt holds all Q/A pairs; this survives a bridge restart, a redo of the next step and a resume.

## Decisions

### Definition and validation

| Topic | Decision |
|---|---|
| Step kind | `answer`, next to `agent` and `review`. A "You" kind like `review`: no `prompt`, `skill`, `agent`, `provider`, `model`, `extraPrompt`, `input`. |
| `askFrom` | New `WorkflowStep.AskFrom`: an earlier agent step id; null means the nearest earlier agent step. Validation: an earlier agent step must exist; a set `askFrom` must name one. |
| `sendBackTo` | Allowed on an answer step, same rule as on review. Default target is `askFrom`. |
| Validation code | `WorkflowValidation.Validate`: accept the kind; the "You step has no agent…" check in `AgentProblem` covers `answer` too (today every non-`review` step is treated as an agent); the "only agent steps can ask for an input" check too. |
| Older apps | The workflow store is machine-wide, so an older install will refuse a workflow with an answer step. Accepted; noted in the release notes. |

### How the agent gives its questions

| Topic | Decision |
|---|---|
| claude | New per-run MCP tool `ask_questions {questions: [{text, options?: string[]}]}` (1–20 questions, ≤1000 chars each, ≤6 options of ≤200 chars). Stores `StepRecord.Questions` on the running step; 409 when no step runs, like `report_status`. The agent then finishes normally. |
| Any CLI | Fallback: a fenced ```` ```questions ```` block in the step's final output, one `- question` per line, optional `  * option` lines under it. `StepQuestions.Parse` reads it from the full output (not from `Result`, which is cut at 4000 chars). MCP wins when both exist. |
| `report_status(question)` | Still parks the agent step as today (030 stays). When the next step is an answer step and the asker left no `Questions`, its report note becomes one question, so the answer step still has something to show. |
| Prompt suffix | When the next non-skipped step is an answer step that asks from this step, the asking step's prompt ends with: do not ask in chat or with `AskUserQuestion`; list every open question with `ask_questions` (claude) or the `questions` block, then finish. This suffix goes to every CLI, not only claude. |
| Native AskUserQuestion | Claude steps get `--disallowedTools AskUserQuestion`: it cannot be answered headless. Check the flag order against `CliAdapters` (`--mcp-config` is variadic). |
| Rerun of the asker | `Questions` is cleared when the step (re)starts, next to `record.Report = null`. |

### Running the answer step

| Topic | Decision |
|---|---|
| Park | `TryBegin` gets an `answer` branch: copy the asker's questions into the answer step's `Questions`, then `RunCommand.ReviewStep`, status `needs_you`. Breakpoints work as on any step. |
| No questions | Status `skipped`, output `--- <asker slug> asked no questions ---`, the run goes on. |
| Answer route | `POST /runs/{id}/answers {answers: string[], note?}` (one per question, in order). Legal only when the run is `needs_you` on an answer step, else 409. Each answer ≤ 4000 chars, note ≤ `ReviewNotes.MaxChars`; above → 400, run stays parked. A blank answer is stored as "no answer, decide yourself". Stores `StepRecord.Answers` and `ReviewNote`, step `done`, then continues like approve (`ApproveLast` on the last step). Output trail `--- answered <n> questions ---`. |
| Plain approve | `review {decision: "approve"}` on an answer step is refused (409): the answers go through the answer route only, so nothing is half-stored. |
| Send back | `review {decision: "sendBack", note}` reruns `sendBackTo` (default `askFrom`), same path as today. Typed answers are also put into the send-back note, so they are not lost. |
| Redo | Redo stays agent-only. Redo of the asker gives the answer step a fresh record, so old answers drop with old questions. |
| View | `CloneStep` (`WorkflowRunner.Steer.cs`) copies `Questions` and `Answers`; without it the API never returns them. |

### Prompt for the next agent

| Topic | Decision |
|---|---|
| Block | `ReviewNotes.Build` gets a third block shape for an answer record: `Questions from <asker slug> and the user's answers:` then `1. Q: …` / `   A: …` per pair, then `Also:` + note when set. Questions on `> `-prefixed lines, as in 030. |
| Hand-off | `WithContext` skips `answer` steps like `review`, so a hand-off still gets the asker's result, not the empty answer step. |
| Durability | Read from records at launch, as in 030: redo of the next step, resume-from and `Recover` carry the answers; a step resuming its own session does not get them twice. |
| Size | Answers of one step ≤ 20 × 4000 chars. The block is not trimmed: the answers are the point of the step. |

### Right panel (web)

| Topic | Decision |
|---|---|
| Form | New `AnswerForm.tsx`: each question (Markdown), option chips that fill its box, a textarea per question, an optional "Anything else" note, **Send answers** (Cmd/Ctrl+Enter) and **Send back**. |
| Placement | In `RunDetail`, pinned at the top while the run waits on it; also in the step's expanded row (`StepRail`). The collapsed strip and runs list say "Waiting for your answers" instead of the generic needs-you text. |
| Finished step | Shows the Q/A pairs read-only. |
| Drafts | In `workflowStore`, keyed by `runId:stepId`, not component state; cleared after a successful send. Error of the route is shown under the form, and the draft stays. |
| Hints | On a parked step's "Open agent" and on the step message box: "Answers typed here do not reach the next step; use the answer step." |

### Workflow skill

`skills/codechroma-workflow/SKILL.md` (the "With an agent" designer) learns `kind: "answer"`: the fields (`askFrom`, optional `sendBackTo`), one example with an answer step, and a rule: put an answer step right after an agent step that may need the user's decisions (investigate, plan, design), not after one that only applies known work. Edit only in `skills/`; `.claude/skills/` is regenerated by `SkillSync`.

### Python bridge

Workflows are C#-only (AGENTS.md exception): no Python port, no `bridge_contract` case.

## Touch points

| Area | File | Change |
|---|---|---|
| Model | `Workflows/Models.cs` | `WorkflowStep.AskFrom`; `StepRecord.Questions` (list of `{text, options}`), `StepRecord.Answers` (list of strings); `StepAgents` helper for the asker index. |
| Validation | `Workflows/WorkflowValidation.cs` | Kind list, `askFrom` rule, `AgentProblem` and input checks treat `answer` as a You step. |
| Parse | new `Workflows/StepQuestions.cs` | Fenced-block parser and limits. |
| MCP | `Workflows/WorkflowRunner.Steer.cs` | `ask_questions` tool; `CloneStep` copies new fields. |
| Run loop | `Workflows/WorkflowRunner.cs`, `WorkflowRunner.Answers.cs` | `TryBegin` branch, skip with no questions, clear `Questions` on launch, prompt suffix, `--disallowedTools`, `Answer(...)` method, approve refused on answer steps, send-back default, `WithContext` skip. |
| Prompt | `Workflows/ReviewNotes.cs` | Answer block. |
| Route | `Routes/WorkflowRoutes.cs` | `POST /runs/{id}/answers`. |
| Web types | `workflows/types.ts` | Kind union, `askFrom`, `questions`, `answers`; helpers at `kind === "agent"` checks. |
| Web client | `engine-client/EngineClient.ts`, `workflows/workflowClient` | `answerRun(runId, answers, note)`. |
| Web logic | `workflows/runControls.ts` | Every `kind === "review"` / `!== "agent"` branch: step chips (`you` → `answers`), descriptions, `noteTarget`, `handoverFor`, row actions (Send answers instead of Approve). |
| Web UI | `workflows/StepRail.tsx`, `RunDetail.tsx`, new `AnswerForm.tsx`, `RunsList.tsx`, `agents/activity/CollapsedStrip.tsx` | Form, placement, labels. |
| Editor | `workflows/WorkflowEditorDialog.tsx` (+ `.css`) | Third kind in the segment; "Ask from" select; connector label `questions → you`; `askFrom` reset on delete/reorder like `sendBackTo`; `newStep`/earlier-agent lists skip answer steps; `data-kind="answer"` styles. |
| List | `workflows/AllWorkflows.tsx` | `answers` chip. |
| Mock | `workflows/mockWorkflows.ts` | Parse, park, skip, answer route — same rules as the bridge. |
| Skill | `skills/codechroma-workflow/SKILL.md` | See above. |
| Docs | `docs/architecture/workflows.md` | Kinds, MCP tools, routes, prompt blocks, UI, gotchas. |

## Stages

1. **Bridge model, validation, parse** — Models, `WorkflowValidation`, `StepQuestions`, `ask_questions`, `CloneStep`.
2. **Bridge run flow** — `TryBegin`, skip, suffix, `--disallowedTools`, answer route, approve refusal, send back, `WithContext`, `ReviewNotes`.
3. **Web** — types, client, store drafts, `AnswerForm`, placement and labels, editor, list chips, mock.
4. **Skill** — `codechroma-workflow` SKILL.md.
5. **Docs** — `workflows.md`, then mark this file Done.

## Tests

- `ReviewNotesTests`: answer block shape, blank answers, note after the pairs, oldest-first with a review gate in between.
- `StepQuestionsTests`: block with and without options, no block, limits, MCP list wins.
- `WorkflowValidationTests`: answer step first; bad `askFrom`; answer step with a prompt/provider/input.
- `WorkflowRunnerTests` (FakeCli emits a real `questions` block, no `ReportFromStep`): park on the answer step → answers → next prompt holds every pair, in new, hand-off and continue mode; hand-off context still shows the asker's result; no questions → skipped; `report_status(question)` with no list → one question; approve refused; 409 outside the gate; 400 over a cap; send back carries the answers; answers survive redo of the next step and `Recover`; questions cleared on rerun of the asker; `CloneStep` returns both lists; claude args hold `--disallowedTools AskUserQuestion` in the right place.
- Skill: the SKILL.md example (with its answer step) passes `WorkflowValidation.Validate` (a C# test reads the JSON block from the file).
- Web: `AnswerForm.test.tsx` (questions render, option chip fills the box, Cmd/Ctrl+Enter sends, draft survives re-mount, error keeps the draft), `StepRail`/`RunDetail` placement, `runControls` labels, editor kind and `askFrom` reset, `mockWorkflows.test.ts`.

## Non-goals

- Making "Open agent" or step messages feed the next step (gaps 4–5): only a hint in the UI.
- `ask_user` for headless steps (gap 6).
- Writing answers into the worktree as a file (it would land in checkpoints and commits).
