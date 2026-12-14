import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { AgentClientProvider } from "../agents/AgentClientContext";
import { MockAgentClient } from "../agents/mockAgentClient";
import { agentStore } from "../agents/agentStore";
import { StepRail } from "./StepRail";
import type { Run, StepRecord, StepStatus, WorkflowDef, WorkflowStepDef } from "./types";
import type { WorkflowActions } from "./workflowStore";

const workflow: WorkflowDef = {
  id: "w",
  name: "Ship",
  steps: [
    { id: "s1", slug: "plan", kind: "agent", prompt: "Plan it", skill: "planner" },
    { id: "s2", slug: "implement", kind: "agent", prompt: "Build it" },
    { id: "s3", slug: "review", kind: "review", prompt: "Look it over" },
  ],
};

function step(stepId: string, status: StepStatus, extra: Partial<StepRecord> = {}): StepRecord {
  return {
    stepId, attempt: 1, status, output: "", diffStat: null, checkpointRef: null, sessionId: null,
    ...extra,
  };
}

function makeRun(steps: StepRecord[], overrides: Partial<Run> = {}): Run {
  return {
    id: "r1", workflowId: "w", state: "running", currentStepId: "s2", stopAfter: null,
    attempt: 1, attempts: [{ n: 1, branch: null }], breakpoints: [], steps, ...overrides,
  };
}

function fakeActions() {
  return {
    stop: vi.fn(), keepRunning: vi.fn(), resume: vi.fn(), resumeFrom: vi.fn(),
    review: vi.fn(), skip: vi.fn(), setBreakpoint: vi.fn(),
  };
}

function renderRail(run: Run, props: Partial<Parameters<typeof StepRail>[0]> = {}, agentClient?: MockAgentClient) {
  const actions = fakeActions();
  const rail = (
    <StepRail
      run={run}
      workflow={workflow}
      actions={actions as unknown as WorkflowActions}
      expandedStepId={null}
      onToggle={() => {}}
      {...props}
    />
  );
  render(agentClient ? <AgentClientProvider client={agentClient}>{rail}</AgentClientProvider> : rail);
  return actions;
}

const threeSteps = () => [step("s1", "done"), step("s2", "running"), step("s3", "pending")];

