import { useState } from "react";
import type { Run, StepRecord, WorkflowDef } from "./types";
import { ANSWER_MAX, draftKey, REVIEW_NOTE_MAX, sendBackNote } from "./runControls";
import { useAnswerDraft, workflowStore, type AnswerDraft, type WorkflowActions } from "./workflowStore";

/** The waiting answer step's form: one box per question, option chips that fill it, an extra note, Send answers and Send back. */
export function AnswerForm({ run, workflow, step, actions }: { run: Run; workflow: WorkflowDef; step: StepRecord; actions: WorkflowActions }) {
  const key = draftKey(run.id, step.stepId);
  const questions = step.questions ?? [];
  const draft = useAnswerDraft(key) ?? { answers: questions.map(() => ""), note: "" };
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const slug = workflow.steps.find((s) => s.id === step.stepId)?.slug ?? step.stepId;
  const update = (next: Partial<AnswerDraft>) => workflowStore.setDraft(key, { ...draft, ...next });
  const setAnswer = (i: number, text: string) => update({ answers: questions.map((_, j) => (j === i ? text : (draft.answers[j] ?? ""))) });
  const finish = async (send: () => Promise<string | null>) => {
    setSending(true);
    const failed = await send();
    setSending(false);
    setError(failed);
    if (!failed) workflowStore.setDraft(key, null);
  };
  const submit = () => {
    const note = draft.note.trim();
    void finish(() => actions.answer(run.id, questions.map((_, i) => draft.answers[i] ?? ""), note || undefined));
  };
  const sendBack = () => {
    const note = sendBackNote(step, draft);
    void finish(() => actions.review(run.id, "sendBack", note || undefined));
  };
  return (
    <form
      className="answer-form"
      data-testid={`answer-form-${slug}`}
      aria-label={`Answer the questions: ${slug}`}
      onSubmit={(e) => {
        e.preventDefault();
        submit();
      }}
      onKeyDown={(e) => {
        if (e.key === "Enter" && (e.metaKey || e.ctrlKey)) {
          e.preventDefault();
          submit();
        }
      }}
    >
      <p className="answer-form-title">{questions.length === 1 ? "The agent asks you 1 question" : `The agent asks you ${questions.length} questions`}</p>
      <ol className="answer-list">
        {questions.map((question, i) => (
          <li key={i} className="answer-item">
            <label className="answer-label" htmlFor={`answer-${key}-${i}`}>
              {question.text}
            </label>
            {question.options && question.options.length > 0 && (
              <span className="answer-options" role="group" aria-label={`Suggested answers ${i + 1}`}>
                {question.options.map((option) => (
                  <button
                    key={option}
                    type="button"
                    className="answer-option"
                    aria-pressed={draft.answers[i] === option}
                    data-testid={`answer-option-${i}`}
                    onClick={() => setAnswer(i, option)}
                  >
                    {option}
                  </button>
                ))}
              </span>
            )}
            <textarea
              id={`answer-${key}-${i}`}
              className="answer-input"
              data-testid={`answer-input-${i}`}
              rows={2}
              maxLength={ANSWER_MAX}
              placeholder="Your answer (leave empty to let the agent decide)"
              value={draft.answers[i] ?? ""}
              onChange={(e) => setAnswer(i, e.target.value)}
            />
          </li>
        ))}
      </ol>
      <label className="answer-label answer-note">
        <span>Anything else</span>
        <textarea
          className="answer-input"
          data-testid="answer-note"
          rows={2}
          maxLength={REVIEW_NOTE_MAX}
          placeholder="Optional: more context for the next step"
          value={draft.note}
          onChange={(e) => update({ note: e.target.value })}
        />
      </label>
      {error && (
        <p className="answer-error" role="alert" data-testid="answer-error">
          {error}
        </p>
      )}
      <div className="answer-actions">
        <button type="submit" className="wf-btn wf-btn-primary" data-testid="send-answers" disabled={sending}>
          Send answers
        </button>
        <button type="button" className="wf-btn" data-testid="answers-send-back" disabled={sending} onClick={sendBack}>
          Send back
        </button>
        <span className="step-note-hint">The next agent step gets every question with your answer. ⌘/Ctrl+Enter sends.</span>
      </div>
    </form>
  );
}

/** A finished answer step's questions and answers, read-only. */
export function AnsweredList({ step, slug }: { step: StepRecord; slug: string }) {
  const questions = step.questions ?? [];
  if (!step.answers || questions.length === 0) return null;
  return (
    <ol className="answer-list answer-list-done" data-testid={`answered-${slug}`}>
      {questions.map((question, i) => (
        <li key={i} className="answer-item">
          <span className="answer-label">{question.text}</span>
          <span className="answer-given">{step.answers?.[i] ?? ""}</span>
        </li>
      ))}
    </ol>
  );
}
