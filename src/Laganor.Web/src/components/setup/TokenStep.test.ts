import { fireEvent, render } from '@testing-library/svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { WizardState } from '../../lib/wizard.svelte';
import TokenStep from './TokenStep.svelte';

const post = vi.hoisted(() => vi.fn());

vi.mock('../../lib/app.svelte', () => ({ api: { post } }));

const token = `lgs_${'a'.repeat(43)}`;

function wizard(): WizardState {
  return { token: '', tokenState: 'pending', progress: null, status: null, stepState: () => 'open' } as unknown as WizardState;
}

function field(): HTMLInputElement {
  const { container } = render(TokenStep, { wizard: wizard() });
  const input = container.querySelector<HTMLInputElement>('#w-tok');
  if (input === null) {
    throw new Error('The token field is missing.');
  }

  return input;
}

describe('TokenStep', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    post.mockReset();
    post.mockResolvedValue({ data: null });
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('asks the server once when a token is typed character by character', async () => {
    const input = field();

    for (let length = 38; length <= token.length; length++) {
      await fireEvent.input(input, { target: { value: token.slice(0, length) } });
      await vi.advanceTimersByTimeAsync(100);
    }

    expect(post).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1000);

    expect(post).toHaveBeenCalledTimes(1);
    expect(post).toHaveBeenCalledWith('/setup/token-check', { token });
  });

  it('does not ask the server for text that cannot be a token', async () => {
    await fireEvent.input(field(), { target: { value: 'not a token' } });
    await vi.advanceTimersByTimeAsync(2000);

    expect(post).not.toHaveBeenCalled();
  });
});