describe("StepRail", () => {
  afterEach(cleanup);

  it("shows the previous agent's result on a review step that waits for you", () => {
    const run = makeRun([
      step("s1", "done", { output: "⏺ Read(a)\nplanned it", result: "Plan: do A then B" }),
      step("s2", "done", { output: "⏺ Edit(b)\n✓ done", result: "Built B" }),
      step("s3", "needs_you"),
    ]);

    renderRail(run);

    expect(screen.getByTestId("handover-review")).toHaveTextContent("Result from implement");
    expect(screen.getByTestId("handover-review")).toHaveTextContent("Built B");
  });

  it("renders one row per step with its slug, status text and current marker", () => {
    renderRail(makeRun(threeSteps()));

    expect(screen.getAllByTestId(/^step-row-/)).toHaveLength(3);
    expect(screen.getByTestId("step-row-implement")).toHaveAttribute("data-current", "true");
    expect(screen.getByTestId("step-row-plan")).not.toHaveAttribute("data-current");
    expect(screen.getByLabelText("implement, Running")).toBeInTheDocument();
  });

  it("falls back to the step id when the workflow has no matching step", () => {
    renderRail(makeRun([step("ghost", "pending")]));

    expect(screen.getByTestId("step-row-ghost")).toBeInTheDocument();
  });

  it("offers a breakpoint toggle only on pending steps and reports it pressed", () => {
    renderRail(makeRun(threeSteps(), { breakpoints: ["s3"] }));

    expect(screen.queryByTestId("breakpoint-plan")).toBeNull();
    expect(screen.getByTestId("breakpoint-review")).toHaveAttribute("aria-pressed", "true");
  });

  it("toggles the breakpoint through the actions", () => {
    const actions = renderRail(makeRun(threeSteps()));

    fireEvent.click(screen.getByTestId("breakpoint-review"));

    expect(actions.setBreakpoint).toHaveBeenCalledWith("r1", "s3", true);
  });

  it("calls onToggle with the step id when a row head is clicked", () => {
    const onToggle = vi.fn();
    renderRail(makeRun(threeSteps()), { onToggle });

    fireEvent.click(screen.getByLabelText("plan, Done"));

    expect(onToggle).toHaveBeenCalledWith("s1");
  });

  it("shows the skill, prompt and actions for the expanded row", () => {
    renderRail(makeRun(threeSteps()), { expandedStepId: "s2" });

    expect(screen.getByText("Build it")).toBeInTheDocument();
    expect(screen.getByTestId("action-stopAfter-implement")).toBeInTheDocument();
  });

  it("shows the skill line when the step names one", () => {
    renderRail(makeRun(threeSteps()), { expandedStepId: "s1" });

    expect(screen.getByText("Skill: planner")).toBeInTheDocument();
    expect(screen.getByText("No actions right now.")).toBeInTheDocument();
  });

  it("stops after the step when its stop action is clicked", () => {
    const actions = renderRail(makeRun(threeSteps()), { expandedStepId: "s2" });

    fireEvent.click(screen.getByTestId("action-stopAfter-implement"));

    expect(actions.stop).toHaveBeenCalledWith("r1", "afterStep");
  });

  it("sends a review step back with the trimmed note", () => {
    const run = makeRun([step("s1", "done"), step("s2", "done"), step("s3", "needs_you")]);
    const actions = renderRail(run, { expandedStepId: "s3" });

    fireEvent.change(screen.getByTestId("step-note-review"), { target: { value: "  fix it  " } });
    fireEvent.click(screen.getByTestId("action-sendBack-review"));

    expect(actions.review).toHaveBeenCalledWith("r1", "sendBack", "fix it");
  });

  it("sends back without a note when the field is blank", () => {
    const run = makeRun([step("s3", "needs_you")]);
    const actions = renderRail(run, { expandedStepId: "s3" });

    fireEvent.click(screen.getByTestId("action-sendBack-review"));

    expect(actions.review).toHaveBeenCalledWith("r1", "sendBack", undefined);
  });

  it("approves with the trimmed note and relabels the button once a note is typed", () => {
    const run = makeRun([step("s1", "done"), step("s2", "done"), step("s3", "needs_you")]);
    const actions = renderRail(run, { expandedStepId: "s3" });

    fireEvent.change(screen.getByTestId("step-note-review"), { target: { value: "  keep the old API  " } });
    const button = screen.getByTestId("action-approve-review");
    fireEvent.click(button);

    expect(button).toHaveTextContent("Approve with note");
    expect(actions.review).toHaveBeenCalledWith("r1", "approve", "keep the old API");
  });

  it("approves without a note when the field is blank", () => {
    const actions = renderRail(makeRun([step("s3", "needs_you")]), { expandedStepId: "s3" });

    fireEvent.click(screen.getByTestId("action-approve-review"));

    expect(screen.getByTestId("action-approve-review")).toHaveTextContent(/^Approve$/);
    expect(actions.review).toHaveBeenCalledWith("r1", "approve", undefined);
  });

  it("names the step a parked agent's answer goes to", () => {
    const run = makeRun([step("s1", "needs_you", { report: { status: "question", note: "which db?" } }), step("s2", "pending"), step("s3", "pending")], { currentStepId: "s1" });

    renderRail(run, { expandedStepId: "s1" });

    expect(screen.getByTestId("note-hint-plan")).toHaveTextContent("On Approve it goes to step 2 · implement");
  });

  it("says a note on the last gate is only stored", () => {
    renderRail(makeRun([step("s3", "needs_you")]), { expandedStepId: "s3" });

    expect(screen.getByTestId("note-hint-review")).toHaveTextContent("only stored");
  });

  it("shows the note the user approved a gate with", () => {
    renderRail(makeRun([step("s1", "done"), step("s2", "done"), step("s3", "done", { reviewNote: "keep the old API" })]));

    expect(screen.getByTestId("review-note-review")).toHaveTextContent("Your note: keep the old API");
  });

  it("shows what a blocked agent reported on its parked step", () => {
    renderRail(makeRun([step("s3", "needs_you", { report: { status: "blocked", note: "need the API key" } })]));

    expect(screen.getByText("Agent is blocked: need the API key")).toBeTruthy();
  });

  it("marks later steps as will-rerun while a redo card is open", () => {
    renderRail(makeRun(threeSteps()), { rerunFrom: "s2" });

    expect(screen.queryByTestId("will-rerun-plan")).toBeNull();
    expect(screen.getByTestId("will-rerun-implement")).toBeInTheDocument();
    expect(screen.getByTestId("will-redraw-implement")).toBeInTheDocument();
    expect(screen.getByTestId("will-rerun-review")).toBeInTheDocument();
    expect(screen.queryByTestId("will-redraw-review")).toBeNull();
  });

  it("shows the step prompt with the run's own answer filled in", () => {
    const wf: WorkflowDef = { id: "w", name: "Ship", steps: [{ id: "s1", slug: "plan", kind: "agent", prompt: "add 1 + {{i}}", input: { name: "i", label: "Number" } }] };
    const run = makeRun([step("s1", "needs_you")], { inputs: { i: "2" } });

    renderRail(run, { workflow: wf, expandedStepId: "s1" });

    expect(screen.getByText("add 1 + 2")).toBeInTheDocument();
  });

  it("shows no kept tag when the bridge sends a null fromAttempt", () => {
    const steps = [step("s1", "done", { fromAttempt: null })];
    renderRail(makeRun(steps));

    expect(screen.queryByTestId("kept-plan")).toBeNull();
  });

  it("tags a step kept from an earlier attempt and shows its diff stat", () => {
    const steps = [step("s1", "done", { fromAttempt: 1, diffStat: "+3 -1" })];
    renderRail(makeRun(steps));

    expect(screen.getByTestId("kept-plan")).toHaveTextContent("from attempt 1");
    expect(screen.getByText("+3 -1")).toBeInTheDocument();
  });

  it("is read-only for an earlier attempt: no breakpoints, no actions, no current marker", () => {
    renderRail(makeRun(threeSteps()), { readOnly: true, expandedStepId: "s2" });

    expect(screen.queryByTestId("breakpoint-review")).toBeNull();
    expect(screen.queryByTestId("action-stopAfter-implement")).toBeNull();
    expect(screen.getByTestId("step-row-implement")).not.toHaveAttribute("data-current");
  });
});

