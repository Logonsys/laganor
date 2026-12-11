import { fireEvent, render, screen } from '@testing-library/svelte';
import { beforeEach, describe, expect, it } from 'vitest';
import { i18n } from '../lib/i18n.svelte';
import type { TreeNode } from '../lib/tree';
import Tree from './Tree.svelte';

const leaf = (id: string, label: string, href: string, tone: TreeNode['tone'] = 'calm', meta = ''): TreeNode => ({
  id,
  label,
  icon: 'db',
  tone,
  meta,
  metaTone: tone,
  href,
  group: false,
  children: []
});

const root: TreeNode = {
  id: 'host',
  label: 'backup-01',
  icon: 'host',
  tone: 'none',
  meta: '',
  metaTone: 'none',
  href: '/',
  group: true,
  children: [
    {
      id: 'engine:sqlserver',
      label: 'SQL Server',
      icon: 'group',
      tone: 'none',
      meta: '2',
      metaTone: 'none',
      href: null,
      group: true,
      children: [leaf('source:crm', 'CRM', '/sources/crm', 'run', 'Running'), leaf('source:erp', 'ERP production', '/sources/erp')]
    },
    leaf('system', 'System', '/administration/system')
  ]
};

beforeEach(() => {
  i18n.setLanguage('en');
});

const item = (name: string): HTMLElement => screen.getByRole('treeitem', { name: new RegExp(name) });

describe('inventory tree', () => {
  it('renders a tree with levels, the current page and state text', () => {
    render(Tree, { props: { root, filter: '', currentHref: '/sources/erp', error: null } });

    expect(screen.getByRole('tree', { name: 'Inventory' })).toBeTruthy();
    expect(item('ERP production').getAttribute('aria-current')).toBe('page');
    expect(item('ERP production').getAttribute('aria-level')).toBe('3');
    expect(item('SQL Server').getAttribute('aria-expanded')).toBe('true');
    expect(item('CRM').textContent).toContain('Running');
    expect(item('CRM').querySelector('.ic-run')).not.toBeNull();
  });

  it('keeps exactly one item in the tab order', () => {
    render(Tree, { props: { root, filter: '', currentHref: '/sources/erp', error: null } });
    const tabbable = screen.getAllByRole('treeitem').filter((element) => element.getAttribute('tabindex') === '0');
    expect(tabbable.map((element) => element.dataset.node)).toEqual(['source:erp']);
  });

  it('moves focus with the arrow keys and collapses and expands groups', async () => {
    render(Tree, { props: { root, filter: '', currentHref: '/', error: null } });
    const host = item('backup-01');
    host.focus();

    await fireEvent.keyDown(host, { key: 'ArrowDown' });
    expect(document.activeElement).toBe(item('SQL Server'));

    await fireEvent.keyDown(item('SQL Server'), { key: 'ArrowLeft' });
    expect(item('SQL Server').getAttribute('aria-expanded')).toBe('false');
    expect(screen.queryByRole('treeitem', { name: /CRM/ })).toBeNull();

    await fireEvent.keyDown(item('SQL Server'), { key: 'ArrowRight' });
    expect(item('SQL Server').getAttribute('aria-expanded')).toBe('true');

    await fireEvent.keyDown(item('SQL Server'), { key: 'ArrowRight' });
    expect(document.activeElement).toBe(item('CRM'));

    await fireEvent.keyDown(item('CRM'), { key: 'ArrowLeft' });
    expect(document.activeElement).toBe(item('SQL Server'));

    await fireEvent.keyDown(item('SQL Server'), { key: 'End' });
    expect(document.activeElement).toBe(item('System'));
    expect(item('System').getAttribute('tabindex')).toBe('0');

    await fireEvent.keyDown(item('System'), { key: 'Home' });
    expect(document.activeElement).toBe(item('backup-01'));

    await fireEvent.keyDown(item('SQL Server'), { key: 'Enter' });
    expect(item('SQL Server').getAttribute('aria-expanded')).toBe('false');
  });

  it('filters the tree and says when nothing matches', () => {
    const view = render(Tree, { props: { root, filter: 'erp', currentHref: '/', error: null } });
    expect(screen.getAllByRole('treeitem').map((element) => element.dataset.node)).toEqual(['host', 'engine:sqlserver', 'source:erp']);
    view.unmount();
    render(Tree, { props: { root, filter: 'zzz', currentHref: '/', error: null } });
    expect(screen.getByText('Nothing in the inventory matches the search.')).toBeTruthy();
  });
});
