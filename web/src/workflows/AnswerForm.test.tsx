import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { AnswerForm } from "./AnswerForm";
import { draftKey, sendBackNote } from "./runControls";
import type { Run, StepRecord, WorkflowDef } from "./types";
import { workflowStore, type WorkflowActions } from "./workflowStore";

const workflow: WorkflowDef = {
  id: "w",
  name: "Plan",
  steps: [
    { id: "s1", slug: "plan", kind: "agent", prompt: "Plan it" },
    { id: "s2", slug: "ask", kind: "answer", prompt: "" },
    { id: "s3", slug: "build", kind: "agent", prompt: "Build it" },
  ],
};

const asking: StepRecord = {
  stepId: "s2", attempt: 1, status: "needs_you", output: "", diffStat: null, checkpointRef: null, sessionId: null,
  questions: [{ text: "Which database?", options: ["postgres", "sqlite"] }, { text: "Keep the old API?" }],
};

const run: Run = {
  id: "r1", workflowId: "w", state: "needs_you", currentStepId: "s2", stopAfter: null,
  attempt: 1, attempts: [{ n: 1, branch: null }], breakpoints: [], steps: [asking],
};

function renderForm(answer = vi.fn().mockResolvedValue(null), review = vi.fn().mockResolvedValue(null)) {
  const actions = { answer, review } as unknown as WorkflowActions;
  const view = render(<AnswerForm run={run} workflow={workflow} step={asking} actions={actions} />);
  return { answer, review, view };
}

describe("AnswerForm", () => {
  afterEach(() => {
    cleanup();
    workflowStore.setDraft(draftKey("r1", "s2"), null);
  });

  it("shows every question with its own box and the suggested answers", () => {
    renderForm();

    expect(screen.getByLabelText("Which database?")).toBeTruthy();
    expect(screen.getByLabelText("Keep the old API?")).toBeTruthy();
    expect(screen.getAllByTestId("answer-option-0").map((b) => b.textContent)).toEqual(["postgres", "sqlite"]);
  });

  it("an option chip fills its box and Send answers sends one answer per question with the note", async () => {
    const { answer } = renderForm();
    fireEvent.click(screen.getAllByTestId("answer-option-0")[0]);
    fireEvent.change(screen.getByTestId("answer-note"), { target: { value: " be quick " } });

    fireEvent.click(screen.getByTestId("send-answers"));

    await waitFor(() => expect(answer).toHaveBeenCalledWith("r1", ["postgres", ""], "be quick"));
    expect(workflowStore.getDrafts()[draftKey("r1", "s2")]).toBeUndefined();
  });

  it("Cmd/Ctrl+Enter sends the answers", async () => {
    const { answer } = renderForm();
    fireEvent.change(screen.getByTestId("answer-input-1"), { target: { value: "yes" } });

    fireEvent.keyDown(screen.getByTestId("answer-input-1"), { key: "Enter", metaKey: true });

    await waitFor(() => expect(answer).toHaveBeenCalledWith("r1", ["", "yes"], undefined));
  });

  it("keeps the typed answers across a re-mount", () => {
    renderForm().view.unmount();
    renderForm();
    fireEvent.change(screen.getByTestId("answer-input-1"), { target: { value: "keep it" } });
    cleanup();

    renderForm();

    expect((screen.getByTestId("answer-input-1") as HTMLTextAreaElement).value).toBe("keep it");
  });

  it("a failed send shows the error and keeps the draft", async () => {
    renderForm(vi.fn().mockResolvedValue("the run is not waiting for answers"));
    fireEvent.change(screen.getByTestId("answer-input-0"), { target: { value: "pg" } });

    fireEvent.click(screen.getByTestId("send-answers"));

    expect((await screen.findByTestId("answer-error")).textContent).toBe("the run is not waiting for answers");
    expect(workflowStore.getDrafts()[draftKey("r1", "s2")]?.answers[0]).toBe("pg");
  });

  it("Send back carries the typed answers under their questions", async () => {
    const { review } = renderForm();
    fireEvent.change(screen.getByTestId("answer-input-0"), { target: { value: "pg" } });

    fireEvent.click(screen.getByTestId("answers-send-back"));

    await waitFor(() => expect(review).toHaveBeenCalledWith("r1", "sendBack", "Which database?\npg"));
  });

  it("sendBackNote skips empty answers and ends with the note", () => {
    const note = sendBackNote(asking, { answers: ["", "no"], note: " rethink " });

    expect(note).toBe("Keep the old API?\nno\n\nrethink");
  });
});