const agentStep = (id: string, slug: string, extra: Partial<WorkflowStepDef> = {}): WorkflowStepDef => ({
  id, slug, kind: "agent", prompt: "", ...extra,
});

/** Five agent steps, each continuing the one before it from step 2 on. */
const chain: WorkflowDef = {
  id: "w",
  name: "Chain",
  steps: [
    agentStep("c1", "one", { provider: "anthropic" }),
    agentStep("c2", "two", { agent: "continue" }),
    agentStep("c3", "three", { agent: "continue:c2" }),
    agentStep("c4", "four", { agent: "continue" }),
    agentStep("c5", "five", { agent: "new" }),
  ],
};

const chainRun = (extra: Partial<StepRecord> = {}) =>
  makeRun(chain.steps.map((s) => step(s.id, "done", s.id === "c3" ? extra : {})), { workflowId: "w", state: "done" });

describe("StepRail agent sessions", () => {
  afterEach(cleanup);

  it.each([
    ["plan", "Agent · default · new"],
    ["review", null],
  ])("labels the %s step's mode", (slug, expected) => {
    renderRail(makeRun(threeSteps()));

    const mode = screen.queryByTestId(`mode-${slug}`);

    expect(mode?.textContent ?? null).toBe(expected);
  });

  it.each([
    ["one", "Agent · anthropic · new"],
    ["two", "Agent · default · continue: one"],
    ["three", "Agent · default · continue: two"],
    ["five", "Agent · default · new"],
  ])("labels %s with its provider and mode", (slug, expected) => {
    renderRail(chainRun(), { workflow: chain });

    expect(screen.getByTestId(`mode-${slug}`)).toHaveTextContent(expected);
  });

  it("badges continue steps with the chain length and none on the others", () => {
    renderRail(chainRun(), { workflow: chain });

    expect(screen.queryByTestId("session-badge-one")).toBeNull();
    expect(screen.getByTestId("session-badge-two")).toHaveTextContent("Continuing a 2-step session");
    expect(screen.getByTestId("session-badge-three")).toHaveAttribute("data-warn", "false");
    expect(screen.getByTestId("session-badge-four")).toHaveTextContent("Continuing a 4-step session");
    expect(screen.getByTestId("session-badge-four")).toHaveAttribute("data-warn", "true");
    expect(screen.queryByTestId("session-badge-five")).toBeNull();
  });

  it.each([
    [{ chainWarning: true }, "true"],
    [{ chainWarning: false, chainLength: 4 }, "false"],
    [{ chainLength: 4 }, "true"],
  ])("takes the badge colour from the bridge's verdict on the record %j", (extra, warn) => {
    renderRail(chainRun(extra), { workflow: chain });

    expect(screen.getByTestId("session-badge-three")).toHaveAttribute("data-warn", warn);
  });

  it("chips a continue step with the step whose session it resumes", () => {
    renderRail(chainRun(), { workflow: chain });

    expect(screen.getByTestId("resumes-three")).toHaveTextContent("Resumes step 2's agent session");
    expect(screen.queryByTestId("resumes-one")).toBeNull();
  });

  it("prefers the record's resumedFrom for the chip", () => {
    renderRail(chainRun({ resumedFrom: "c1" }), { workflow: chain });

    expect(screen.getByTestId("resumes-three")).toHaveTextContent("Resumes step 1's agent session");
  });

  it("hides Open agent on a finished step without a session", () => {
    renderRail(makeRun(threeSteps()), { expandedStepId: "s1" }, new MockAgentClient());

    expect(screen.queryByTestId("open-agent-plan")).toBeNull();
  });

  it("hides Open agent on a running step even with a session", () => {
    const run = makeRun([step("s1", "done"), step("s2", "running", { sessionId: "sess-2" })]);
    renderRail(run, { expandedStepId: "s2" }, new MockAgentClient());

    expect(screen.queryByTestId("open-agent-implement")).toBeNull();
  });

  it("opens a finished step's session forked in the run worktree", async () => {
    agentStore.reset();
    const client = new MockAgentClient();
    const spy = vi.spyOn(client, "openStepSession");
    const run = makeRun([step("s1", "done", { sessionId: "sess-1" })]);
    renderRail(run, { expandedStepId: "s1" }, client);

    fireEvent.click(screen.getByTestId("open-agent-plan"));

    await waitFor(() => expect(spy).toHaveBeenCalledWith("plan r1", "r1", "sess-1"));
    await waitFor(() => expect(agentStore.getAgents().some((a) => a.fork_session === "sess-1")).toBe(true));
  });

  it("an answer step waiting on you offers no bare approve and points to the form; a finished one lists the answers", () => {
    const answerFlow: WorkflowDef = { ...workflow, steps: [workflow.steps[0], { id: "s2", slug: "ask", kind: "answer", prompt: "" }] };
    const questions = [{ text: "Which db?" }];
    const run = makeRun([step("s1", "done"), step("s2", "needs_you", { questions })], { state: "needs_you", currentStepId: "s2" });
    render(<StepRail run={run} workflow={answerFlow} actions={fakeActions() as unknown as WorkflowActions} expandedStepId="s2" onToggle={() => {}} />);
    const done = makeRun([step("s1", "done"), step("s2", "done", { questions, answers: ["pg"] })], { state: "done", currentStepId: null });

    const waiting = { approve: screen.queryByTestId("action-approve-ask"), hint: screen.getByTestId("answer-above-ask"), note: screen.queryByTestId("step-note-ask") };
    cleanup();
    render(<StepRail run={done} workflow={answerFlow} actions={fakeActions() as unknown as WorkflowActions} expandedStepId="s2" onToggle={() => {}} />);

    expect(waiting.approve).toBeNull();
    expect(waiting.note).toBeNull();
    expect(waiting.hint).toBeTruthy();
    expect(screen.getByTestId("answered-ask")).toHaveTextContent("Which db?pg");
  });
});
