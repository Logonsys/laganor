<script lang="ts">
  import { connection } from '../lib/app.svelte';
  import { t } from '../lib/i18n.svelte';
  import type { Role } from '../lib/api/types';
  import Clock from './Clock.svelte';
  import Preferences from './Preferences.svelte';

  interface Props {
    hostName: string | null;
    role: Role;
    vault: string | null;
  }

  let { hostName, role, vault }: Props = $props();
</script>

<footer class="sbar mono">
  <span role="status" class={connection.connected ? 'ok' : 'lost'}>{connection.connected ? t('status.connected') : t('status.disconnected')}</span>
  {#if hostName !== null}<span>{hostName}</span>{/if}
  <span>{t('status.role', { role: t(`role.${role}`) })}</span>
  {#if vault !== null}<span>{t('status.vault', { protector: vault })}</span>{/if}
  <span class="grow"></span>
  <Clock />
  <Preferences />
</footer>
