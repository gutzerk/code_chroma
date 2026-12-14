import { afterEach, describe, expect, it } from "vitest";
import { cleanup, render, screen } from "@testing-library/react";
import { CollapsedStrip } from "./CollapsedStrip";
import type { Run, WorkflowDef } from "../../workflows/types";
import { workflowStore } from "../../workflows/workflowStore";

const workflow: WorkflowDef = {
  id: "w",
  name: "Plan",
  steps: [
    { id: "s1", slug: "plan", kind: "agent", prompt: "Plan it" },
    { id: "s2", slug: "ask", kind: "answer", prompt: "" },
  ],
};

const run = (currentStepId: string): Run => ({
  id: "r1", workflowId: "w", state: "needs_you", currentStepId, stopAfter: null,
  attempt: 1, attempts: [{ n: 1, branch: null }], breakpoints: [], steps: [],
});

function renderStrip(runs: Run[]) {
  render(<CollapsedStrip agents={[]} runs={runs} disabled={false} onOpenTab={() => {}} onRunAgent={() => {}} />);
}

describe("CollapsedStrip", () => {
  afterEach(() => {
    cleanup();
    workflowStore.setWorkflows([]);
  });

  it("says a run waits for your answers on an answer step", () => {
    workflowStore.setWorkflows([workflow]);

    renderStrip([run("s2")]);

    expect(screen.getByLabelText(/Open workflows/).getAttribute("aria-label")).toContain("Waiting for your answers");
  });

  it("keeps the plain label when the run waits on another step", () => {
    workflowStore.setWorkflows([workflow]);

    renderStrip([run("s1")]);

    expect(screen.getByLabelText(/Open workflows/).getAttribute("aria-label")).not.toContain("answers");
  });
});
