import type { Engine, Key, NotificationChannel, Overview, SecretSource, Source, StorageTarget } from './api/types';
import { channelsTone } from './notifications';
import { hrefFor } from './router.svelte';
import { isSignal, keyTone, sourceTone, targetTone, type Tone } from './tone';

export type IconName = 'host' | 'group' | 'db' | 'store' | 'key' | 'item';

export const icons: Record<IconName, string> = {
  host: 'M1.5 2.5h9v3h-9zM1.5 6.5h9v3h-9zM3 4h1M3 8h1',
  group: 'M1.5 3h3l1 1.5h5v5h-9z',
  db: 'M2 3.2c0-.9 1.8-1.7 4-1.7s4 .8 4 1.7-1.8 1.7-4 1.7-4-.8-4-1.7zM2 3.2v5.6c0 .9 1.8 1.7 4 1.7s4-.8 4-1.7V3.2',
  store: 'M1.5 4L6 1.8 10.5 4 6 6.2zM1.5 6.5L6 8.7l4.5-2.2M1.5 8.6L6 10.8l4.5-2.2',
  key: 'M7.8 6.2a2.3 2.3 0 1 0-2-3L1.8 7.6v2.2H4V8.4h1.4V7h1.2',
  item: 'M2.5 1.5h7v9h-7zM4.5 4h3M4.5 6h3M4.5 8h2'
};

export interface TreeNode {
  id: string;
  label: string;
  icon: IconName;
  tone: Tone;
  meta: string;
  metaTone: Tone;
  href: string | null;
  group: boolean;
  children: TreeNode[];
}

export interface TreeInput {
  hostName: string;
  engines: readonly Engine[];
  sources: readonly Source[];
  targets: readonly StorageTarget[];
  keys: readonly Key[] | null;
  users: number | null;
  notifications: readonly NotificationChannel[] | null;
  secretSources: readonly SecretSource[] | null;
  audit: boolean;
  overview: Overview | null;
}

export interface TreeText {
  engineName(id: string): string;
  keyState(state: string): string;
  toneText(tone: Tone): string;
  bytes(value: number): string;
  disabled: string;
  storageTargets: string;
  encryptionKeys: string;
  administration: string;
  system: string;
  users: string;
  notifications: string;
  secretSources: string;
  audit: string;
}

function leafMeta(tone: Tone, enabled: boolean, fallback: string, text: TreeText): { meta: string; metaTone: Tone } {
  if (isSignal(tone)) {
    return { meta: text.toneText(tone), metaTone: tone };
  }
  if (!enabled) {
    return { meta: text.disabled, metaTone: 'none' };
  }
  return { meta: fallback, metaTone: 'none' };
}

function group(id: string, label: string, children: TreeNode[], showCount = true, href: string | null = null): TreeNode {
  return {
    id,
    label,
    icon: 'group',
    tone: 'none',
    meta: showCount ? String(children.length) : '',
    metaTone: 'none',
    href,
    group: true,
    children
  };
}

export function keyLabel(id: string, state: string, text: Pick<TreeText, 'keyState'>): string {
  return `${id.slice(0, 9)} (${text.keyState(state)})`;
}

