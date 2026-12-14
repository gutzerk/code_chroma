import type { IconName } from "./icons";
import type { AnswerDraft } from "./workflowStore";
import { agentMode, askerIndex, continueSourceIndex, continueTargetIndex, waitsForUser, type Run, type RunState, type StepKind, type StepRecord, type StepStatus, type WorkflowDef, type WorkflowStepDef } from "./types";

/** One action a step row or the run header can offer. */
export type StepAction =
  | "stopAfter"
  | "keepRunning"
  | "resume"
  | "continue"
  | "resumeFrom"
  | "approve"
  | "sendBack"
  | "skip";

/** Per-status text and glyph (icon name + text, so a status is never conveyed by colour alone). */
export const STATUS_META: Record<StepStatus, { text: string; icon: IconName }> = {
  pending: { text: "Pending", icon: "circle" },
  running: { text: "Running", icon: "play" },
  paused: { text: "Paused", icon: "pause" },
  stopping: { text: "Stopping", icon: "stopping" },
  held: { text: "Held", icon: "hold" },
  stopped: { text: "Stopped", icon: "stop" },
  needs_you: { text: "Needs you", icon: "alert" },
  done: { text: "Done", icon: "check" },
  skipped: { text: "Skipped", icon: "skip" },
};

/** Accent colour per run state for the run list and header. */
export const RUN_STATE_COLOR: Record<RunState, string> = {
  running: "#8fb0ff",
  paused: "#facc15",
  stopping: "#facc15",
  held: "#facc15",
  stopped: "#f87171",
  needs_you: "#facc15",
  done: "#4ade80",
};

export const RUN_STATE_TEXT: Record<RunState, string> = {
  running: "Running",
  paused: "Paused",
  stopping: "Stopping",
  held: "Held",
  stopped: "Stopped",
  needs_you: "Needs you",
  done: "Done",
};

export const ACTION_LABEL: Record<StepAction, string> = {
  stopAfter: "Stop after this step",
  keepRunning: "Keep running",
  resume: "Resume",
  continue: "Continue",
  resumeFrom: "Resume from here",
  approve: "Approve",
  sendBack: "Send back",
  skip: "Skip this step",
};

/** The 22px breakpoint gutter is interactive on unstarted steps only. */
export function showBreakpointToggle(step: StepRecord): boolean {
  return step.status === "pending";
}

/** Actions offered on one step row, per its status, its kind and the run around it; an answer step is finished from its form, never approved bare. */
export function stepActions(run: Run, step: StepRecord, kind?: StepKind): StepAction[] {
  switch (step.status) {
    case "pending":
      return run.state === "stopped" || run.state === "held" ? ["resumeFrom", "skip"] : ["skip"];
    case "running":
      return [run.stopAfter === step.stepId ? "keepRunning" : "stopAfter"];
    case "paused":
      return ["resume"];
    case "held":
      return ["continue", "skip"];
    case "stopped":
      return ["resumeFrom", "skip"];
    case "needs_you":
      return kind === "answer" ? ["skip"] : ["approve", "sendBack", "skip"];
    case "stopping":
    case "done":
    case "skipped":
      return [];
  }
}

export type HeaderToggle = { label: "Pause" | "Resume" | "Continue"; enabled: boolean };

/** The header's Pause / Resume / Continue control for the run's state. */
export function headerToggle(state: RunState): HeaderToggle {
  if (state === "paused") return { label: "Resume", enabled: true };
  if (state === "held") return { label: "Continue", enabled: true };
  return { label: "Pause", enabled: state === "running" };
}

/** "4 steps · 3 agent · 1 you" */
export function stepSummary(steps: { kind: string }[]): string {
  const you = steps.filter((s) => waitsForUser(s.kind as WorkflowStepDef["kind"])).length;
  const agent = steps.length - you;
  const parts = [`${steps.length} step${steps.length === 1 ? "" : "s"}`];
  if (agent) parts.push(`${agent} agent`);
  if (you) parts.push(`${you} you`);
  return parts.join(" · ");
}

/** Stop after step is legal while running or paused (the bridge's StopAfter rows). */
export function canStopAfter(state: RunState): boolean {
  return state === "running" || state === "paused";
}

/** Cancel is legal in every live state (the bridge's StopNow row), including held and awaiting review. */
export function canStopRun(state: RunState): boolean {
  return state === "running" || state === "paused" || state === "held" || state === "needs_you";
}

/** The banner sentence for a non-running state, or null when nothing needs saying; `answers` when the waiting step is an answer step. */
export function stateBanner(run: Run, stepLabel: (stepId: string | null) => string, answers = false): string | null {
  const current = stepLabel(run.currentStepId);
  switch (run.state) {
    case "paused":
      return `Paused at ${current}. The agent holds after its current tool call.`;
    case "held":
      return `Held before ${current}. Continue to run it.`;
    case "stopping":
      return `Stopping ${current}...`;
    case "stopped":
      return `Stopped at ${current}. Partial changes are kept uncommitted.`;
    case "needs_you":
      return answers ? `${current} is waiting for your answers.` : `${current} is waiting for your review.`;
    case "done":
      return "Run complete.";
    case "running":
      return run.stopAfter ? `Will hold after ${stepLabel(run.stopAfter)}.` : null;
  }
}

