export type ActionState = 'running' | 'done' | 'failed';

export interface ActionOutcome {
  state: ActionState;
  title: string;
  text?: string;
  fix?: string | null;
  code?: string | null;
  time?: Date;
}

export function running(title: string, text?: string): ActionOutcome {
  return { state: 'running', title, text };
}

export function done(title: string, text?: string): ActionOutcome {
  return { state: 'done', title, text, time: new Date() };
}

export function failed(title: string, text?: string, fix?: string | null, code?: string | null): ActionOutcome {
  return { state: 'failed', title, text, fix, code, time: new Date() };
}

export type OutcomeOf = () => ActionOutcome;

type Text = () => string;

export function runningOf(title: Text, text?: Text): OutcomeOf {
  return () => running(title(), text?.());
}

export function doneOf(title: Text, text?: Text): OutcomeOf {
  const time = new Date();
  return () => ({ state: 'done', title: title(), text: text?.(), time });
}

export function failedOf(title: Text, text?: Text, fix?: Text | null, code?: string | null): OutcomeOf {
  const time = new Date();
  return () => ({ state: 'failed', title: title(), text: text?.(), fix: fix?.() ?? null, code: code ?? null, time });
}