export function buildTree(input: TreeInput, text: TreeText): TreeNode {
  const warnings = input.overview?.warnings ?? [];
  const sourceOverview = new Map((input.overview?.sources ?? []).map((entry) => [entry.id, entry]));
  const targetOverview = new Map((input.overview?.targets ?? []).map((entry) => [entry.id, entry]));

  const engineOrder = input.engines.map((engine) => engine.id);
  for (const source of input.sources) {
    if (!engineOrder.includes(source.engine)) {
      engineOrder.push(source.engine);
    }
  }

  const engineGroups = engineOrder
    .map((engineId) => {
      const children = input.sources
        .filter((source) => source.engine === engineId)
        .sort((a, b) => a.name.localeCompare(b.name))
        .map<TreeNode>((source) => {
          const tone = sourceTone(source.id, sourceOverview.get(source.id), warnings);
          return {
            id: `source:${source.id}`,
            label: source.name,
            icon: 'db',
            tone,
            ...leafMeta(tone, source.enabled, '', text),
            href: hrefFor({ name: 'source', id: source.id }),
            group: false,
            children: []
          };
        });
      return group(`engine:${engineId}`, text.engineName(engineId), children);
    })
    .filter((node) => node.children.length > 0);

  const targets = [...input.targets]
    .sort((a, b) => a.name.localeCompare(b.name))
    .map<TreeNode>((target) => {
      const tone = targetTone(target.id, warnings);
      const stored = targetOverview.get(target.id);
      return {
        id: `target:${target.id}`,
        label: target.name,
        icon: 'store',
        tone,
        ...leafMeta(tone, target.enabled, stored === undefined ? '' : text.bytes(stored.storedBytes), text),
        href: hrefFor({ name: 'target', id: target.id }),
        group: false,
        children: []
      };
    });

  const children: TreeNode[] = [...engineGroups, group('targets', text.storageTargets, targets, true, hrefFor({ name: 'targets' }))];

  if (input.keys !== null) {
    const keys = [...input.keys]
      .sort((a, b) => (a.state === b.state ? b.createdUtc.localeCompare(a.createdUtc) : a.state === 'active' ? -1 : 1))
      .map<TreeNode>((key) => {
        const tone = keyTone(key.id, key.state === 'active', warnings);
        return {
          id: `key:${key.id}`,
          label: keyLabel(key.id, key.state, text),
          icon: 'key',
          tone,
          meta: isSignal(tone) ? text.toneText(tone) : '',
          metaTone: isSignal(tone) ? tone : 'none',
          href: hrefFor({ name: 'key', id: key.id }),
          group: false,
          children: []
        };
      });
    children.push(group('keys', text.encryptionKeys, keys, true, hrefFor({ name: 'keys' })));
  }

  const administration: TreeNode[] = [];
  if (input.users !== null) {
    administration.push({
      id: 'users',
      label: text.users,
      icon: 'item',
      tone: 'none',
      meta: String(input.users),
      metaTone: 'none',
      href: hrefFor({ name: 'users', tab: 'users' }),
      group: false,
      children: []
    });
  }

  if (input.notifications !== null) {
    const tone = channelsTone(input.notifications);
    administration.push({
      id: 'notifications',
      label: text.notifications,
      icon: 'item',
      tone,
      meta: isSignal(tone) ? text.toneText(tone) : String(input.notifications.length),
      metaTone: isSignal(tone) ? tone : 'none',
      href: hrefFor({ name: 'notifications' }),
      group: false,
      children: []
    });
  }

  if (input.secretSources !== null) {
    administration.push({
      id: 'secret-sources',
      label: text.secretSources,
      icon: 'item',
      tone: 'none',
      meta: String(input.secretSources.length),
      metaTone: 'none',
      href: hrefFor({ name: 'secret-sources' }),
      group: false,
      children: []
    });
  }

  children.push(
    group(
      'administration',
      text.administration,
      [
        ...administration,
        {
          id: 'system',
          label: text.system,
          icon: 'item',
          tone: 'none',
          meta: '',
          metaTone: 'none',
          href: hrefFor({ name: 'system' }),
          group: false,
          children: []
        },
        ...(input.audit
          ? [
              {
                id: 'audit',
                label: text.audit,
                icon: 'item' as const,
                tone: 'none' as const,
                meta: '',
                metaTone: 'none' as const,
                href: hrefFor({ name: 'audit' }),
                group: false,
                children: []
              }
            ]
          : [])
      ],
      false
    )
  );

  return {
    id: 'host',
    label: input.hostName,
    icon: 'host',
    tone: 'none',
    meta: '',
    metaTone: 'none',
    href: hrefFor({ name: 'host' }),
    group: true,
    children
  };
}

export interface FlatNode {
  node: TreeNode;
  level: number;
  parentId: string | null;
  expandable: boolean;
  expanded: boolean;
  position: number;
  setSize: number;
}

function matches(node: TreeNode, filter: string, locale: string): boolean {
  return node.label.toLocaleLowerCase(locale).includes(filter);
}

function containsMatch(node: TreeNode, filter: string, locale: string): boolean {
  return matches(node, filter, locale) || node.children.some((child) => containsMatch(child, filter, locale));
}

export function flatten(root: TreeNode, collapsed: ReadonlySet<string>, filter = '', locale = 'en'): FlatNode[] {
  const needle = filter.trim().toLocaleLowerCase(locale);
  const result: FlatNode[] = [];

  const visit = (nodes: TreeNode[], level: number, parentId: string | null, showAll: boolean): void => {
    const visible = needle === '' || showAll ? nodes : nodes.filter((node) => containsMatch(node, needle, locale));
    visible.forEach((node, index) => {
      const expandable = node.children.length > 0;
      const expanded = expandable && (needle !== '' || !collapsed.has(node.id));
      result.push({ node, level, parentId, expandable, expanded, position: index + 1, setSize: visible.length });
      if (expanded) {
        visit(node.children, level + 1, node.id, showAll || (needle !== '' && matches(node, needle, locale)));
      }
    });
  };

  visit([root], 0, null, false);
  return result;
}