/** The label between step `index - 1` and `index` (index 0 has none): how context flows into that step. */
export function betweenLabel(steps: WorkflowStepDef[], index: number, previousSlug = "previous"): string | null {
  const def = steps[index];
  if (!def || index <= 0) return null;
  if (def.kind === "review") return `You review the diff from step ${index}`;
  if (def.kind === "answer") {
    const asker = askerIndex(steps, index);
    return asker < 0 ? "You answer the agent's questions" : `You answer step ${asker + 1}'s questions`;
  }
  const mode = agentMode(def.agent);
  if (mode === "new") return "Fresh start · no context";
  if (mode === "continue") {
    const source = continueSourceIndex(steps, index);
    return source < 0 ? "Resumes an earlier agent session" : `Resumes step ${source + 1}'s agent session`;
  }
  return `Passes ${previousSlug} output to step ${index + 1}`;
}

/** Longest approve/send-back note the bridge accepts (`ReviewNotes.MaxChars`). */
export const REVIEW_NOTE_MAX = 4000;

/** Longest single answer the bridge accepts (`StepQuestions.MaxAnswerChars`). */
export const ANSWER_MAX = 4000;

/** The draft key of one answer step in one run. */
export function draftKey(runId: string, stepId: string): string {
  return `${runId}:${stepId}`;
}

/** What Send back carries from an answer step: every typed answer under its question, then the extra note, so nothing typed is lost. */
export function sendBackNote(step: StepRecord, draft: AnswerDraft): string {
  const pairs = (step.questions ?? [])
    .map((q, i) => ({ q: q.text, a: draft.answers[i]?.trim() ?? "" }))
    .filter((p) => p.a)
    .map((p) => `${p.q}\n${p.a}`);
  return [...pairs, draft.note.trim()].filter(Boolean).join("\n\n");
}

/** Where an approve note goes: the next non-skipped agent step after `stepId` in the run's own step order (the definition only names kinds), or null. */
export function noteTarget(run: Run, steps: WorkflowStepDef[], stepId: string): { index: number; slug: string } | null {
  const order = run.steps.length > 0 ? run.steps.map((s) => s.stepId) : steps.map((s) => s.id);
  for (let i = order.indexOf(stepId) + 1; i > 0 && i < order.length; i++) {
    if (run.steps.find((s) => s.stepId === order[i])?.status === "skipped") continue;
    const def = steps.find((s) => s.id === order[i]);
    if (def?.kind === "agent") return { index: i, slug: def.slug };
  }
  return null;
}

/** The hint under the gate's note field: who gets the note on Approve. */
export function noteHint(target: { index: number; slug: string } | null): string {
  return target ? `On Approve it goes to step ${target.index + 1} · ${target.slug}` : "On Approve it is only stored: no agent step follows";
}

/** How a step gets its context, in the words the workflow lists and run timeline both use. */
export function stepMode(def: WorkflowStepDef, index: number): "you" | "answers" | "new" | "hand-off" | "continue" {
  if (def.kind === "review") return "you";
  if (def.kind === "answer") return "answers";
  const mode = index === 0 ? "new" : agentMode(def.agent);
  return mode === "handoff" ? "hand-off" : mode;
}

/** "step 2 of 4" for the step a run is on (the last one once the run is over). */
export function stepPosition(run: Run): { index: number; total: number } {
  const current = run.steps.findIndex((s) => s.stepId === run.currentStepId);
  if (current >= 0) return { index: current + 1, total: run.steps.length };
  const firstOpen = run.steps.findIndex((s) => s.status !== "done" && s.status !== "skipped");
  const index = isFinished(run.state) || firstOpen < 0 ? run.steps.length : firstOpen + 1;
  return { index, total: run.steps.length };
}

/** Fallback before the bridge has judged a step: amber past this many steps in one session. */
export const CHAIN_WARN_STEPS = 3;

const MODE_TEXT: Record<"new" | "handoff", string> = { new: "new", handoff: "new + hand-off" };

/** "Agent · <provider or default> · [<model> ·] new | new + hand-off | continue: <source slug>"; null for a review step; step 1 is always new. The model is the step's own, else the one its session ran on. */
export function stepModeLabel(
  steps: WorkflowStepDef[],
  index: number,
  providerLabel: (id: string) => string = (id) => id,
  usedModel?: string | null,
): string | null {
  const def = steps[index];
  if (!def || def.kind !== "agent") return null;
  const provider = def.provider ? providerLabel(def.provider) : "default";
  const mode = index === 0 ? "new" : agentMode(def.agent);
  const text = mode === "continue" ? `continue: ${steps[continueTargetIndex(steps, index)]?.slug || "?"}` : MODE_TEXT[mode];
  const model = def.model || usedModel;
  return ["Agent", provider, model, text].filter(Boolean).join(" · ");
}

