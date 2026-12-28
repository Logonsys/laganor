<script lang="ts">
  import { onDestroy } from 'svelte';
  import { api } from '../../lib/app.svelte';
  import type { PasswordCheck } from '../../lib/api/types';
  import { i18n, t } from '../../lib/i18n.svelte';
  import { issueFor, passwordLength, type FieldIssue } from '../../lib/setup';

  interface Props {
    prefix: string;
    label: string;
    userName: string;
    minimum: number;
    password: string;
    again: string;
    issues: FieldIssue[];
    passwordField: string;
    disabled: boolean;
    leaked?: boolean;
  }

  let { prefix, label, userName, minimum, password = $bindable(), again = $bindable(), issues, passwordField, disabled, leaked = $bindable(false) }: Props = $props();

  let check = $state<PasswordCheck | null>(null);
  let checking = $state(false);
  let timer: ReturnType<typeof setTimeout> | null = null;
  let sequence = 0;

  const length = $derived(passwordLength(password));
  const hint = $derived.by(() => {
    const parts = [i18n.plural('wizard.admin.length', length), t('wizard.admin.minimum', { count: minimum })];
    if (length >= minimum) {
      parts.push(checking ? t('wizard.admin.checking') : check === null ? '' : check.compromised ? t('wizard.admin.leaked') : t('wizard.admin.notLeaked'));
    }
    return parts.filter((part) => part !== '').join(' ');
  });

  $effect(() => {
    leaked = check?.compromised === true;
  });

  function changed(): void {
    check = null;
    if (timer !== null) {
      clearTimeout(timer);
    }
    if (passwordLength(password) < minimum) {
      checking = false;
      return;
    }
    checking = true;
    timer = setTimeout(() => void run(), 400);
  }

  async function run(): Promise<void> {
    const current = ++sequence;
    const candidate = password;
    try {
      const result = (await api.post<PasswordCheck>('/users/password-check', { userName, password: candidate })).data;
      if (current === sequence && candidate === password) {
        check = result;
      }
    } catch {
      if (current === sequence) {
        check = null;
      }
    } finally {
      if (current === sequence) {
        checking = false;
      }
    }
  }

  onDestroy(() => {
    if (timer !== null) {
      clearTimeout(timer);
    }
  });
</script>

<label for="{prefix}-pw">{label}</label>
<div class="stack">
  <input id="{prefix}-pw" type="password" class="narrow" autocomplete="new-password" bind:value={password} oninput={changed} {disabled} aria-invalid={issueFor(issues, passwordField) !== null} aria-describedby="{prefix}-pw-hint" />
  <span class={['hint', { 'tx-warn': check?.compromised === true }]} id="{prefix}-pw-hint">{hint}</span>
  {#if issueFor(issues, passwordField) !== null}<span class="error-line">{issueFor(issues, passwordField)}</span>{/if}
</div>
<label for="{prefix}-pw2">{t('users.password.again')}</label>
<div class="stack">
  <input id="{prefix}-pw2" type="password" class="narrow" autocomplete="new-password" bind:value={again} {disabled} aria-invalid={issueFor(issues, 'again') !== null} />
  {#if issueFor(issues, 'again') !== null}<span class="error-line">{issueFor(issues, 'again')}</span>{/if}
</div>