/** How many steps a continue chain ending at `index` spans (1 for a step that does not continue), like the bridge's StepAgents.ChainLength. */
export function chainLength(steps: WorkflowStepDef[], index: number): number {
  let length = 1;
  for (let i = continueSourceIndex(steps, index); i >= 0; i = continueSourceIndex(steps, i)) length++;
  return length;
}

export interface SessionBadge {
  warn: boolean;
  text: string;
}

/** The "Continuing an N-step session" badge of a continue step, or null; the bridge's chain length and warning win over the definition walk. */
export function sessionBadge(steps: WorkflowStepDef[], index: number, record?: StepRecord): SessionBadge | null {
  if (continueSourceIndex(steps, index) < 0) return null;
  const n = record?.chainLength ?? chainLength(steps, index);
  const warn = record?.chainWarning ?? n > CHAIN_WARN_STEPS;
  return { warn, text: `Continuing ${n === 8 || n === 11 || n === 18 ? "an" : "a"} ${n}-step session` };
}

/** The teal chip of a step that resumed an earlier step's session: from the record when it ran, else from the definition. */
export function resumesChip(steps: WorkflowStepDef[], index: number, record?: StepRecord): string | null {
  const fromRecord = record?.resumedFrom ? steps.findIndex((s) => s.id === record.resumedFrom) : -1;
  const source = fromRecord >= 0 ? fromRecord : continueSourceIndex(steps, index);
  return source < 0 ? null : `Resumes step ${source + 1}'s agent session`;
}

/** "Open agent" needs a finished agent step with a recorded session. */
export function canOpenAgent(def: WorkflowStepDef | undefined, step: StepRecord): boolean {
  return def?.kind === "agent" && step.status === "done" && !!step.sessionId;
}

/** Run states that are over (restartable and deletable) versus live. */
export function isFinished(state: RunState): boolean {
  return state === "done" || state === "stopped";
}

/** Shared confirm wording so the list and the detail header say the same thing. */
export const CONFIRM_MESSAGES = {
  deleteRun: (id: string) => `Delete run ${id}? Its worktree and result are removed.`,
  restart: "Restarting wipes the previous result (worktree, outputs, messages and attempts) and starts again from step 1.",
};

export type PanelLayout = "narrow" | "normal" | "side" | "full";

/** Layout class for a container width; 0 (unmeasured) reads as normal. */
export function layoutForWidth(width: number): PanelLayout {
  if (width <= 0) return "normal";
  if (width <= 320) return "narrow";
  if (width >= 1100) return "full";
  if (width >= 640) return "side";
  return "normal";
}

/** A step's prompt as the agent got it: the run's overrides applied and its own answers filled in for `{{name}}`, like the bridge's ResolvePrompt. */
export function resolvedPrompt(workflow: WorkflowDef, step: WorkflowStepDef, run: Pick<Run, "inputs" | "promptOverrides">): string {
  let prompt = run.promptOverrides?.[step.id] ?? step.prompt;
  for (const [name, value] of Object.entries(run.inputs ?? {})) {
    const ownedByOther = workflow.steps.some((s) => s.id !== step.id && s.input?.name === name);
    if (!ownedByOther) prompt = prompt.split(`{{${name}}}`).join(value);
  }
  return prompt;
}

/** The result a review step is handed: the agent step it came from and its text. */
export interface HandoverResult {
  slug: string;
  text: string;
}

/** Whether the run waits on you to answer an answer step's questions. */
export function waitsForAnswers(run: Run, workflow: WorkflowDef | undefined): boolean {
  return run.state === "needs_you" && workflow?.steps.find((s) => s.id === run.currentStepId)?.kind === "answer";
}

/** First non-empty line of a step's output, the one-line summary a finished card shows. */
export function summaryLine(output: string): string {
  return output.split("\n").map((l) => l.trim()).find((l) => l && !l.startsWith("---")) ?? "";
}

/** What a review or answer step shows: the nearest earlier finished agent step's result; null for any other step. */
export function handoverFor(run: Run, workflow: WorkflowDef, index: number): HandoverResult | null {
  if (!waitsForUser(workflow.steps.find((s) => s.id === run.steps[index]?.stepId)?.kind)) return null;
  for (let i = index - 1; i >= 0; i--) {
    const record = run.steps[i];
    const def = workflow.steps.find((s) => s.id === record.stepId);
    if (record.status === "skipped" || def?.kind !== "agent") continue;
    const text = record.result?.trim() || (record.status === "done" ? summaryLine(record.output) : "");
    return text ? { slug: def.slug, text } : null;
  }
  return null;
}
