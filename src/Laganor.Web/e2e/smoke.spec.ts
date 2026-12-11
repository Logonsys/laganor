import { execFileSync } from 'node:child_process';
import { createHmac } from 'node:crypto';
import { createServer } from 'node:http';
import type { AddressInfo } from 'node:net';
import { existsSync, mkdirSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, join } from 'node:path';
import { expect, test, type ConsoleMessage, type Locator, type Page } from '@playwright/test';

const token = process.env.LAGANOR_E2E_TOKEN ?? '';
const home = process.env.LAGANOR_E2E_HOME ?? '';
const synchronised = process.env.LAGANOR_E2E_NTP_SYNCHRONISED ?? '';
const skewed = process.env.LAGANOR_E2E_NTP_SKEWED ?? '';
const silent = process.env.LAGANOR_E2E_NTP_SILENT ?? '';
const screenshots = process.env.LAGANOR_E2E_SCREENSHOTS ?? '';
const userName = 'admin';
const password = 'e2e-admin-password-1';
const passphrase = 'e2e escrow passphrase 2026';
const turkish = 'T\u00fcrk\u00e7e';
const sqlServerContainer = process.env.LAGANOR_E2E_SQLSERVER_CONTAINER ?? '';
const postgresContainer = process.env.LAGANOR_E2E_POSTGRES_CONTAINER ?? '';
const recoveryUrl = process.env.LAGANOR_E2E_RECOVERY_URL ?? '';
const recoveryToken = process.env.LAGANOR_E2E_RECOVERY_TOKEN ?? '';

declare global {
  interface Window {
    cspViolations?: string[];
    printCalls?: number;
  }
}

function base32Decode(text: string): Buffer {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  let bits = 0;
  let value = 0;
  const bytes: number[] = [];
  for (const character of text.replace(/[\s=]/g, '').toUpperCase()) {
    value = (value << 5) | alphabet.indexOf(character);
    bits += 5;
    if (bits >= 8) {
      bytes.push((value >>> (bits - 8)) & 0xff);
      bits -= 8;
    }
  }
  return Buffer.from(bytes);
}

function totp(secret: string, stepOffset = 0): string {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 1000 / 30) + stepOffset));
  const hash = createHmac('sha1', base32Decode(secret)).update(counter).digest();
  const offset = (hash[hash.length - 1] ?? 0) & 0x0f;
  const binary = (((hash[offset] ?? 0) & 0x7f) << 24) | ((hash[offset + 1] ?? 0) << 16) | ((hash[offset + 2] ?? 0) << 8) | (hash[offset + 3] ?? 0);
  return String(binary % 1_000_000).padStart(6, '0');
}

async function shot(page: Page, name: string, target?: Locator): Promise<void> {
  if (screenshots === '') {
    return;
  }
  mkdirSync(screenshots, { recursive: true });
  const path = join(screenshots, `${name}.png`);
  if (target !== undefined) {
    await target.screenshot({ path });
  } else {
    const viewport = page.viewportSize();
    const hidden = await page.evaluate(() => {
      const main = document.querySelector('.main');
      return main === null ? 0 : Math.max(0, main.scrollHeight - main.clientHeight);
    });
    if (viewport !== null && hidden > 0) {
      await page.setViewportSize({ width: viewport.width, height: viewport.height + hidden });
    }
    await page.screenshot({ path, fullPage: true });
    if (viewport !== null && hidden > 0) {
      await page.setViewportSize(viewport);
    }
  }
}

async function pick(page: Page, name: string): Promise<void> {
  await page.getByRole('radio', { name, exact: true, includeHidden: true }).last().evaluate((element: HTMLInputElement) => element.click());
}

async function variants(page: Page, name: string, target?: Locator): Promise<void> {
  if (screenshots === '') {
    return;
  }
  await shot(page, `${name}-dark-en`, target);
  await pick(page, 'Light');
  await pick(page, turkish);
  await expect(page.locator('html')).toHaveAttribute('lang', 'tr');
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');
  await page.waitForTimeout(500);
  await shot(page, `${name}-light-tr`, target);
  await pick(page, 'Koyu');
  await pick(page, 'English');
  await expect(page.locator('html')).toHaveAttribute('lang', 'en');
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
}

const widths = [1280, 1440, 2552] as const;

async function checkChoices(page: Page, label: string): Promise<void> {
  const original = page.viewportSize() ?? { width: 1440, height: 900 };
  for (const width of widths) {
    await page.setViewportSize({ width, height: width === 2552 ? 1308 : 900 });
    for (const language of [turkish, 'English']) {
      await pick(page, language);
      await page.waitForTimeout(300);
      const wrapped = await page.evaluate(() =>
        [...document.querySelectorAll<HTMLElement>('.seg')]
          .filter((group) => group.offsetParent !== null)
          .filter((group) => {
            const items = [...group.querySelectorAll<HTMLElement>(':scope > label, :scope > button')];
            const tops = new Set(items.map((item) => Math.round(item.getBoundingClientRect().top)));
            const spans = [...group.querySelectorAll<HTMLElement>('span')];
            const multiLine = spans.some((span) => span.getBoundingClientRect().height > 30);
            const overflow = group.scrollWidth > group.clientWidth + 1;
            return tops.size > 1 || multiLine || overflow;
          })
          .map((group) => group.getAttribute('aria-label') ?? group.getAttribute('aria-labelledby') ?? group.className)
      );
      expect(wrapped, `${label} at ${width} px in ${language}`).toEqual([]);
      const scroll = await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth);
      expect(scroll, `${label} has a horizontal scrollbar at ${width} px in ${language}`).toBe(false);
    }
  }
  await page.setViewportSize(original);
  await expect(page.locator('html')).toHaveAttribute('lang', 'en');
}

async function hintBelow(page: Page, field: string, hint: string): Promise<void> {
  const fieldBox = await page.locator(field).boundingBox();
  const hintBox = await page.locator(hint).boundingBox();
  expect(fieldBox).not.toBeNull();
  expect(hintBox).not.toBeNull();
  expect(hintBox!.y, `${hint} sits below ${field}`).toBeGreaterThanOrEqual(fieldBox!.y + fieldBox!.height - 1);
  expect(Math.abs(hintBox!.x - fieldBox!.x), `${hint} starts under ${field}`).toBeLessThanOrEqual(2);
}

async function wideVariants(page: Page, name: string): Promise<void> {
  if (screenshots === '') {
    return;
  }
  const original = page.viewportSize() ?? { width: 1440, height: 900 };
  await page.setViewportSize({ width: 2552, height: 1308 });
  await page.waitForTimeout(300);
  await variants(page, `${name}-2552`);
  await page.setViewportSize(original);
}

async function cardCentred(page: Page): Promise<void> {
  for (const [width, height] of [[1280, 800], [2552, 1308]] as const) {
    await page.setViewportSize({ width, height });
    await page.waitForTimeout(200);
    const card = await page.locator('main.card').boundingBox();
    expect(card).not.toBeNull();
    expect(card!.width).toBeLessThanOrEqual(400);
    expect(Math.abs(card!.x + card!.width / 2 - width / 2), `card centred at ${width} px`).toBeLessThanOrEqual(2);
    expect(card!.y / height, `card top near one third at ${width} px`).toBeGreaterThan(0.28);
    expect(card!.y / height, `card top near one third at ${width} px`).toBeLessThan(0.4);
  }
}

const sqlServerPort = process.env.LAGANOR_E2E_SQLSERVER_PORT ?? '';
const postgresPort = process.env.LAGANOR_E2E_POSTGRES_PORT ?? '';
const databasePassword = process.env.LAGANOR_E2E_DATABASE_PASSWORD ?? '';

const domainMemberFix = {
  scenario: 'domain-controller',
  finding: 'staging.fix.share-and-grant',
  summary: {
    template: 'Laganor will share {sharePath} as {share} and give {account} permission to change files in {leaf}. Nothing else is changed. The change is written to the audit log with a command that undoes it.',
    values: { sharePath: 'D:\\Laganor\\staging', share: 'laganor-staging', account: 'CORP\\ERP-SQL-01$', folder: 'D:\\Laganor\\staging\\erp-production', leaf: 'erp-production', server: '' }
  },
  canApply: true,
  applyBlocked: null,
  shell: 'powershell',
  commands: [
    "New-Item -ItemType Directory -Force -Path 'D:\\Laganor\\staging\\erp-production' | Out-Null",
    "New-SmbShare -Name 'laganor-staging' -Path 'D:\\Laganor\\staging' -ChangeAccess 'CORP\\ERP-SQL-01$' | Out-Null",
    "Grant-SmbShareAccess -Name 'laganor-staging' -AccountName 'CORP\\ERP-SQL-01$' -AccessRight Change -Force | Out-Null",
    "& icacls.exe 'D:\\Laganor\\staging\\erp-production' /grant 'CORP\\ERP-SQL-01$:(OI)(CI)M'"
  ],
  undo: [
    "& icacls.exe 'D:\\Laganor\\staging\\erp-production' /remove:g 'CORP\\ERP-SQL-01$'",
    "Revoke-SmbShareAccess -Name 'laganor-staging' -AccountName 'CORP\\ERP-SQL-01$' -Force",
    "Remove-SmbShare -Name 'laganor-staging' -Force"
  ],
  serverShell: null,
  serverName: null,
  serverCommands: [],
  serverUndo: [],
  checklist: [
    {
      template: 'This machine is a domain controller: it has no local users or groups, so access is given to the domain account {account}. The right to log on as a service comes from Group Policy, not from a local setting.',
      values: { account: 'CORP\\ERP-SQL-01$' }
    },
    {
      template: 'Set the staging folder to {agentPath} as Laganor sees it and {serverPath} as the database server sees it.',
      values: { agentPath: 'D:\\Laganor\\staging\\erp-production', serverPath: '\\\\backup-01\\laganor-staging\\erp-production' }
    }
  ],
  paths: { agentDirectory: 'D:\\Laganor\\staging\\erp-production', serverDirectory: '\\\\backup-01\\laganor-staging\\erp-production' }
};

const linuxAgentFix = {
  scenario: 'linux-agent-windows-server',
  finding: 'staging.fix.linux-agent-windows-server',
  summary: {
    template: '{server} writes each backup to its own disk and shares that folder; this machine mounts the share and reads from it. Both parts need an administrator on each machine, so Laganor cannot apply them for you.',
    values: { sharePath: 'C:\\LaganorStaging', share: 'laganor-staging', account: 'NT Service\\MSSQLSERVER', folder: '/mnt/laganor-staging/erp-production', leaf: 'erp-production', server: 'erp-sql-01' }
  },
  canApply: false,
  applyBlocked: { template: 'The change has to be made on another machine or by root. Download the script for an administrator or follow the steps below.', values: {} },
  shell: 'posix',
  commands: ["mkdir -p '/mnt/laganor-staging'", "mount -t cifs '" + ['', '', 'erp-sql-01', 'laganor-staging'].join('/') + "' '/mnt/laganor-staging' -o 'credentials=/etc/laganor/cifs-credentials,uid=990,file_mode=0640,dir_mode=0750'"],
  undo: ["umount '/mnt/laganor-staging'"],
  serverShell: 'powershell',
  serverName: 'erp-sql-01',
  serverCommands: [
    "New-Item -ItemType Directory -Force -Path 'C:\\LaganorStaging\\erp-production' | Out-Null",
    "New-SmbShare -Name 'laganor-staging' -Path 'C:\\LaganorStaging' -ChangeAccess 'NT Service\\MSSQLSERVER' | Out-Null",
    "Grant-SmbShareAccess -Name 'laganor-staging' -AccountName 'NT Service\\MSSQLSERVER' -AccessRight Change -Force | Out-Null",
    "& icacls.exe 'C:\\LaganorStaging\\erp-production' /grant 'NT Service\\MSSQLSERVER:(OI)(CI)M'"
  ],
  serverUndo: [
    "& icacls.exe 'C:\\LaganorStaging\\erp-production' /remove:g 'NT Service\\MSSQLSERVER'",
    "Revoke-SmbShareAccess -Name 'laganor-staging' -AccountName 'NT Service\\MSSQLSERVER' -Force",
    "Remove-SmbShare -Name 'laganor-staging' -Force"
  ],
  checklist: [
    { template: 'On {server}, run the server part of the script as an administrator. It creates {serverRoot}, shares it as {share} and lets {account} change files in it.', values: { server: 'erp-sql-01', serverRoot: 'C:\\LaganorStaging', share: 'laganor-staging', account: 'NT Service\\MSSQLSERVER' } },
    { template: 'On this machine, as root, mount {remote} at {agentRoot}. The script uses the credentials file /etc/laganor/cifs-credentials; the account in it needs read access to the share.', values: { remote: ['', '', 'erp-sql-01', 'laganor-staging'].join('/'), agentRoot: '/mnt/laganor-staging' } },
    { template: 'Set the staging folder to {agentPath} as Laganor sees it and {serverPath} as the database server sees it.', values: { agentPath: '/mnt/laganor-staging/erp-production', serverPath: 'C:\\LaganorStaging\\erp-production' } }
  ],
  paths: { agentDirectory: '/mnt/laganor-staging/erp-production', serverDirectory: 'C:\\LaganorStaging\\erp-production' }
};

const isStagingFix = (url: URL): boolean => url.pathname.startsWith('/api/v1/source-drafts/') && url.pathname.endsWith('/staging-fix');
const isStagingFixApply = (url: URL): boolean => url.pathname.startsWith('/api/v1/source-drafts/') && url.pathname.endsWith('/staging-fix/apply');

async function acknowledgeAll(page: Page): Promise<void> {
  const checks = page.getByRole('region', { name: 'Checks' });
  for (let round = 0; round < 20; round++) {
    const button = checks.getByRole('button', { name: /^Acknowledge / });
    if ((await button.count()) === 0) {
      return;
    }
    await button.first().click();
    await expect(checks.getByRole('button', { name: 'Run checks again' })).toBeEnabled();
  }
}

async function runChecks(page: Page): Promise<void> {
  const checks = page.getByRole('region', { name: 'Checks' });
  const button = checks.getByRole('button', { name: /^Run checks/ });
  await button.click();
  await expect(checks.getByRole('status').filter({ hasText: 'Running the checks' })).toHaveCount(0, { timeout: 120_000 });
  await expect(checks.locator('h2 span')).toContainText('run ');
  await showPassedChecks(checks);
}

async function showPassedChecks(checks: Locator): Promise<void> {
  await expect(checks.locator('p.verdict')).toHaveCount(1);
  const show = checks.getByRole('button', { name: /^Show [0-9]+ passed checks?$/ });
  if ((await show.count()) > 0) {
    await show.click();
    await expect(checks.getByRole('button', { name: 'Hide passed checks' })).toBeVisible();
  }
}

async function addSources(page: Page): Promise<void> {
  const tree = page.getByRole('tree', { name: 'Inventory' });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await expect(page.getByRole('heading', { level: 1 })).toBeVisible();
  await expect(page.getByRole('region', { name: 'Sources' })).toContainText('No sources have been added yet.');
  await page.getByRole('link', { name: 'Add the first source' }).click();
  await expect(page).toHaveURL(/\/add-source$/);
  await expect(page.getByRole('heading', { level: 1, name: 'Add a source' })).toBeVisible();
  await expect(page.getByRole('radio', { name: 'SQL Server', includeHidden: true })).toBeChecked();
  const engineOrder = await page.getByRole('radiogroup', { name: 'Engine' }).locator('label').allInnerTexts();
  expect(engineOrder).toEqual(['SQL Server', 'PostgreSQL', 'MySQL', 'MariaDB']);
  await expect(page.getByRole('region', { name: 'Databases' })).toContainText('Test the connection to list the databases.');
  await variants(page, 'source-01-empty');
  await hintBelow(page, '#s-id', '#s-id-hint');
  await checkChoices(page, 'add a source');
  await wideVariants(page, 'source-01-empty');

  await page.locator('#s-name').fill('Draft to discard');
  await page.getByRole('button', { name: 'Cancel', exact: true }).click();
  await expect(page.getByRole('alertdialog')).toContainText('Discard what you entered for this source?');
  await shot(page, 'source-02-cancel-confirm-dark-en');
  await page.getByRole('button', { name: 'Keep editing' }).click();
  await expect(page.getByRole('alertdialog')).toHaveCount(0);
  await page.getByRole('button', { name: 'Cancel', exact: true }).click();
  await page.getByRole('button', { name: 'Discard', exact: true }).click();
  await expect(page).toHaveURL(/\/$/);

  await page.getByRole('link', { name: 'Add source', exact: true }).click();
  await expect(page).toHaveURL(/\/add-source$/);
  await page.locator('#s-name').fill('ERP production');
  await expect(page.locator('#s-id')).toHaveValue('erp-production');
  await page.locator('#s-host').fill('127.0.0.1');
  await page.getByRole('textbox', { name: 'Port' }).fill('1');
  await pick(page, 'SQL login');
  await page.locator('#s-user').fill('sa');
  await page.locator('#s-pw').fill('not-the-password');
  await page.getByRole('button', { name: 'Test connection' }).click();
  const connection = page.getByRole('region', { name: 'Connection' });
  await expect(connection.locator('.testrow .tx-bad')).toBeVisible({ timeout: 60_000 });
  await expect(page.locator('#s-pw')).toHaveValue('');
  await expect(page.locator('#s-pw')).toHaveAttribute('placeholder', 'Kept in the vault for this draft');
  await variants(page, 'source-03-connection-failed');
  await checkChoices(page, 'add a source with a SQL login');

  if (sqlServerPort === '') {
    await runChecks(page);
    await expect(page.getByRole('region', { name: 'Checks' })).toContainText('Failed');
    await variants(page, 'source-04-checks-connection-failed');
    await page.getByRole('button', { name: 'Save as disabled' }).click();
    await expect(page).toHaveURL(/\/sources\/erp-production$/);
    await expect(tree.getByRole('treeitem', { name: /ERP production/ })).toBeVisible();
    return;
  }

  await page.getByRole('textbox', { name: 'Port' }).fill(sqlServerPort);
  await page.locator('#s-pw').fill(databasePassword);
  await connection.getByRole('switch', { name: 'Accept a certificate that cannot be verified' }).check();
  await page.getByRole('button', { name: 'Test connection' }).click();
  await expect(connection).toContainText('Connected in', { timeout: 60_000 });
  await expect(connection).toContainText('signed in as sa');
  const databases = page.getByRole('region', { name: 'Databases' });
  await expect(databases.getByRole('row', { name: /Billing/ })).toBeVisible();
  await expect(databases.getByRole('row', { name: /ReportingTemp/ })).toContainText('Offline');
  await expect(databases.getByRole('row', { name: /Archive2019/ })).toContainText('Read-only');
  await expect(databases.getByRole('row', { name: /Archive2019/ })).toContainText('Simple');
  await expect(databases.locator('h2 span')).toHaveText('8 found, 5 selected');
  await databases.getByRole('switch', { name: 'Back up ReportingTemp' }).uncheck();
  await expect(databases.locator('h2 span')).toHaveText('8 found, 4 selected');
  const staging = page.getByRole('region', { name: 'Staging folder' });
  await expect(staging).toContainText('runs in a container');
  await expect(page.locator('#s-stS')).toHaveValue('/var/opt/laganor-staging/erp-production');
  await variants(page, 'source-05-connected-sqlserver');
  await wideVariants(page, 'source-05-connected-sqlserver');

  await page.locator('#s-stS').fill('');
  await runChecks(page);
  const checks = page.getByRole('region', { name: 'Checks' });
  await expect(checks.getByRole('row', { name: /SQL Server can write to the staging folder/ })).toContainText('Failed');
  await expect(checks.getByRole('row', { name: /Laganor can read what SQL Server wrote/ })).toContainText('Not run');
  await expect(checks).toContainText('Fix "SQL Server can write to the staging folder"');
  if (process.platform === 'win32') {
    await expect(checks.getByRole('button', { name: 'Apply for me' })).toBeDisabled();
  }

  await expect(checks.getByRole('button', { name: 'Save and enable' })).toBeDisabled();
  await checks.getByRole('button', { name: 'Show the commands' }).click();
  await variants(page, 'source-06-checks-failed-container');

  if (screenshots !== '') {
    await page.route(isStagingFix, (route) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(domainMemberFix) }));
    await runChecks(page);
    await expect(checks.getByRole('button', { name: 'Apply for me' })).toBeEnabled();
    await shot(page, 'source-07-fix-domain-controller-replayed-dark-en');
    await page.route(isStagingFixApply, (route) =>
      route.fulfill({
        status: 409,
        contentType: 'application/problem+json',
        body: JSON.stringify({ type: 'urn:laganor:problem:staging.fix-privilege-required', title: 'The Laganor service may not change shares or permissions on this machine. Download the script and let an administrator run it.', status: 409, code: 'staging.fix-privilege-required', traceId: 'e2e', errors: null })
      })
    );
    await checks.getByRole('button', { name: 'Apply for me' }).click();
    await expect(checks.getByRole('alert').filter({ hasText: 'Download the script' })).toBeVisible();
    await shot(page, 'source-08-fix-privilege-error-replayed-dark-en');
    await page.unroute(isStagingFixApply);
    await page.route(isStagingFix, (route) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(linuxAgentFix) }));
    await runChecks(page);
    await checks.getByRole('button', { name: 'Show the commands' }).click();
    await expect(checks.getByRole('button', { name: 'Download script for erp-sql-01' })).toBeEnabled();
    await shot(page, 'source-09-fix-linux-agent-replayed-dark-en');
    await page.unroute(isStagingFix);
  }

  await page.locator('#s-stS').fill('/var/opt/laganor-staging/erp-production');
  await runChecks(page);
  await expect(checks.getByRole('row', { name: /SQL Server can write to the staging folder/ })).toContainText('Passed');
  await expect(checks.getByRole('row', { name: /Laganor can read what SQL Server wrote/ })).toContainText('Passed');
  await expect(checks.getByRole('row', { name: /Version and edition/ })).toContainText('Backup compression is available.');
  await variants(page, 'source-10-checks-passed-sqlserver');
  await wideVariants(page, 'source-10-checks-passed-sqlserver');
  await acknowledgeAll(page);
  await expect(checks.getByRole('button', { name: 'Save and enable' })).toBeEnabled();
  await shot(page, 'source-11-ready-to-enable-dark-en');
  await checks.getByRole('button', { name: 'Save and enable' }).click();
  await expect(page).toHaveURL(/\/sources\/erp-production$/);
  await expect(page.getByRole('heading', { level: 1, name: 'ERP production' })).toBeVisible();
  await expect(tree.getByRole('treeitem', { name: /ERP production/ })).toBeVisible();
  await shot(page, 'source-12-saved-sqlserver-dark-en');

  if (postgresPort === '') {
    return;
  }

  await page.goto('/');
  await page.getByRole('link', { name: 'Add source', exact: true }).click();
  await pick(page, 'PostgreSQL');
  await expect(page.getByRole('textbox', { name: 'Port' })).toHaveValue('5432');
  await expect(page.getByRole('radiogroup', { name: 'Sign-in' })).toHaveCount(0);
  await page.locator('#s-name').fill('Warehouse');
  await page.locator('#s-host').fill('127.0.0.1');
  await page.getByRole('textbox', { name: 'Port' }).fill(postgresPort);
  await page.locator('#s-user').fill('postgres');
  await page.locator('#s-pw').fill(databasePassword);
  await page.getByRole('region', { name: 'Connection' }).getByRole('switch', { name: 'Encrypt the connection' }).uncheck();
  await page.getByRole('button', { name: 'Test connection' }).click();
  await expect(page.getByRole('region', { name: 'Connection' })).toContainText('Connected in', { timeout: 60_000 });
  await expect(page.getByRole('region', { name: 'Databases' }).getByRole('row', { name: /warehouse/ })).toBeVisible();
  await expect(page.getByRole('region', { name: 'Staging folder' })).toContainText('no shared folder is needed');
  await variants(page, 'source-13-connected-postgresql');
  await runChecks(page);
  await variants(page, 'source-14-checks-postgresql');
  await checkChoices(page, 'add a PostgreSQL source');
  await wideVariants(page, 'source-14-checks-postgresql');
  await acknowledgeAll(page);
  const enable = page.getByRole('button', { name: 'Save and enable' });
  if (await enable.isEnabled()) {
    await enable.click();
  } else {
    await page.getByRole('button', { name: 'Save as disabled' }).click();
  }
  await expect(page).toHaveURL(/\/sources\/warehouse$/);
  await expect(tree.getByRole('treeitem', { name: /Warehouse/ })).toBeVisible();
  await shot(page, 'source-15-saved-postgresql-dark-en');
}

const s3Endpoint = process.env.LAGANOR_E2E_S3_ENDPOINT ?? '';
const s3AccessKey = process.env.LAGANOR_E2E_S3_ACCESS_KEY ?? '';
const s3SecretKey = process.env.LAGANOR_E2E_S3_SECRET_KEY ?? '';
const s3Bucket = process.env.LAGANOR_E2E_S3_BUCKET ?? '';
const s3LockedBucket = process.env.LAGANOR_E2E_S3_LOCKED_BUCKET ?? '';
const sftpPort = process.env.LAGANOR_E2E_SFTP_PORT ?? '';
const sftpPassword = process.env.LAGANOR_E2E_SFTP_PASSWORD ?? '';

const draftCalls = new Map<string, (url: URL) => boolean>();

function isDraftCall(action: string): (url: URL) => boolean {
  const existing = draftCalls.get(action);
  if (existing !== undefined) {
    return existing;
  }
  const matcher = (url: URL): boolean => url.pathname.startsWith('/api/v1/storage-target-drafts/') && url.pathname.endsWith(`/${action}`);
  draftCalls.set(action, matcher);
  return matcher;
}

async function singleLine(page: Page, group: Locator): Promise<void> {
  const element = await group.elementHandle();
  expect(element).not.toBeNull();
  for (const language of [turkish, 'English']) {
    const height = await element!.evaluate((node) => node.getBoundingClientRect().height);
    expect(height, `the choice wraps before switching to ${language}`).toBeLessThan(40);
    await pick(page, language);
    await page.waitForTimeout(300);
  }
  const english = await element!.evaluate((node) => node.getBoundingClientRect().height);
  expect(english).toBeLessThan(40);
  await element!.dispose();
}

function wizardCard(page: Page): Locator {
  return page.locator('.wizard-card');
}

async function nextStep(page: Page, to: string): Promise<void> {
  const button = page.locator('.wizard-card-foot button.pri');
  await expect(button).toHaveText(`Continue: ${to}`);
  await expect(button).toBeEnabled();
  await button.click();
  await expect(wizardCard(page).locator('h2').first()).toHaveText(to);
}

async function goToStep(page: Page, name: string): Promise<void> {
  await page.getByRole('navigation', { name: 'Steps' }).getByRole('link', { name: new RegExp(`^\\d+ ${name} `) }).click();
  await expect(wizardCard(page).locator('h2').first()).toHaveText(name);
}

async function runTargetChecks(page: Page): Promise<Locator> {
  await goToStep(page, 'Checks and save');
  const checks = page.getByRole('region', { name: 'Checks', exact: true });
  await expect(checks.getByRole('status').filter({ hasText: 'Running the checks' })).toHaveCount(0, { timeout: 180_000 });
  await expect(checks).toContainText('run ', { timeout: 180_000 });
  await showPassedChecks(checks);
  return checks;
}

async function testTarget(page: Page, expected: string | RegExp): Promise<Locator> {
  if ((await wizardCard(page).locator('h2').first().innerText()) !== 'Test') {
    await goToStep(page, 'Test');
  }
  const card = wizardCard(page);
  await card.getByRole('button', { name: 'Test connection' }).click();
  await expect(card.locator('.testrow [role=status]')).not.toContainText('Testing', { timeout: 120_000 });
  await expect(card.locator('.testrow')).toContainText(expected, { timeout: 120_000 });
  return card;
}

async function chooseKind(page: Page, name: string): Promise<void> {
  await page.locator('.kind-tile', { has: page.locator('.kind-name', { hasText: new RegExp(`^${name}$`) }) }).click();
}

async function saveTarget(page: Page, id: string, name: string): Promise<void> {
  const foot = page.locator('.wizard-card-foot');
  const enable = foot.getByRole('button', { name: 'Save and enable' });
  if (await enable.isEnabled()) {
    await enable.click();
  } else {
    await foot.getByRole('button', { name: 'Save as disabled' }).click();
  }
  await expect(page).toHaveURL(new RegExp(`/storage-targets/${id}$`));
  await expect(page.getByRole('heading', { level: 1, name })).toBeVisible();
  await expect(page.getByRole('tree', { name: 'Inventory' }).getByRole('treeitem', { name: new RegExp(name) })).toBeVisible();
}

async function acknowledgeWarnings(checks: Locator): Promise<void> {
  if (await checks.getByRole('switch', { name: /I have read the warning/ }).count() > 0) {
    await checks.getByRole('switch', { name: /I have read the warning/ }).check();
  }
}

async function addTargets(page: Page): Promise<void> {
  const tree = page.getByRole('tree', { name: 'Inventory' });
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await expect(page.getByRole('region', { name: 'Storage targets' })).toContainText('No storage targets have been added yet.');
  await page.getByRole('link', { name: 'Add the first storage target.' }).click();
  await expect(page).toHaveURL(/\/add-target\?step=1$/);
  await expect(page.getByRole('heading', { level: 1, name: 'Add a storage target' })).toBeVisible();
  await expect(tree.getByRole('treeitem', { name: /Storage targets/ })).toHaveAttribute('aria-current', 'page');
  expect(await page.locator('.kind-tile .kind-name').allInnerTexts()).toEqual(['Folder or network share', 'S3 compatible', 'Azure Blob', 'SFTP', 'Google Drive']);
  await expect(page.getByRole('radio', { name: /^Folder or network share/, includeHidden: true })).toBeChecked();
  await expect([...await page.getByRole('navigation', { name: 'Steps' }).locator('.lbl').allInnerTexts()]).toEqual([
    'Kind and name',
    'Connection',
    'Test',
    'Protection against deletion',
    'Transfer',
    'Retention',
    'Checks and save'
  ]);
  await expect(page.locator('.wizard-card-foot button.pri')).toBeDisabled();
  await expect(page.locator('#t-wizard-why')).toHaveText('Choose the kind and enter a name.');
  await variants(page, 'target-01-empty-folder');
  await hintBelow(page, '#t-id', '#t-id-hint');
  await checkChoices(page, 'add a folder target');
  await wideVariants(page, 'target-01-empty-folder');

  await page.locator('#t-name').fill('Draft to discard');
  await page.getByRole('button', { name: 'Cancel', exact: true }).click();
  await expect(page.getByRole('alertdialog')).toContainText('Discard what you entered for this storage target?');
  await variants(page, 'target-02-cancel-confirm');
  await page.getByRole('button', { name: 'Keep editing' }).click();
  await page.getByRole('button', { name: 'Cancel', exact: true }).click();
  await page.getByRole('button', { name: 'Discard', exact: true }).click();
  await expect(page).toHaveURL(/\/storage-targets$/);
  await expect(page.getByRole('heading', { level: 1, name: 'Storage targets' })).toBeVisible();
  await variants(page, 'target-03-list-empty');

  await page.getByRole('link', { name: 'Add a storage target' }).click();
  const folder = join(home, 'backups', 'nas');
  mkdirSync(folder, { recursive: true });
  await page.locator('#t-name').fill('NAS share');
  await expect(page.locator('#t-id')).toHaveValue('nas-share');
  await nextStep(page, 'Connection');
  await page.locator('#t-f-root').fill(join(home, 'missing-folder'));
  await nextStep(page, 'Test');
  await testTarget(page, 'The root folder does not exist.');
  await expect(page.locator('.wizard-card-foot button.pri')).toBeDisabled();
  await expect(page.locator('#t-wizard-why')).toHaveText('Continue after a passing test.');
  await variants(page, 'target-04-folder-failed');
  await goToStep(page, 'Connection');
  await page.locator('#t-f-root').fill(folder);
  await nextStep(page, 'Test');
  await testTarget(page, /Wrote, read back and deleted a 1\sMiB test object in/);
  await nextStep(page, 'Protection against deletion');
  await expect(wizardCard(page)).toContainText('cannot lock');
  await nextStep(page, 'Transfer');
  await wizardCard(page).getByRole('switch', { name: 'Limit upload speed during working hours' }).check();
  await expect(wizardCard(page)).toContainText('Monday to Friday');
  await variants(page, 'target-05-folder-tested');
  await nextStep(page, 'Retention');
  await nextStep(page, 'Checks and save');
  const review = wizardCard(page).getByRole('definition').filter({ hasText: 'Uploads limited to' });
  await expect(review).toBeVisible();
  let checks = await runTargetChecks(page);
  await expect(checks.getByRole('row', { name: /Write, read back, delete/ })).toContainText('Passed');
  await expect(checks.getByRole('row', { name: /Protection against deletion/ })).toContainText('cannot lock');
  await variants(page, 'target-06-folder-checks');
  await wideVariants(page, 'target-06-folder-checks');
  await acknowledgeWarnings(checks);
  await saveTarget(page, 'nas-share', 'NAS share');
  await expect(page.getByRole('main')).toContainText('daily 7, weekly 5, monthly 12, yearly 0');
  const least = page.getByRole('region', { name: 'Least access' });
  await least.getByRole('button', { name: 'Show' }).click();
  await expect(least.locator('pre')).not.toBeEmpty();
  const download = page.waitForEvent('download');
  await least.getByRole('button', { name: 'Download' }).click();
  expect((await download).suggestedFilename()).toMatch(/^laganor-folder-access\.(txt|sh)$/);
  await variants(page, 'target-07-folder-saved-policy');

  await page.goto('/');
  await page.getByRole('link', { name: 'Add storage target', exact: true }).click();
  await chooseKind(page, 'Azure Blob');
  await page.locator('#t-name').fill('Azure cold');
  await nextStep(page, 'Connection');
  await page.locator('#t-f-accountName').fill('corpbackups');
  await page.locator('#t-f-container').fill('laganor');
  await page.locator('#t-f-account-key').fill('bm90LWEtcmVhbC1rZXk=');
  await page.locator('#t-f-serviceUrl').fill(['https:', '', '127.0.0.1:1', 'corpbackups'].join('/'));
  await variants(page, 'target-08-azure-form');
  await checkChoices(page, 'add an Azure target');
  await nextStep(page, 'Test');
  await testTarget(page, 'The storage target is not reachable.');
  await variants(page, 'target-09-azure-failed');
  if (screenshots !== '') {
    await page.route(isDraftCall('test-connection'), (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ success: true, reachable: true, probeBytes: 1048576, elapsedMilliseconds: 188, freeBytes: null, diagnostic: null, detail: null }) })
    );
    await page.route(isDraftCall('protection'), (route) =>
      route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ supported: true, reachable: true, versioning: 'on', lockEnabled: true, defaultRetentionMode: null, defaultRetentionDays: null, containerPolicy: false, legalHold: false, diagnostic: null }) })
    );
    await testTarget(page, /Wrote, read back and deleted a 1\sMiB test object in/);
    await nextStep(page, 'Protection against deletion');
    await wizardCard(page).getByRole('switch', { name: /immutability policy/ }).check();
    await variants(page, 'target-10-azure-locked-replayed');
    await page.unroute(isDraftCall('test-connection'));
    await page.unroute(isDraftCall('protection'));
  }
  await page.getByRole('button', { name: 'Cancel', exact: true }).click();
  await page.getByRole('button', { name: 'Discard', exact: true }).click();

  await page.goto('/add-target');
  await chooseKind(page, 'Google Drive');
  await page.locator('#t-name').fill('Drive archive');
  await expect([...await page.getByRole('navigation', { name: 'Steps' }).locator('.lbl').allInnerTexts()]).toContain('Connect the account');
  await nextStep(page, 'Connection');
  await expect(wizardCard(page)).toContainText('/api/v1/storage/google-drive/callback');
  await page.locator('#t-f-clientId').fill('e2e-client.apps.googleusercontent.com');
  await expect(page.locator('#t-wizard-why')).toHaveText('First enter: Client secret.');
  await page.locator('#t-f-client-secret').fill('e2e-not-a-secret');
  await variants(page, 'target-11-drive-connection');
  await nextStep(page, 'Connect the account');
  let authorize = '';
  await page.route(['https:', '', 'accounts.google.com', '**'].join('/'), (route) => {
    authorize = route.request().url();
    return route.fulfill({ status: 200, contentType: 'text/plain', body: 'stopped by the end-to-end test' });
  });
  const connect = wizardCard(page).getByRole('button', { name: 'Connect the Google Drive account' });
  await connect.click();
  await connect.click({ force: true, timeout: 1000 }).catch(() => undefined);
  await expect.poll(() => authorize, { timeout: 30_000 }).not.toBe('');
  const query = new URL(authorize).searchParams;
  expect(query.get('scope')).toBe(['https:', '', 'www.googleapis.com', 'auth', 'drive.file'].join('/'));
  expect(query.get('code_challenge_method')).toBe('S256');
  expect(query.get('access_type')).toBe('offline');
  await page.goto(`/api/v1/storage/google-drive/callback?state=${encodeURIComponent(query.get('state') ?? '')}&error=access_denied`);
  await expect(page).toHaveURL(/\/add-target\?step=3$/);
  await expect(wizardCard(page).locator('h2').first()).toHaveText('Connect the account');
  await expect(wizardCard(page).getByRole('alert').filter({ hasText: 'Access was not granted in the provider' }).first()).toBeVisible();
  await expect(page.locator('.wizard-card-foot button.pri')).toBeDisabled();
  await variants(page, 'target-12-drive-refused');
  await page.unroute(['https:', '', 'accounts.google.com', '**'].join('/'));
  await page.getByRole('button', { name: 'Cancel', exact: true }).click();
  await page.getByRole('button', { name: 'Discard', exact: true }).click();

  if (s3Endpoint !== '') {
    await page.goto('/add-target');
    await chooseKind(page, 'S3 compatible');
    await page.locator('#t-name').fill('Offsite S3');
    await nextStep(page, 'Connection');
    await page.locator('#t-f-endpoint').fill(s3Endpoint);
    await page.locator('#t-f-region').fill('us-east-1');
    await page.locator('#t-f-bucket').fill(s3Bucket);
    await page.locator('#t-f-prefix').fill('backup-01/');
    await page.locator('#t-f-accessKeyId').fill(s3AccessKey);
    await page.locator('#t-f-secret-access-key').fill('not-the-secret');
    await wizardCard(page).getByRole('switch', { name: 'Path-style addresses (MinIO and some appliances)' }).check();
    await variants(page, 'target-13-s3-form');
    await nextStep(page, 'Test');
    await testTarget(page, /rejected the credentials|signature/i);
    await variants(page, 'target-14-s3-failed');
    await goToStep(page, 'Connection');
    await expect(page.locator('#t-f-secret-access-key')).toHaveValue('');
    await expect(page.locator('#t-f-secret-access-key')).toHaveAttribute('placeholder', 'Kept in the vault; leave empty to keep it');
    await page.locator('#t-f-secret-access-key').fill(s3SecretKey);
    await nextStep(page, 'Test');
    await testTarget(page, /Wrote, read back and deleted a 1\sMiB test object in/);
    await nextStep(page, 'Protection against deletion');
    const protection = wizardCard(page);
    await expect(protection).toContainText('Versioning is off. Object Lock is not enabled.');
    await protection.getByRole('switch', { name: 'Lock every backup written here (S3 Object Lock)' }).check();
    await expect(protection).toContainText('A rule that keeps backups for fewer than 30 days waits until the lock ends.');
    await singleLine(page, protection.getByRole('radiogroup', { name: 'Mode' }));
    await variants(page, 'target-15-s3-lock-unsupported');
    await checkChoices(page, 'add an S3 target with a lock');
    checks = await runTargetChecks(page);
    await expect(checks.getByRole('row', { name: /Protection against deletion/ })).toContainText('Failed');
    await expect(page.locator('.wizard-card-foot').getByRole('button', { name: 'Save and enable' })).toBeDisabled();
    await variants(page, 'target-16-s3-checks-lock-failed');

    await goToStep(page, 'Connection');
    await page.locator('#t-f-bucket').fill(s3LockedBucket);
    await page.locator('#t-f-secret-access-key').fill(s3SecretKey);
    await nextStep(page, 'Test');
    await testTarget(page, /Wrote, read back and deleted a 1\sMiB test object in/);
    await nextStep(page, 'Protection against deletion');
    await pick(page, 'Governance');
    await page.locator('#t-days').selectOption('14');
    await expect(wizardCard(page)).toContainText('Versioning is on. Object Lock is enabled; no default retention is set on the bucket.');
    checks = await runTargetChecks(page);
    await expect(checks.getByRole('row', { name: /Lock/ }).first()).toContainText('Passed');
    await expect(checks.getByRole('row', { name: /Large uploads/ })).toContainText('Passed');
    await expect(checks.getByRole('row', { name: /Access is not broader than needed/ })).toContainText('Warning');
    await expect(page.locator('.wizard-card-foot').getByRole('button', { name: 'Save and enable' })).toBeDisabled();
    await variants(page, 'target-17-s3-checks-warning');
    await wideVariants(page, 'target-17-s3-checks-warning');
    await checks.getByRole('switch', { name: 'I have read the warning and want to continue with this target' }).check();
    await expect(page.locator('.wizard-card-foot').getByRole('button', { name: 'Save and enable' })).toBeEnabled();
    await variants(page, 'target-18-s3-ready');
    await saveTarget(page, 'offsite-s3', 'Offsite S3');
    const s3Least = page.getByRole('region', { name: 'Least access' });
    await s3Least.getByRole('button', { name: 'Show' }).click();
    await expect(s3Least).toContainText(`arn:aws:s3:::${s3LockedBucket}/backup-01/`);
    await variants(page, 'target-19-s3-saved-policy');
  }

  if (sftpPort !== '') {
    await page.goto('/add-target');
    await chooseKind(page, 'SFTP');
    await page.locator('#t-name').fill('Offsite SFTP');
    await nextStep(page, 'Connection');
    await page.locator('#t-f-host').fill('127.0.0.1');
    await page.locator('#t-f-port').fill(sftpPort);
    await page.locator('#t-f-userName').fill('laganor');
    await page.locator('#t-f-password').fill(sftpPassword);
    await page.locator('#t-f-root').fill('/upload');
    await singleLine(page, wizardCard(page).getByRole('radiogroup', { name: 'Sign-in' }));
    await variants(page, 'target-20-sftp-form');
    await checkChoices(page, 'add an SFTP target');
    await nextStep(page, 'Test');
    const connection = await testTarget(page, 'Confirm the host key to continue.');
    await expect(connection).toContainText('The server presented this host key.');
    await expect(connection).toContainText('SHA256:');
    await variants(page, 'target-21-sftp-host-key');
    await connection.getByRole('button', { name: 'Trust this key' }).click();
    await expect(connection.locator('.testrow')).toContainText(/Wrote, read back and deleted a 1\sMiB test object in/, { timeout: 120_000 });
    await variants(page, 'target-22-sftp-tested');
    checks = await runTargetChecks(page);
    await expect(checks.getByRole('row', { name: /Host key/ })).toContainText('Passed');
    await variants(page, 'target-23-sftp-checks');
    if (screenshots !== '') {
      await page.route(isDraftCall('test-connection'), (route) =>
        route.fulfill({
          status: 200,
          contentType: 'application/json',
          body: JSON.stringify({ success: false, reachable: true, probeBytes: 1048576, elapsedMilliseconds: 41, freeBytes: null, diagnostic: { code: 'sftp.host-key-mismatch', severity: 'error', message: 'The server presented a different host key than the confirmed one.', field: null, fix: 'Do not continue until the server administrator confirms that the key was changed on purpose; then confirm the new fingerprint.' }, detail: 'The SFTP server presented the host key SHA256:Lq2m1v8m0Yb9fC7c8Zb1QzP2r3t4u5v6w7x8y9z0AbC (ssh-ed25519), not the pinned one.' })
        })
      );
      await page.route(isDraftCall('host-key'), (route) =>
        route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ algorithm: 'ssh-ed25519', fingerprint: 'SHA256:Lq2m1v8m0Yb9fC7c8Zb1QzP2r3t4u5v6w7x8y9z0AbC', keyLength: 256, pinned: false }) })
      );
      const replayed = await testTarget(page, 'The server presented a different host key than the confirmed one.');
      await variants(page, 'target-24-sftp-host-key-changed-replayed');
      await replayed.getByRole('button', { name: 'Show the presented key' }).click();
      await expect(replayed).toContainText('Do not replace the confirmed key');
      await variants(page, 'target-25-sftp-host-key-replace-replayed');
      await replayed.getByRole('button', { name: 'Do not trust' }).click();
      await page.unroute(isDraftCall('test-connection'));
      await page.unroute(isDraftCall('host-key'));
      await testTarget(page, /Wrote, read back and deleted a 1\sMiB test object in/);
      checks = await runTargetChecks(page);
    }
    await acknowledgeWarnings(checks);
    await saveTarget(page, 'offsite-sftp', 'Offsite SFTP');
    await variants(page, 'target-26-sftp-saved');
  }

  await page.goto('/storage-targets');
  await variants(page, 'target-27-list');
  await frameStaysFixed(page, '/add-target?step=1');
}

async function frameStaysFixed(page: Page, path: string): Promise<void> {
  const viewport = page.viewportSize();
  await page.setViewportSize({ width: 1440, height: 520 });
  await page.goto(path);
  await expect(page.locator('.main')).toBeVisible();
  const facts = await page.evaluate(() => {
    const main = document.querySelector('.main') as HTMLElement;
    main.scrollTop = main.scrollHeight;
    return {
      documentScrolls: document.documentElement.scrollHeight > window.innerHeight + 1,
      mainScrolls: main.scrollHeight > main.clientHeight,
      header: document.querySelector('header')?.getBoundingClientRect().top ?? -1,
      status: Math.round(document.querySelector('.sbar')?.getBoundingClientRect().bottom ?? -1),
      height: window.innerHeight
    };
  });
  expect(facts.documentScrolls).toBe(false);
  expect(facts.mainScrolls).toBe(true);
  expect(facts.header).toBe(0);
  expect(facts.status).toBe(facts.height);
  if (viewport !== null) {
    await page.setViewportSize(viewport);
  }
}

async function dockAndToolbarsKeepTheirSpace(page: Page): Promise<void> {
  const facts = await page.evaluate(() => {
    const dock = document.getElementById('dock') as HTMLElement;
    const tabs = dock.querySelector('.dtabs') as HTMLElement;
    const panel = dock.querySelector('.dpanel') as HTMLElement;
    const limit = Number.parseFloat(getComputedStyle(panel).maxHeight) || Number.POSITIVE_INFINITY;
    const toolbars = [...document.querySelectorAll<HTMLElement>('.box .tb.pad.sep')].map((bar) => {
      const button = bar.querySelector('button');
      return button === null ? Number.POSITIVE_INFINITY : button.getBoundingClientRect().top - bar.getBoundingClientRect().top;
    });
    return {
      dock: dock.getBoundingClientRect().height,
      needed: tabs.getBoundingClientRect().height + Math.min(panel.scrollHeight, limit),
      toolbarGap: Math.min(...toolbars)
    };
  });
  expect(facts.dock, 'the dock keeps the height of its content on a long page').toBeGreaterThanOrEqual(facts.needed - 1);
  expect(facts.toolbarGap, 'a toolbar under a separator keeps space above its buttons').toBeGreaterThanOrEqual(8);
}

function newestTask(page: Page): Locator {
  return page.locator('#dock-panel tbody tr').first();
}

async function backUpNow(page: Page): Promise<void> {
  await page.getByRole('button', { name: 'Back up now' }).first().click();
  const result = page.locator('.page-result .action-result');
  const confirm = page.getByRole('alertdialog').filter({ hasText: 'Back up now anyway?' });
  await expect(result.or(confirm).or(page.locator('.confirm-bar')).first()).toBeVisible({ timeout: 30_000 });
  await expect(page.locator('.confirm-bar').filter({ hasText: 'The backup cannot start.' })).toHaveCount(0);
  if (await confirm.isVisible()) {
    await confirm.getByRole('button', { name: 'Back up anyway' }).click();
  }
  await expect(result.first()).toBeVisible({ timeout: 30_000 });
}

async function backups(page: Page): Promise<void> {
  if (postgresPort === '') {
    return;
  }
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/sources/warehouse');
  const first = page.getByRole('region', { name: 'First backup' });
  await expect(first).toContainText('This source has never been backed up.');
  await expect(page.getByRole('region', { name: 'Protection' })).toContainText('No backup has run yet');
  await variants(page, 'backup-01-first-use');

  const protection = page.getByRole('region', { name: 'Protection' });
  await protection.getByRole('button', { name: 'Change' }).click();
  await pick(page, 'Only the ones I pick');
  await expect(protection.getByRole('alert').filter({ hasText: 'Pick at least one storage target.' }).first()).toBeVisible();
  await expect(protection.getByRole('button', { name: 'Save', exact: true })).toBeDisabled();
  await protection.getByRole('switch', { name: /NAS share/ }).check();
  await checkChoices(page, 'choose the storage targets of a source');
  await variants(page, 'backup-02-targets');
  await protection.getByRole('button', { name: 'Save', exact: true }).click();
  await expect(protection).toContainText('Writes only to the storage targets picked for this source.');
  await expect(first).toContainText('writes it to: NAS share.');

  await backUpNow(page);
  await expect(newestTask(page)).toContainText(/%, |Succeeded/, { timeout: 60_000 });
  await shot(page, 'backup-03-running-dark-en');
  await expect(newestTask(page)).toContainText('Succeeded', { timeout: 300_000 });
  await expect(page.getByRole('heading', { level: 1, name: 'Warehouse' })).toBeVisible();
  await expect(page.locator('.title .state')).toHaveText(/^(Protected|Disabled)$/, { timeout: 30_000 });
  const latest = page.getByRole('region', { name: 'Latest backup' });
  await expect(latest.getByRole('row', { name: /warehouse/ })).toContainText('NAS share');
  await expect(protection).toContainText('Backup succeeded');
  await variants(page, 'backup-04-succeeded');
  await wideVariants(page, 'backup-04-succeeded');

  await page.getByRole('link', { name: 'Backups', exact: true }).click();
  await expect(page).toHaveURL(/\/sources\/warehouse\/backups$/);
  const list = page.getByRole('region', { name: 'Backups' });
  await expect(list.getByRole('row', { name: /warehouse/ }).first()).toContainText('Stored');
  await expect(list).toContainText('NAS share: stored');
  await checkChoices(page, 'the backups of a source');
  await variants(page, 'backup-05-list');
  await list.getByRole('link', { name: /^Run \d+$/ }).first().click();
  await expect(page).toHaveURL(/\/sources\/warehouse\/backups\/runs\/\d+$/);
  await expect(page.getByRole('region', { name: 'Result per database' })).toContainText('warehouse');
  await variants(page, 'backup-06-run');

  await page.goto('/storage-targets/nas-share');
  const held = page.getByRole('region', { name: 'Backups on this target' });
  await expect(held.getByRole('row').filter({ has: page.getByRole('rowheader', { name: 'warehouse', exact: true }) })).toContainText('stored');
  await expect(page.getByRole('main')).toContainText('Used on this target');
  await variants(page, 'backup-07-target');

  const folder = join(home, 'backups', 'nas');
  rmSync(folder, { recursive: true, force: true });
  writeFileSync(folder, 'not a folder');
  await page.goto('/sources/warehouse');
  await backUpNow(page);
  await expect(newestTask(page)).toContainText('Failed: The root folder does not exist.', { timeout: 300_000 });
  await expect(page.locator('.title .state')).toHaveText(/^(Last backup failed|Disabled)$/, { timeout: 30_000 });
  await expect(page.getByRole('region', { name: 'Protection' })).toContainText('Backup failed');
  await expect(page.getByRole('region', { name: 'Latest backup' })).toContainText('The root folder does not exist.');
  await variants(page, 'backup-08-failed');
  await newestTask(page).getByRole('link', { name: /Failed/ }).click();
  await expect(page).toHaveURL(/\/runs\/\d+$/);
  const copies = page.getByRole('region', { name: 'Copies per storage target' });
  await expect(copies).toContainText('The root folder does not exist.');
  await copies.getByRole('button', { name: 'Technical detail' }).first().click();
  await expect(copies.locator('.technical').first()).toContainText('filesystem.root-missing');
  await variants(page, 'backup-09-failed-run');
  rmSync(folder, { force: true });
  mkdirSync(folder, { recursive: true });

  await page.goto('/sources/warehouse');
  await backUpNow(page);
  const running = newestTask(page);
  await running.getByRole('button', { name: 'Cancel', exact: true }).click({ timeout: 30_000 });
  await expect(running.getByRole('alertdialog')).toContainText('Cancel this task?');
  await variants(page, 'backup-10-cancel-confirm');
  await running.getByRole('button', { name: 'Cancel it' }).click();
  await expect(newestTask(page)).toContainText('Cancelled', { timeout: 120_000 });
  await page.goto('/sources/warehouse/backups');
  await expect(page.getByRole('region', { name: 'Backups' })).toContainText('Backup cancelled');
  await variants(page, 'backup-11-cancelled');
  const staging = join(home, 'staging');
  const leftovers = existsSync(staging) ? readdirSync(staging, { recursive: true, withFileTypes: true }).filter((entry) => entry.isFile()) : [];
  expect(leftovers.map((entry) => entry.name)).toEqual([]);
}

async function runJob(page: Page, name: string): Promise<void> {
  await page.getByRole('region', { name: 'Jobs', exact: true }).getByRole('button', { name, exact: true }).click();
  await page.getByRole('button', { name: 'Run this job now' }).click();
  const confirm = page.getByRole('alertdialog').filter({ hasText: 'now anyway?' });
  const started = page.locator('#jobs-run-notice [role=status]');
  await expect(confirm.or(started)).toBeVisible({ timeout: 30_000 });
  if (await confirm.isVisible()) {
    await confirm.getByRole('button', { name: 'Run anyway' }).click();
  }
  await expect(started).toBeVisible({ timeout: 30_000 });
  await expect(newestTask(page)).toContainText(name);
  await expect(newestTask(page)).toContainText('Succeeded', { timeout: 300_000 });
  await expect(started).toContainText(`${name}: Succeeded`, { timeout: 30_000 });
}

function sql(database: string, query: string): string {
  return execFileSync('docker', ['exec', sqlServerContainer, '/opt/mssql-tools18/bin/sqlcmd', '-C', '-b', '-S', 'localhost', '-U', 'sa', '-P', databasePassword, '-d', database, '-h', '-1', '-W', '-Q', `SET NOCOUNT ON; ${query}`], {
    encoding: 'utf8',
    env: { ...process.env, MSYS_NO_PATHCONV: '1' }
  }).trim();
}

function psql(database: string, query: string): string {
  return execFileSync('docker', ['exec', postgresContainer, 'psql', '-U', 'postgres', '-d', database, '-tAc', query], { encoding: 'utf8' }).trim();
}

async function startRestore(page: Page, ready: RegExp, done: string): Promise<void> {
  const start = page.locator('.box').filter({ hasText: '5. Before you start' });
  await expect(start.getByRole('status')).toHaveText(ready, { timeout: 30_000 });
  await start.getByRole('button', { name: 'Start restore' }).click();
  await expect(page.locator('.restore-status')).toContainText(done, { timeout: 300_000 });
}

async function restores(page: Page): Promise<void> {
  if (sqlServerContainer === '' || postgresContainer === '') {
    return;
  }
  sql('Billing', 'CREATE TABLE dbo.Invoices (Id int PRIMARY KEY); INSERT dbo.Invoices VALUES (1);');
  await runJob(page, 'Full backup');
  sql('Billing', 'INSERT dbo.Invoices VALUES (2);');
  await runJob(page, 'Log every 15 minutes');
  await page.waitForTimeout(1500);
  const point = sql('master', 'SELECT CONVERT(varchar(19), SYSUTCDATETIME(), 120);');
  await page.waitForTimeout(1500);
  sql('Billing', 'INSERT dbo.Invoices VALUES (3);');
  await runJob(page, 'Log every 15 minutes');

  await page.goto('/sources/erp-production');
  await page.getByRole('link', { name: 'Restore', exact: true }).click();
  await expect(page).toHaveURL(/\/sources\/erp-production\/restore$/);
  await expect(page.getByRole('heading', { level: 1, name: 'Restore a database' })).toBeVisible();
  await page.locator('#r-db').selectOption('Billing');
  await page.getByRole('radio', { name: 'A point in time' }).check();
  await page.locator('#r-time').fill('2020-01-01 00:00:00');
  await expect(page.locator('.restore .error').first()).toContainText('before the earliest restorable point');
  await page.locator('#r-time').fill(point);
  await page.locator('#r-name').fill('Billing_pit');
  const plan = page.getByRole('region', { name: '2. Backups that will be used' });
  await expect(plan.getByRole('row').filter({ hasText: 'Full' })).toBeVisible({ timeout: 30_000 });
  await expect(plan).toContainText('Log');
  await expect(page.locator('.restore-lanes .lane').filter({ hasText: 'Log' }).getByRole('img')).toHaveAttribute('aria-label', /log backups/);
  await checkChoices(page, 'restore a database');
  await variants(page, 'restore-01-point-in-time');
  await wideVariants(page, 'restore-01-point-in-time');
  await startRestore(page, /^Ready\. Nothing has changed yet\.$/, 'Restore completed.');
  await expect(page.locator('.restore-status')).toContainText('Billing_pit now exists on ERP production');
  expect(sql('Billing_pit', 'SELECT STRING_AGG(CAST(Id AS varchar(10)), \',\') WITHIN GROUP (ORDER BY Id) FROM dbo.Invoices;')).toBe('1,2');
  await variants(page, 'restore-02-completed');

  await page.getByRole('button', { name: 'Start another restore' }).click();
  await page.locator('#r-name').fill('Billing_drill');
  await page.getByRole('switch', { name: /restore drill/ }).check();
  await startRestore(page, /^Ready\./, 'Restore drill completed.');
  await expect(page.locator('.restore-status')).toContainText('the copy was removed afterwards');
  expect(sql('master', "SELECT COUNT(*) FROM sys.databases WHERE name = N'Billing_drill';")).toBe('0');
  await variants(page, 'restore-03-drill');

  await page.goto('/sources/erp-production/restore?database=Ledger');
  await page.getByRole('radio', { name: /Replace the existing database/ }).check();
  await expect(page.locator('#r-confirm')).toBeVisible({ timeout: 30_000 });
  await expect(page.getByRole('button', { name: 'Start restore' })).toBeDisabled();
  await variants(page, 'restore-04-replace-confirm');

  await page.goto('/sources/warehouse');
  await backUpNow(page);
  await expect(newestTask(page)).toContainText('Succeeded', { timeout: 300_000 });
  await page.goto('/sources/warehouse/restore?database=warehouse');
  await expect(page.getByRole('radio', { name: 'A point in time' })).toBeDisabled();
  await expect(page.locator('.restore')).toContainText('can only be restored to the moment of one of its backups');
  await page.locator('#r-name').fill('warehouse_copy');
  await variants(page, 'restore-05-postgresql');
  await startRestore(page, /^Ready\. Nothing has changed yet\.$/, 'Restore completed.');
  expect(psql('warehouse_copy', 'SELECT count(*) FROM facts')).toBe('1500000');

  await page.getByRole('button', { name: 'Start another restore' }).click();
  await page.locator('#r-name').fill('warehouse_cancel');
  const start = page.locator('.box').filter({ hasText: '5. Before you start' });
  await expect(start.getByRole('status').filter({ hasText: /Ready\./ }).first()).toBeVisible({ timeout: 30_000 });
  await start.getByRole('button', { name: 'Start restore' }).click();
  const status = page.locator('.restore-status');
  await expect(status).toContainText('restoring', { timeout: 120_000 });
  await status.getByRole('button', { name: 'Cancel restore' }).click();
  await expect(status).toContainText('Cancel this restore?');
  await variants(page, 'restore-06-cancel-confirm');
  await status.getByRole('button', { name: 'Cancel restore' }).click();
  await expect(status).toContainText('Restore cancelled.', { timeout: 120_000 });
  await expect(status).toContainText('was removed from Warehouse');
  expect(psql('postgres', "SELECT count(*) FROM pg_database WHERE datname = 'warehouse_cancel'")).toBe('0');
  const staging = join(home, 'staging');
  const leftovers = existsSync(staging) ? readdirSync(staging, { recursive: true, withFileTypes: true }).filter((entry) => entry.isFile()) : [];
  expect(leftovers.map((entry) => entry.name)).toEqual([]);
  await variants(page, 'restore-07-cancelled');

  await page.goto('/sources/warehouse/backups');
  const list = page.getByRole('region', { name: 'Restores' });
  await expect(list).toContainText('warehouse_copy');
  await expect(list).toContainText('Cancelled');
  await variants(page, 'restore-08-restores-list');
  await drills(page);
  await page.goto('/sources/erp-production/jobs');
}

async function drills(page: Page): Promise<void> {
  await page.goto('/sources/warehouse/drills');
  const latest = page.getByRole('region', { name: 'Latest drill' });
  const plan = page.getByRole('region', { name: 'Drill plan' });
  await expect(latest).toContainText('No drill has run yet.');
  await expect(plan).toContainText('default, not saved');
  await expect(plan.locator('#d-sel-hint')).toContainText('Next: warehouse, last proven');
  await expect(plan.getByRole('switch', { name: 'Consistency check' })).toBeDisabled();
  await expect(plan.locator('#d-check-hint')).not.toBeEmpty();
  await expect(plan.getByRole('button', { name: 'Save', exact: true })).toBeDisabled();
  await hintBelow(page, '#d-sel', '#d-sel-hint');
  await checkChoices(page, 'the restore drill plan');
  await variants(page, 'drill-01-plan');
  await wideVariants(page, 'drill-01-plan');

  await plan.getByRole('button', { name: 'Run a drill now' }).click();
  await expect(plan.getByRole('button', { name: 'Drill running...' })).toBeDisabled();
  const outcome = plan.locator('.action-result');
  await expect(outcome).toContainText('Drill passed.', { timeout: 300_000 });
  await expect(outcome).toContainText('1 of 1 database was restored, checked and removed.');
  await expect(outcome).toBeFocused();
  expect(psql('postgres', "SELECT count(*) FROM pg_database WHERE datname LIKE '%laganor_drill%'")).toBe('0');
  await expect(latest).toContainText('Passed.');
  await expect(latest.getByRole('row', { name: /warehouse/ })).toContainText('Passed');
  await expect(page.getByRole('region', { name: 'Drill history' }).locator('tbody tr')).toHaveCount(1);
  await variants(page, 'drill-02-passed');

  await latest.getByRole('link', { name: 'Open the report' }).click();
  await expect(page).toHaveURL(/\/sources\/warehouse\/drills\/runs\/\d+$/);
  const report = page.getByRole('region', { name: 'Drill report' });
  await expect(report.locator('tbody tr').first()).toContainText('Copy removed');
  await expect(report).toContainText('warehouse_laganor_drill');
  await expect(report).toContainText('Backups used:');
  const csv = page.waitForEvent('download');
  await report.getByRole('button', { name: 'Download as CSV' }).click();
  expect((await csv).suggestedFilename()).toMatch(/^laganor-drill-warehouse-\d+\.csv$/);
  await variants(page, 'drill-03-report');
  await wideVariants(page, 'drill-03-report');

  await report.getByRole('link', { name: 'All drills' }).click();
  await expect(page).toHaveURL(/\/sources\/warehouse\/drills$/);
  const saved = page.getByRole('region', { name: 'Drill plan' });
  await saved.getByRole('switch', { name: 'Scheduled drill' }).check();
  await page.locator('#d-hours').selectOption('2');
  await expect(saved).toContainText('the unsaved changes do not apply to it');
  await page.getByRole('link', { name: 'Checks', exact: true }).click();
  await expect(page.getByRole('alertdialog')).toContainText('The changes to the drill plan are not saved and will be lost.');
  await page.getByRole('button', { name: 'Stay on this page' }).click();
  await saved.getByRole('button', { name: 'Save', exact: true }).click();
  await expect(saved.locator('.action-result')).toContainText('The drill plan is saved and the scheduled drill is on.');
  await expect(saved).not.toContainText('none scheduled');
  await variants(page, 'drill-04-saved');
  await saved.getByRole('switch', { name: 'Scheduled drill' }).uncheck();
  await saved.getByRole('button', { name: 'Save', exact: true }).click();
  await expect(saved.locator('.action-result')).toContainText('the scheduled drill is off');
}

async function newestWarehouseBackup(page: Page): Promise<{ id: string; keyId: string }> {
  return await page.evaluate(async () => {
    const response = await fetch('/api/v1/catalog/artifacts?sourceId=warehouse&limit=20');
    const body = (await response.json()) as { items: { id: string; keyId: string; unit: string }[] };
    const newest = body.items.find((item) => item.unit === 'warehouse');
    if (newest === undefined) {
      throw new Error('The warehouse source has no backup.');
    }
    return { id: newest.id, keyId: newest.keyId };
  });
}

async function keysAndUsers(page: Page): Promise<void> {
  if (postgresContainer === '') {
    return;
  }
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/sources/warehouse');
  await backUpNow(page);
  await expect(newestTask(page)).toContainText('Succeeded', { timeout: 300_000 });
  const before = await newestWarehouseBackup(page);

  await page.goto('/keys');
  await expect(page.getByRole('heading', { level: 1, name: 'Encryption keys' })).toBeVisible();
  const keys = page.getByRole('region', { name: 'Keys', exact: true });
  await expect(keys.getByRole('row').filter({ hasText: 'Active' })).toHaveCount(1);
  await checkChoices(page, 'the encryption keys');
  await variants(page, 'keys-01-before-rotation');
  await page.getByRole('button', { name: 'Rotate now' }).click();
  await expect(page.getByRole('alertdialog').filter({ hasText: 'Rotate the encryption key now?' })).toBeVisible();
  await page.locator('#k-rotate-confirm').click();
  await expect(keys.getByRole('row').filter({ hasText: 'Retired' }).filter({ hasText: before.keyId.slice(0, 9) })).toContainText('As long as', { timeout: 30_000 });
  await expect(keys.getByRole('row').filter({ hasText: 'Active' })).toContainText('Never exported');
  await variants(page, 'keys-02-rotated');
  await wideVariants(page, 'keys-02-rotated');

  await page.goto(`/sources/warehouse/restore?database=warehouse&backup=${encodeURIComponent(before.id)}`);
  await page.locator('#r-name').fill('warehouse_retired_key');
  await startRestore(page, /^Ready\. Nothing has changed yet\.$/, 'Restore completed.');
  expect(psql('warehouse_retired_key', 'SELECT count(*) FROM facts')).toBe('1500000');

  await page.goto('/sources/warehouse');
  await backUpNow(page);
  await expect(newestTask(page)).toContainText('Succeeded', { timeout: 300_000 });
  const after = await newestWarehouseBackup(page);
  expect(after.keyId).not.toBe(before.keyId);

  await page.goto('/administration/users');
  await expect(page.getByRole('heading', { level: 1, name: 'Users and roles' })).toBeVisible();
  const users = page.getByRole('region', { name: 'Users', exact: true });
  await page.getByRole('button', { name: 'Add user' }).first().click();
  await page.locator('#u-new-name').fill('victor');
  await page.getByRole('radiogroup', { name: 'Role' }).getByText('Viewer', { exact: true }).click();
  await page.locator('#u-new-pw').fill(`${password}-viewer`);
  await page.locator('#u-new-pw2').fill(`${password}-viewer`);
  await checkChoices(page, 'add a user');
  await variants(page, 'users-01-add');
  await page.locator('.box').getByRole('button', { name: 'Add user' }).last().click();
  await expect(users.getByRole('row', { name: /victor/ })).toContainText('Viewer');
  await expect(users).toContainText('The last enabled administrator cannot be disabled, demoted or deleted.');
  await variants(page, 'users-02-list');
  await wideVariants(page, 'users-02-list');

  await page.getByRole('link', { name: /^Sign-in rules/ }).click();
  await expect(page).toHaveURL(/\/administration\/users\/rules$/);
  await checkChoices(page, 'the sign-in rules');
  await variants(page, 'users-03-rules');

  await page.getByRole('link', { name: /^API tokens/ }).click();
  await page.getByRole('button', { name: 'Create API token' }).first().click();
  await page.locator('#t-name').fill('monitoring');
  await page.getByRole('button', { name: 'Create token' }).click();
  const secret = await page.locator('#t-secret').inputValue();
  expect(secret.length).toBeGreaterThan(40);
  await variants(page, 'users-04-token-once');
  const withToken = await page.request.get('/api/v1/sources', { headers: { Authorization: `Bearer ${secret}` } });
  expect(withToken.status()).toBe(200);
  await page.reload();
  await expect(page.locator('#t-secret')).toHaveCount(0);
  await page.getByRole('button', { name: 'Revoke' }).first().click();
  await page.getByRole('alertdialog').getByRole('button').first().click();
  await expect(page.getByRole('main')).toContainText('monitoring was revoked.');
  const revoked = await page.request.get('/api/v1/sources', { headers: { Authorization: `Bearer ${secret}` } });
  expect(revoked.status()).toBe(401);

  await page.getByRole('link', { name: /^Sessions/ }).click();
  await expect(page.getByRole('main')).toContainText('this session');
  await variants(page, 'users-05-sessions');
}

async function auditLog(page: Page): Promise<void> {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/administration/audit');
  await expect(page.getByRole('heading', { level: 1, name: 'Audit log' })).toBeVisible();
  const records = page.getByRole('region', { name: 'Records' });
  await expect(records.locator('tbody tr').first()).toBeVisible();
  await expect(page.locator('.title')).toContainText('records');
  await variants(page, 'audit-01-all');
  await wideVariants(page, 'audit-01-all');

  await page.locator('#a-area').selectOption('setup.');
  await page.getByRole('button', { name: 'Apply the filter' }).click();
  await expect(records.getByRole('row').filter({ hasText: 'setup.completed' })).toContainText('Success');

  await page.locator('#a-area').selectOption('key.');
  await page.getByRole('button', { name: 'Apply the filter' }).click();
  await expect(page.locator('.title')).toContainText('match the filter');
  await expect(records.locator('tbody th[scope=row]').first()).toHaveText(/^key\./);
  for (const action of await records.locator('tbody th[scope=row]').allInnerTexts()) {
    expect(action.startsWith('key.')).toBe(true);
  }
  await records.getByRole('button', { name: 'Show', exact: true }).first().click();
  await expect(records.locator('pre')).toBeVisible();

  await page.locator('#a-from').fill('yesterday');
  await expect(page.getByRole('alert').filter({ hasText: 'Since is not a day or a moment' }).first()).toBeVisible();
  await expect(page.getByRole('button', { name: 'Apply the filter' })).toBeDisabled();
  await page.getByRole('button', { name: 'Clear the filter' }).click();

  const download = page.waitForEvent('download');
  await page.getByRole('button', { name: 'Export as CSV' }).click();
  expect((await download).suggestedFilename()).toMatch(/^laganor-audit-\d{4}-\d{2}-\d{2}\.csv$/);

  await page.getByRole('button', { name: 'Check the chain' }).click();
  await expect(page.getByRole('region', { name: 'Integrity' })).toContainText(/Intact: all [\d,.]+ records checked\./);
  await expect(page.locator('.title .state')).toHaveText('Chain intact');
  await variants(page, 'audit-02-verified');
}

async function notifications(page: Page): Promise<void> {
  const received: { event: string; signature: string; timestamp: string; body: string }[] = [];
  let beats = 0;
  const receiver = createServer((request, response) => {
    if (request.method === 'GET') {
      beats += 1;
      response.statusCode = 200;
      response.end();
      return;
    }
    let body = '';
    request.on('data', (chunk: Buffer) => (body += chunk.toString('utf8')));
    request.on('end', () => {
      received.push({ event: String(request.headers['x-laganor-event'] ?? ''), signature: String(request.headers['x-laganor-signature'] ?? ''), timestamp: String(request.headers['x-laganor-timestamp'] ?? ''), body });
      response.statusCode = 200;
      response.end();
    });
  });
  await new Promise<void>((resolve) => receiver.listen(0, '127.0.0.1', resolve));
  const address = ['http:', '', `127.0.0.1:${(receiver.address() as AddressInfo).port}`, 'hooks', 'e2e-secret-path'].join('/');
  const beatAddress = ['http:', '', `127.0.0.1:${(receiver.address() as AddressInfo).port}`, 'beat', 'e2e-beat-path'].join('/');
  try {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.goto('/administration/notifications');
    const channels = page.getByRole('region', { name: 'Channels' });
    await expect(channels).toContainText('No channel yet. Laganor tells nobody when a backup or a restore fails.');
    await expect(page.getByRole('region', { name: 'Recent messages' })).toContainText('No message has been sent yet.');
    await expect(page.getByRole('treeitem', { name: /Notifications/ })).toContainText('0');
    await variants(page, 'notifications-01-empty');

    await page.getByRole('button', { name: 'Add a channel' }).click();
    await expect(channels.locator('#n-name')).toBeFocused();
    await hintBelow(page, '#n-name', '#n-name + .hint');
    await checkChoices(page, 'add a notification channel by e-mail');
    await variants(page, 'notifications-02-email-form');
    await pick(page, 'Webhook');
    await channels.getByRole('button', { name: 'Add channel' }).click();
    await expect(channels.locator('.error-line')).toHaveText(['Give the channel a name.', 'This value is required.']);
    await expect(channels.locator('#n-name')).toBeFocused();
    await channels.locator('#n-name').fill('Ticket system');
    await channels.locator('#n-secrets-url').fill(address);
    await channels.locator('#n-secrets-signingsecret').fill('e2e-signing-secret-1');
    await channels.getByRole('button', { name: 'Add channel' }).click();
    await expect(channels.locator('.error-line')).toHaveText('This would send data without encryption.');
    await expect(channels.locator('#n-secrets-url')).toBeFocused();
    await channels.getByRole('switch', { name: 'Allow http' }).check();
    await channels.getByRole('switch', { name: 'Backup succeeded' }).check();
    await checkChoices(page, 'add a notification channel by webhook');
    await variants(page, 'notifications-03-webhook-form');
    await channels.getByRole('button', { name: 'Add channel' }).click();
    await expect(channels.getByRole('status').filter({ hasText: 'Channel Ticket system added. Send a test to check that it arrives.' }).first()).toBeVisible();
    const row = channels.getByRole('row', { name: /Ticket system/ });
    await expect(row).toContainText('Webhook');
    await expect(row).toContainText('7 of 8 results');
    await expect(row).toContainText('All sources');
    await expect(row).toContainText('None yet');

    await row.getByRole('button', { name: 'Send a test' }).click();
    await expect(channels.getByRole('status').filter({ hasText: 'The test message was delivered to Ticket system.' }).first()).toBeVisible({ timeout: 30_000 });
    expect(received.map((entry) => entry.event)).toEqual(['test']);
    const first = received[0]!;
    expect(first.signature).toBe(`sha256=${createHmac('sha256', 'e2e-signing-secret-1').update(`${first.timestamp}.${first.body}`).digest('hex')}`);
    expect(JSON.parse(first.body)).toMatchObject({ version: 1, event: 'test', language: 'en' });
    await expect(row).toContainText(/Delivered \d{4}-\d{2}-\d{2} \d{2}:\d{2}/);
    const log = page.getByRole('region', { name: 'Recent messages' });
    await expect(log.getByRole('row', { name: /Ticket system/ })).toContainText('Test message');
    await expect(page.locator('main')).not.toContainText('e2e-secret-path');

    await row.getByRole('button', { name: 'Edit' }).click();
    await expect(channels.locator('#n-secrets-url')).toHaveValue('');
    await expect(channels.locator('#n-secrets-url-hint')).toHaveText('Stored in the secret vault. Leave empty to keep it.');
    await expect(channels.getByRole('radio', { name: 'Webhook' })).toHaveCount(0);
    await variants(page, 'notifications-04-edit');
    await channels.locator('#n-name').fill('Ticket desk');
    await channels.getByRole('button', { name: 'Save changes' }).click();
    await expect(channels.getByRole('status').filter({ hasText: 'Channel Ticket desk saved.' }).first()).toBeVisible();
    const renamed = channels.getByRole('row', { name: /Ticket desk/ });

    if (postgresPort !== '') {
      await page.goto('/sources/warehouse');
      await backUpNow(page);
      await expect(newestTask(page)).toContainText('Succeeded', { timeout: 300_000 });
      await expect.poll(() => received.map((entry) => entry.event), { timeout: 30_000 }).toEqual(['test', 'backup.succeeded']);
      const result = JSON.parse(received[1]!.body);
      expect(result).toMatchObject({ event: 'backup.succeeded', source: { id: 'warehouse' }, startedBy: 'admin', trigger: 'manual' });
      await page.goto('/sources/warehouse/restore');
      await expect(page.getByRole('region', { name: /Options/ })).toContainText('The result goes to: Ticket desk.');
      await page.goto('/administration/notifications');
      await expect(page.getByRole('region', { name: 'Recent messages' }).getByRole('row', { name: /Backup succeeded/ })).toContainText('Warehouse');
    }

    const heartbeat = page.getByRole('region', { name: 'External heartbeat' });
    await expect(heartbeat.locator('.f')).toContainText('Off');
    await expect(heartbeat).toContainText('No address stored');
    await expect(heartbeat).toContainText('None yet');
    await heartbeat.getByRole('switch', { name: 'Send the heartbeat' }).check();
    await heartbeat.getByRole('button', { name: 'Save', exact: true }).click();
    await expect(heartbeat.locator('.error-line')).toHaveText('Type the address before switching the heartbeat on.');
    await expect(heartbeat.locator('#hb-address')).toBeFocused();
    await hintBelow(page, '#hb-interval', '#hb-interval + .hint');
    await heartbeat.locator('#hb-address').fill(beatAddress);
    await heartbeat.getByRole('button', { name: 'Save', exact: true }).click();
    await expect(heartbeat.locator('.error-line')).toContainText('This address is not encrypted.');
    await heartbeat.getByRole('switch', { name: 'Unencrypted address' }).check();
    await heartbeat.getByRole('button', { name: 'Save', exact: true }).click();
    await expect(heartbeat.getByRole('status').filter({ hasText: 'The heartbeat settings were saved.' }).first()).toBeVisible();
    await expect(heartbeat.locator('#hb-address')).toHaveValue('');
    await expect.poll(() => beats, { timeout: 60_000 }).toBeGreaterThan(0);
    await expect(heartbeat).toContainText('The receiver accepted the last request', { timeout: 60_000 });
    await expect(heartbeat).toContainText('127.0.0.1');
    await expect(heartbeat).not.toContainText('e2e-beat-path');
    await variants(page, 'notifications-04-heartbeat');
    const before = beats;
    await heartbeat.getByRole('button', { name: 'Send one now' }).click();
    await expect(heartbeat.getByRole('status').filter({ hasText: '127.0.0.1 accepted the request.' }).first()).toBeVisible();
    expect(beats).toBeGreaterThan(before);
    await heartbeat.getByRole('button', { name: 'Remove the address' }).click();
    await heartbeat.getByRole('alertdialog').getByRole('button', { name: 'Remove the address' }).click();
    await expect(heartbeat.getByRole('status').filter({ hasText: 'The address was removed.' }).first()).toBeVisible();
    await expect(heartbeat).toContainText('Switched on, but no address is stored');

    receiver.close();
    await renamed.getByRole('button', { name: 'Send a test' }).click();
    await expect(channels.getByRole('alert').filter({ hasText: 'The test message to Ticket desk failed: The receiver could not be reached.' }).first()).toBeVisible({ timeout: 60_000 });
    await expect(renamed.locator('td.tx-bad')).toContainText('The receiver could not be reached.');
    await expect(page.getByRole('treeitem', { name: /Notifications/ })).toContainText('Warning');
    await expect(page.locator('.title .state')).toHaveText('Last message of 1 channel failed');
    await variants(page, 'notifications-05-failed');
    await wideVariants(page, 'notifications-05-failed');
    await page.goto('/administration/system');
    await expect(page.getByRole('region', { name: 'General' })).toContainText('Ticket desk: failed');
    if (sqlServerContainer !== '') {
      await expect(page.getByRole('region', { name: 'Scheduled jobs' }).getByRole('row', { name: /Six-hourly differential/ })).toBeVisible();
    }
    await page.goto('/administration/notifications');

    await channels.getByRole('switch', { name: 'Channel Ticket desk is on' }).uncheck();
    await expect(channels.getByRole('status').filter({ hasText: 'Channel Ticket desk switched off.' }).first()).toBeVisible();
    await expect(page.getByRole('treeitem', { name: /Notifications/ })).toContainText('1');
    await channels.getByRole('row', { name: /Ticket desk/ }).getByRole('button', { name: 'Delete' }).click();
    const confirm = channels.getByRole('alertdialog');
    await expect(confirm).toContainText('Delete the channel Ticket desk?');
    await confirm.getByRole('button', { name: 'Delete channel' }).click();
    await expect(channels.getByRole('status').filter({ hasText: 'Channel Ticket desk deleted.' }).first()).toBeVisible();
    await expect(channels).toContainText('No channel yet.');
    await page.goto('/administration/audit');
    await expect(page.locator('main')).toContainText('notification-channel.deleted', { timeout: 30_000 });
    await expect(page.locator('main')).not.toContainText('e2e-secret-path');
    await expect(page.locator('main')).toContainText('heartbeat.address-set');
    await expect(page.locator('main')).not.toContainText('e2e-beat-path');
  } finally {
    receiver.close();
  }
}

async function saveDownload(page: Page, click: () => Promise<void>, prefix: string): Promise<{ name: string; path: string }> {
  const download = page.waitForEvent('download');
  await click();
  const file = await download;
  const path = join(tmpdir(), `${prefix}-${Date.now()}-${file.suggestedFilename()}`);
  await file.saveAs(path);
  return { name: file.suggestedFilename(), path };
}

function secretFor(type: string, label: string): string {
  if (type === 'Source' && label === 'Database password') {
    return databasePassword;
  }
  if (type === 'Storage target' && /secret access key/i.test(label)) {
    return s3SecretKey;
  }
  if (type === 'Storage target' && /^password$/i.test(label)) {
    return sftpPassword;
  }
  throw new Error(`The recovery drill does not know the secret ${label} of a ${type}.`);
}

async function recoveryDrill(page: Page): Promise<void> {
  expect(recoveryUrl, 'the e2e script starts a second, clean laganord for the recovery drill').not.toBe('');
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/administration/system');
  const recovery = page.getByRole('region', { name: 'Recovery of this installation' });
  await expect(recovery.locator('h2')).toContainText('complete');
  await expect(recovery.locator('dt[aria-current="step"]')).toHaveCount(0);
  await expect(recovery).toContainText('keys, one of them active.');
  await expect(recovery).toContainText(/The catalog knows [\d,.]+ copies\./);
  await checkChoices(page, 'system');
  await variants(page, 'system-01-recovery-complete');
  await wideVariants(page, 'system-01-recovery-complete');

  const transfer = page.getByRole('region', { name: 'Configuration', exact: true });
  const configuration = await saveDownload(page, () => transfer.getByRole('button', { name: 'Export configuration' }).click(), 'laganor-e2e');
  expect(configuration.name).toMatch(/^laganor-configuration-\d{8}-\d{6}\.json$/);
  await expect(transfer.getByRole('status').filter({ hasText: `Downloaded ${configuration.name}.` }).first()).toBeVisible();
  const document = readFileSync(configuration.path, 'utf8');
  const parsed = JSON.parse(document) as { version: number; servers: { id: string }[]; secretNames: string[] };
  expect(parsed.version).toBe(7);
  expect(parsed.servers.length).toBeGreaterThan(0);
  for (const secret of [databasePassword, s3SecretKey, sftpPassword, password].filter((value) => value !== '')) {
    expect(document).not.toContain(secret);
  }

  const support = page.getByRole('region', { name: 'Support bundle' });
  const bundle = await saveDownload(page, () => support.getByRole('button', { name: 'Create and download' }).click(), 'laganor-e2e');
  expect(bundle.name).toMatch(/^laganor-support-\d{8}-\d{6}\.zip$/);
  await expect(support.getByRole('status').filter({ hasText: `Downloaded ${bundle.name}.` }).first()).toBeVisible();
  const zip = readFileSync(bundle.path);
  expect(zip.subarray(0, 2).toString('latin1')).toBe('PK');
  for (const entry of ['manifest.json', 'system.json', 'configuration.json', 'runs.json', 'audit.json', 'logs/laganord-']) {
    expect(zip.includes(Buffer.from(entry)), `the bundle holds ${entry}`).toBe(true);
  }
  rmSync(bundle.path, { force: true });

  const keyList = (await (await page.request.get('/api/v1/keys')).json()) as { id: string; state: string }[];
  const escrows: { id: string; state: string; path: string }[] = [];
  for (const key of keyList) {
    await page.goto(`/keys/${key.id}`);
    await page.getByRole('button', { name: 'Export escrow copy' }).click();
    await page.locator('#k-pp').fill(passphrase);
    await page.locator('#k-pp2').fill(passphrase);
    const escrow = await saveDownload(page, () => page.locator('#k-escrow').getByRole('button', { name: 'Export and download' }).click(), 'laganor-e2e-escrow');
    escrows.push({ id: key.id, state: key.state, path: escrow.path });
  }
  const active = escrows.find((escrow) => escrow.state === 'active');
  expect(active).toBeDefined();

  const context = await page.context().browser()!.newContext({ baseURL: recoveryUrl, ignoreHTTPSErrors: true, viewport: { width: 1440, height: 900 } });
  const problems: string[] = [];
  try {
    const fresh = await context.newPage();
    fresh.on('console', (message: ConsoleMessage) => {
      if ((message.type() === 'error' || message.type() === 'warning') && !message.text().startsWith('Failed to load resource: the server responded with a status of 4')) {
        problems.push(`${message.type()}: ${message.text()}`);
      }
    });
    fresh.on('pageerror', (error) => problems.push(`page error: ${error.message}`));
    const created = await context.request.post('/api/v1/setup', { data: { token: recoveryToken, userName, displayName: 'Recovery administrator', password } });
    expect(created.status()).toBe(201);
    await fresh.goto('/sign-in');
    await fresh.getByLabel('User name').fill(userName);
    await fresh.getByLabel('Password').fill(password);
    await fresh.getByRole('button', { name: 'Sign in' }).click();
    await expect(fresh).toHaveURL(/\/setup\?step=3$/);
    const continueTo = (name: string): Locator => fresh.getByRole('button', { name: `Continue: ${name}` });
    const time = fresh.locator('#step-3');
    await time.getByRole('switch', { name: 'Check the clock of this machine against a time server' }).uncheck();
    await time.getByRole('button', { name: 'Use this time zone' }).click();
    await continueTo('Encryption key').click();
    const key = fresh.locator('#step-4');
    await key.getByText('Import an escrow file', { exact: true }).click();
    const keyChooser = fresh.waitForEvent('filechooser');
    await key.getByRole('button', { name: 'Choose the escrow file' }).click();
    await (await keyChooser).setFiles(active!.path);
    await fresh.locator('#w-key-pp').fill(passphrase);
    await key.getByRole('button', { name: 'Import the key' }).click();
    await expect(key.locator('.value.mono')).toHaveText(active!.id);
    await continueTo('Escrow copy').click();
    const escrowStep = fresh.locator('#step-5');
    if (await continueTo('Console address').isDisabled()) {
      await escrowStep.getByRole('switch', { name: /^Skip for now/ }).check();
    }
    await continueTo('Console address').click();
    await fresh.locator('#step-6').getByRole('button', { name: 'Use these settings' }).click();
    await continueTo('Finish').click();
    await fresh.locator('#step-7').getByRole('button', { name: 'Finish setup' }).click();
    await expect(fresh.getByRole('tree', { name: 'Inventory' })).toBeVisible();

    for (const escrow of escrows.filter((item) => item.state !== 'active')) {
      await fresh.goto('/keys');
      await fresh.getByRole('button', { name: 'Import a key' }).click();
      const chooser = fresh.waitForEvent('filechooser');
      await fresh.locator('#k-import-file').click();
      await (await chooser).setFiles(escrow.path);
      await fresh.locator('#k-import-pp').fill(passphrase);
      await fresh.getByRole('button', { name: 'Import the key' }).click();
      await expect(fresh.getByRole('status').filter({ hasText: 'was imported as a retired key' })).toBeVisible();
    }

    await fresh.goto('/administration/system');
    const steps = fresh.getByRole('region', { name: 'Recovery of this installation' });
    await expect(steps.locator('h2')).toContainText('step 2 of 4');
    await expect(steps.locator('dt[aria-current="step"]')).toContainText('Configuration');
    await expect(steps.getByRole('button', { name: 'Import configuration' })).toBeDisabled();
    await checkChoices(fresh, 'recovery configuration step');
    await variants(fresh, 'system-02-recovery-configuration');
    await wideVariants(fresh, 'system-02-recovery-configuration');
    const configurationChooser = fresh.waitForEvent('filechooser');
    await steps.getByRole('button', { name: 'Choose file' }).click();
    await (await configurationChooser).setFiles(configuration.path);
    await expect(steps).toContainText(`Chosen: ${basename(configuration.path)}`);
    await steps.getByRole('button', { name: 'Import configuration' }).click();
    await expect(steps.getByRole('status').filter({ hasText: new RegExp(`Imported ${parsed.servers.length} source`) }).first()).toBeVisible();
    await expect(steps.locator('dt[aria-current="step"]')).toContainText('Secrets');
    const rows = steps.locator('table.recovery-secrets tbody tr');
    await expect(rows).toHaveCount(parsed.secretNames.length);
    await checkChoices(fresh, 'recovery secrets step');
    await variants(fresh, 'system-03-recovery-secrets');
    await wideVariants(fresh, 'system-03-recovery-secrets');
    for (let remaining = parsed.secretNames.length; remaining > 0; remaining--) {
      const row = rows.first();
      const type = ((await row.locator('td').nth(0).textContent()) ?? '').trim();
      const label = ((await row.locator('td').nth(1).textContent()) ?? '').trim();
      await row.locator('input, textarea').fill(secretFor(type, label));
      await row.getByRole('button', { name: 'Save' }).click();
      await expect(steps.getByRole('status').filter({ hasText: `Saved ${label} of` }).first()).toBeVisible();
      await expect(rows).toHaveCount(remaining - 1);
    }
    await expect(steps.locator('dt[aria-current="step"]')).toContainText('Catalog');
    await expect(steps.locator('table.recovery-targets tbody tr')).toHaveCount((JSON.parse(document) as { storageTargets: unknown[] }).storageTargets.length);
    await checkChoices(fresh, 'recovery catalog step');
    await variants(fresh, 'system-04-recovery-catalog');
    await steps.getByRole('button', { name: 'Rebuild from all storage targets' }).click();
    await expect(steps.getByRole('status').filter({ hasText: /Rebuilt from \d+ storage targets?: [\d,.]+ manifests read/ }).first()).toBeVisible({ timeout: 300_000 });
    await expect(steps.getByRole('alert')).toHaveCount(0);
    await expect(steps.locator('h2')).toContainText('complete');
    await expect(steps).toContainText(/The catalog knows [\d,.]+ copies\./);
    await variants(fresh, 'system-05-recovery-complete');
    if (postgresContainer !== '') {
      await fresh.goto('/sources/warehouse');
      await fresh.getByRole('link', { name: 'Backups', exact: true }).click();
      await expect(fresh.getByRole('region', { name: 'Backups' })).toContainText('Full');
    }
    const violations = await fresh.evaluate(() => window.cspViolations ?? []);
    expect(violations).toEqual([]);
  } finally {
    await context.close();
    for (const escrow of escrows) {
      rmSync(escrow.path, { force: true });
    }
    rmSync(configuration.path, { force: true });
  }
  expect(problems).toEqual([]);
}

async function keycloakSignIn(page: Page, userName: string): Promise<void> {
  await page.getByRole('link', { name: 'Sign in with Corporate Keycloak' }).click();
  await page.locator('#username').fill(userName);
  await page.locator('#password').fill(process.env.LAGANOR_E2E_KEYCLOAK_SECRET!);
  await page.locator('#kc-login').click();
}

async function singleSignOn(page: Page): Promise<void> {
  const issuer = process.env.LAGANOR_E2E_KEYCLOAK_ISSUER;
  test.skip(issuer === undefined, 'Keycloak did not start (Docker is not available).');
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/administration/users/rules');
  const rules = page.getByRole('region', { name: 'Sign-in rules' });
  await expect(rules.getByRole('switch', { name: /Sign in with the company directory/ })).toBeDisabled();
  await expect(rules).toContainText('Set up the company directory first.');
  await rules.getByRole('link', { name: 'Set up the company directory' }).click();
  await expect(page).toHaveURL(/\/administration\/users\/sso$/);

  const box = page.getByRole('region', { name: 'Company directory' });
  await expect(box).toContainText('step 1 of 4');
  await expect(box).toContainText('/api/v1/auth/sso/callback');
  await variants(page, 'sso-01-register');
  await box.getByRole('button', { name: 'Continue: next step' }).click();
  await box.getByLabel('Issuer').fill(issuer!);
  await box.getByLabel('Client ID').fill('laganor-console');
  await box.locator('#sso-secret').fill(process.env.LAGANOR_E2E_KEYCLOAK_SECRET!);
  await expect(box.getByRole('button', { name: 'Save and continue' })).toBeDisabled();
  await box.getByRole('button', { name: 'Test the connection' }).click();
  await expect(box.locator('.action-result')).toContainText('Read.', { timeout: 30_000 });
  await variants(page, 'sso-02-connection');
  await box.getByRole('button', { name: 'Save and continue' }).click();
  await expect(box).toContainText('client laganor-console, client secret stored.');
  await expect(box.getByRole('button', { name: 'Save and continue' })).toBeDisabled();
  await box.getByRole('button', { name: 'Add mapping' }).click();
  await box.getByLabel('Group of row 1').fill('backup-operators');
  await box.getByLabel('Role of row 1').selectOption('operator');
  await checkChoices(page, 'single sign-on people');
  await variants(page, 'sso-03-people');
  await box.getByRole('button', { name: 'Save and continue' }).click();
  await expect(box).toContainText('Roles from the directory groups, 1 mapping.');
  await box.getByLabel('Button text').fill('Corporate Keycloak');
  await box.getByRole('radiogroup', { name: 'Password sign-in' }).getByText('Administrators only').click();
  await box.getByRole('switch', { name: /Sign in with the company directory/ }).check();
  await checkChoices(page, 'single sign-on switch');
  await variants(page, 'sso-04-switch');
  await box.getByRole('button', { name: 'Save', exact: true }).click();
  await expect(box).toContainText('set up');

  await signOut(page);
  await expect(page.getByRole('link', { name: 'Sign in with Corporate Keycloak' })).toBeVisible();
  await expect(page.locator('form')).toContainText('Only administrators sign in with a password');
  await variants(page, 'sso-05-sign-in');
  await keycloakSignIn(page, 'intern');
  await expect(page).toHaveURL(/\/sign-in\?sso-error=sso\.no-role$/);
  await expect(page.getByRole('alert').filter({ hasText: 'None of your groups in the company directory grants a role in Laganor.' }).first()).toBeVisible();
  await variants(page, 'sso-06-refused');
  await page.goto(`${issuer!}/protocol/openid-connect/logout`);
  await page.locator('#kc-logout').click();
  await page.goto('/sign-in?returnTo=%2Foverview%2Fruns');
  await keycloakSignIn(page, 'ayse');
  await expect(page).toHaveURL(/\/overview\/runs$/, { timeout: 30_000 });
  await expect(page.locator('.user')).toContainText('ayse');

  await signOut(page);
  await page.waitForURL((url) => url.origin === new URL(issuer!).origin, { timeout: 30_000 });
  if (await page.locator('#kc-logout').count() > 0) {
    await page.locator('#kc-logout').click();
  }
  await expect(page).toHaveURL(/\/sign-in$/, { timeout: 30_000 });
  await expect(page.getByRole('link', { name: 'Sign in with Corporate Keycloak' })).toBeVisible();
}

async function signOut(page: Page): Promise<void> {
  await page.locator('.user > button').first().click();
  await page.getByRole('menuitem', { name: 'Sign out' }).click();
}

async function secretSources(page: Page): Promise<void> {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/administration/secret-sources');
  await expect(page.getByRole('heading', { level: 1, name: 'Secret sources' })).toBeVisible();
  const sources = page.getByRole('region', { name: 'Secret sources' });
  await expect(sources).toContainText('No secret source is set up.');
  await page.getByRole('button', { name: 'Add secret source' }).click();
  await sources.getByRole('radiogroup', { name: 'Kind' }).getByText('HashiCorp Vault').click();
  await sources.getByLabel('Name', { exact: true }).fill('Corporate vault');
  await sources.getByLabel('Address', { exact: true }).fill('http:' + '/' + '/127.0.0.1:1');
  await sources.getByRole('textbox', { name: 'Token', exact: true }).fill('e2e-token-not-real');
  await sources.getByLabel('Path or name of the secret').fill('apps/erp/database');
  await sources.getByLabel('Field', { exact: true }).fill('password');
  await sources.getByRole('button', { name: 'Read now' }).click();
  await expect(sources.locator('.read-result.failed')).toContainText('Not read:', { timeout: 60_000 });
  await expect(sources.locator('.read-result.failed')).toContainText('cannot be reached');
  await checkChoices(page, 'add a secret source');
  await variants(page, 'secret-01-form');
  await sources.getByRole('button', { name: 'Add source' }).click();
  const row = sources.getByRole('row', { name: /Corporate vault/ });
  await expect(row).toContainText('HashiCorp Vault');
  await expect(row).toContainText('Token');
  await expect(page.getByRole('treeitem', { name: /Secret sources/ })).toContainText('1');

  await page.goto('/sources/warehouse/edit');
  const connection = page.getByRole('region', { name: 'Connection' });
  await connection.getByRole('radiogroup', { name: 'Where Password comes from' }).getByText('From a secret source').click();
  await expect(connection.getByRole('combobox', { name: 'Secret source' })).toHaveValue('corporate-vault');
  await variants(page, 'secret-02-choice');
  await connection.getByRole('radiogroup', { name: 'Where Password comes from' }).getByText('Kept by Laganor').click();
  await page.getByRole('button', { name: 'Cancel' }).click();
  const discard = page.getByRole('alertdialog');
  if ((await discard.count()) > 0) {
    await discard.getByRole('button').first().click();
  }

  await page.goto('/administration/secret-sources');
  await sources.getByRole('row', { name: /Corporate vault/ }).getByRole('button', { name: 'Delete' }).click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Delete source' }).click();
  await expect(sources).toContainText('Corporate vault was deleted.');
  await expect(sources).toContainText('No secret source is set up.');
}

async function editing(page: Page): Promise<void> {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/storage-targets/nas-share');
  await page.getByRole('link', { name: 'Edit', exact: true }).click();
  await expect(page).toHaveURL(/\/storage-targets\/nas-share\/edit\?step=7$/);
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Edit NAS share');
  await expect(wizardCard(page).locator('h2').first()).toHaveText('Checks and save');
  await goToStep(page, 'Kind and name');
  await expect(page.locator('#t-id')).toHaveValue('nas-share');
  await expect(page.locator('#t-id')).toHaveAttribute('readonly', '');
  await expect(page.getByRole('radio', { name: /^S3 compatible/, includeHidden: true })).toBeDisabled();
  await expect(page.getByRole('radio', { name: /^Folder or network share/, includeHidden: true })).toBeChecked();
  await expect(wizardCard(page)).toContainText('The kind of a saved storage target cannot be changed.');
  await page.locator('#t-name').fill('NAS share primary');
  const checks = await runTargetChecks(page);
  await expect(checks.getByRole('row', { name: /Existing backups/ })).toContainText('Passed');
  await expect(checks.getByRole('row', { name: /Existing backups/ })).toContainText(/of [0-9]+ checked backups found/);
  const acknowledge = checks.getByRole('switch', { name: /I have read the warning/ });
  if ((await acknowledge.count()) > 0) {
    await acknowledge.check();
  }
  await checkChoices(page, 'edit a storage target');
  await variants(page, 'edit-01-target');
  await wideVariants(page, 'edit-01-target');
  await page.locator('.wizard-card-foot').getByRole('button', { name: 'Save changes' }).click();
  await expect(page).toHaveURL(/\/storage-targets\/nas-share$/);
  await expect(page.getByRole('heading', { level: 1, name: 'NAS share primary' })).toBeVisible();

  const actions = page.getByRole('button', { name: 'Actions' });
  await actions.click();
  await expect(page.getByRole('menu', { name: 'Actions' })).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(page.getByRole('menu', { name: 'Actions' })).toHaveCount(0);
  await expect(actions).toBeFocused();
  await actions.click();
  await page.getByRole('menuitem', { name: 'Switch off' }).click();
  await expect(page.locator('.title .state')).toHaveText('Disabled');
  await actions.click();
  await page.getByRole('menuitem', { name: 'Switch on' }).click();
  await expect(page.locator('.title .state')).not.toHaveText('Disabled');
  await actions.click();
  await page.getByRole('menuitem', { name: 'Delete storage target' }).click();
  const question = page.getByRole('alertdialog');
  await expect(question).toContainText('Delete the storage target NAS share primary?');
  await question.getByRole('button', { name: 'Delete storage target' }).click();
  await expect(question).toContainText('NAS share primary still holds backups.');
  await variants(page, 'edit-02-target-delete-has-copies');
  await question.getByRole('button', { name: 'Keep it' }).click();
  await expect(page.getByRole('alertdialog')).toHaveCount(0);
  await expect(page.getByRole('heading', { level: 1, name: 'NAS share primary' })).toBeVisible();

  if (postgresContainer === '') {
    return;
  }
  await page.goto('/sources/warehouse');
  await page.getByRole('link', { name: 'Edit', exact: true }).click();
  await expect(page).toHaveURL(/\/sources\/warehouse\/edit$/);
  await expect(page.getByRole('heading', { level: 1 })).toHaveText('Edit Warehouse');
  await expect(page.locator('#s-id')).toHaveValue('warehouse');
  await expect(page.locator('#s-pw')).toHaveAttribute('placeholder', 'Stored; leave empty to keep it');
  await page.locator('#s-name').fill('Warehouse DW');
  await page.locator('#s-pw').fill(databasePassword);
  const sourceChecks = page.getByRole('region', { name: 'Checks' });
  await runChecks(page);
  await acknowledgeAll(page);
  await expect(sourceChecks.getByRole('button', { name: /^Acknowledge / })).toHaveCount(0);
  await expect(page.locator('#s-pw')).toHaveAttribute('placeholder', 'Kept in the vault for this draft');
  await checkChoices(page, 'edit a source');
  await variants(page, 'edit-03-source');
  await wideVariants(page, 'edit-03-source');
  await sourceChecks.getByRole('button', { name: 'Save changes' }).click();
  await expect(page).toHaveURL(/\/sources\/warehouse$/);
  await expect(page.getByRole('heading', { level: 1, name: 'Warehouse DW' })).toBeVisible();
  await expect(page.getByRole('tree', { name: 'Inventory' }).getByRole('treeitem', { name: /Warehouse DW/ })).toBeVisible();
  await page.goto('/administration/audit');
  await expect(page.locator('main')).toContainText('source.updated', { timeout: 30_000 });
  await expect(page.locator('main')).not.toContainText(databasePassword);
}

async function directWrite(page: Page): Promise<void> {
  const created = await page.evaluate(async () => {
    const me = await (await fetch('/api/v1/auth/me')).json();
    const headers = { 'Content-Type': 'application/json', 'X-CSRF-Token': me.csrfToken };
    const response = await fetch('/api/v1/storage-targets', {
      method: 'POST',
      headers,
      body: JSON.stringify({
        id: 'direct-s3',
        name: 'Direct S3',
        kind: 's3',
        settings: { endpoint: 'https:' + '/' + '/s3.direct.example.test', bucket: 'erp-direct', accessKeyId: 'AKIADIRECT', region: 'us-east-1' },
        secrets: { 'secret-access-key': 'direct-' + Math.random().toString(36).slice(2) }
      })
    });
    return response.status;
  });
  expect(created).toBe(201);

  await page.goto('/sources/erp-production');
  const box = page.getByRole('region', { name: 'Direct write to storage' });
  await expect(box).toContainText('Off. Laganor takes every backup itself');
  await box.getByRole('button', { name: 'Set up direct writing' }).click();
  await expect(box).toContainText('Step 1 of 3: what you give up');
  await expect(box.getByRole('button', { name: 'Next' })).toBeDisabled();
  await expect(box).toContainText('Accept every point to go on; 6 left.');
  await variants(page, 'direct-01-risks', box);
  for (const toggle of await box.getByRole('switch', { name: 'I accept this for my organisation' }).all()) {
    await toggle.check();
  }
  await box.getByRole('button', { name: 'Next' }).click();
  await expect(box).toContainText('Step 2 of 3: where SQL Server writes');
  await box.getByRole('combobox', { name: 'Storage target' }).selectOption({ label: 'Direct S3' });
  await expect(box.getByRole('combobox', { name: 'Storage target' }).locator('option', { hasText: 'Offsite S3' })).toHaveCount(0);
  await hintBelow(page, '#dw-key', '#dw-key-hint');
  await hintBelow(page, '#dw-target', '#dw-target-hint');
  await variants(page, 'direct-02-target', box);
  await box.getByRole('button', { name: 'Next' }).click();
  await expect(box).toContainText('None. The backups are readable by anyone who can read the bucket.');
  const turnOn = box.getByRole('button', { name: 'Turn on direct writing' });
  await expect(turnOn).toBeDisabled();
  await box.getByRole('textbox', { name: 'Type the source name' }).pressSequentially('ERP productio');
  await expect(box).toContainText('The typed name does not match the source name yet.');
  await expect(turnOn).toBeDisabled();
  await box.getByRole('textbox', { name: 'Type the source name' }).pressSequentially('n');
  await expect(turnOn).toBeEnabled();
  await variants(page, 'direct-03-confirm', box);
  await turnOn.click();
  await expect(box).toContainText('Direct writing is on. SQL Server writes the backups of this source straight to storage, without any encryption.');
  await expect(box).toContainText('admin, ');
  await expect(page.getByRole('region', { name: 'Protection' })).toContainText('Not encrypted by Laganor (direct write to storage)');
  await variants(page, 'direct-04-on');
  await wideVariants(page, 'direct-04-on');

  await page.goto('/sources/erp-production/databases');
  await expect(page.getByRole('alert').filter({ hasText: 'Backups of this source are not encrypted by Laganor' })).toBeVisible();
  await page.goto('/administration/audit');
  await expect(page.getByRole('main')).toContainText('source.direct-write-enabled');

  await page.goto('/sources/erp-production');
  await box.getByRole('button', { name: 'Turn off direct writing' }).click();
  await expect(box).toContainText('Direct writing is off');
  await expect(page.getByRole('alert').filter({ hasText: 'Backups of this source are not encrypted by Laganor' })).toHaveCount(0);
  await expect(page.getByRole('region', { name: 'Protection' })).not.toContainText('direct write to storage');

  const removed = await page.evaluate(async () => {
    const me = await (await fetch('/api/v1/auth/me')).json();
    const target = await fetch('/api/v1/storage-targets/direct-s3');
    const response = await fetch('/api/v1/storage-targets/direct-s3', { method: 'DELETE', headers: { 'X-CSRF-Token': me.csrfToken, 'If-Match': target.headers.get('etag') ?? '' } });
    return response.status;
  });
  expect(removed).toBe(204);
}

async function overview(page: Page): Promise<void> {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  const glance = page.getByRole('region', { name: 'At a glance' });
  await expect(glance).toContainText(/of \d+ runs/, { timeout: 30_000 });
  await expect(glance).toContainText('Longest measured restore');
  await expect(glance).not.toContainText('Not known');
  await variants(page, 'overview-01-summary');
  await wideVariants(page, 'overview-01-summary');

  await page.getByRole('link', { name: 'Runs', exact: true }).click();
  await expect(page).toHaveURL(/\/overview\/runs$/);
  const runs = page.getByRole('region', { name: 'Runs per day' });
  await expect(runs.getByRole('row')).toHaveCount(15);
  await expect(runs).toContainText('Average duration');
  await variants(page, 'overview-02-runs');

  await page.getByRole('link', { name: 'Restore readiness', exact: true }).click();
  await expect(page.getByRole('region', { name: 'Restore readiness' }).getByRole('row', { name: /ERP production/ })).toContainText(/Succeeded|Completed with errors|Failed|Cancelled/);
  await page.getByRole('link', { name: 'Storage', exact: true }).click();
  await expect(page.getByRole('region', { name: 'Storage targets' })).toContainText('Locked against deletion');
  await variants(page, 'overview-03-storage');
  await page.getByRole('link', { name: 'Security', exact: true }).click();
  await expect(page.getByRole('region', { name: 'Encryption' })).toContainText('Checked only on request.');
  await page.getByRole('link', { name: 'System', exact: true }).click();
  await expect(page.getByRole('region', { name: 'System' })).toContainText('Uptime');
}

async function catalog(page: Page): Promise<void> {
  if (postgresContainer === '') {
    return;
  }
  await page.setViewportSize({ width: 1440, height: 900 });
  const archive = join(home, 'backups', 'archive');
  mkdirSync(archive, { recursive: true });
  await page.goto('/add-target');
  await page.locator('#t-name').fill('Copy archive');
  await nextStep(page, 'Connection');
  await page.locator('#t-f-root').fill(archive);
  await nextStep(page, 'Test');
  await testTarget(page, /Wrote, read back and deleted a 1\sMiB test object in/);
  await acknowledgeWarnings(await runTargetChecks(page));
  await saveTarget(page, 'copy-archive', 'Copy archive');
  await page.goto('/sources/warehouse/backups');
  const box = page.getByRole('region', { name: 'Catalog' });
  await box.locator('#c-taken').selectOption('all');
  await box.locator('#c-unit').selectOption('warehouse');
  await box.getByRole('button', { name: 'Find' }).click();
  await expect(box.locator('tbody tr').first()).toContainText('warehouse');
  for (const unit of await box.locator('tbody th[scope=row]').allInnerTexts()) {
    expect(unit).toBe('warehouse');
  }
  await box.locator('#c-kind').selectOption('full');
  await box.getByRole('button', { name: 'Find' }).click();
  await expect(box.locator('tbody tr').first()).toContainText('Full');
  await checkChoices(page, 'the catalog of a source');
  await variants(page, 'catalog-01-list');
  await wideVariants(page, 'catalog-01-list');

  await box.locator('tbody tr').filter({ hasText: 'Stored' }).first().getByRole('button').click();
  const selected = page.getByRole('region', { name: 'Selected backup' });
  await expect(selected).toContainText('Checksum of the content');
  await expect(selected).toContainText('AES-256-GCM, key');
  await expect(selected.getByRole('link', { name: /^Run \d+$/ })).toBeVisible();
  await expect(selected).toContainText('No stored backup depends on it.');
  await expect(selected).toContainText('NAS share:');
  await variants(page, 'catalog-02-selected');
  await selected.getByRole('button', { name: 'Verify now' }).click();
  await expect(selected.getByRole('status').filter({ hasText: 'checksum' }).first()).toBeVisible({ timeout: 120_000 });
  await selected.getByRole('button', { name: 'Copy to another target' }).click();
  await expect(selected.locator('#c-copy-target option')).toContainText(['Copy archive']);
  await selected.locator('#c-copy-target').selectOption('copy-archive');
  await hintBelow(page, '#c-copy-target', '#c-copy-hint');
  await variants(page, 'catalog-02b-copy');
  await selected.getByRole('button', { name: 'Copy', exact: true }).click();
  await expect(selected.getByRole('status').filter({ hasText: 'was copied to Copy archive' }).first()).toBeVisible({ timeout: 180_000 });
  await expect(selected.getByRole('row', { name: /Copy archive/ })).toContainText('Stored');
  const decrypted = page.waitForEvent('download', { timeout: 180_000 });
  await selected.getByRole('button', { name: 'Download decrypted' }).click();
  const file = await decrypted;
  expect(file.suggestedFilename()).toMatch(/warehouse/);
  expect(await file.failure()).toBeNull();
  await expect(selected.getByRole('status').filter({ hasText: 'The download of' }).first()).toBeVisible();
  await selected.getByRole('switch', { name: 'Keep until I release it' }).check();
  await expect(selected.getByRole('status').filter({ hasText: 'The backup is held now.' }).first()).toBeVisible();
  await expect(selected.getByRole('button', { name: 'Delete', exact: true })).toBeDisabled();
  await expect(selected).toContainText('Delete is unavailable: the backup is held.');
  await variants(page, 'catalog-03-held');
  await selected.getByRole('switch', { name: 'Keep until I release it' }).uncheck();
  await expect(selected.getByRole('status').filter({ hasText: 'The hold was released.' }).first()).toBeVisible();
  await selected.getByRole('button', { name: 'Delete', exact: true }).click();
  await expect(selected.getByRole('alertdialog')).toContainText('This cannot be undone.');
  await selected.getByRole('button', { name: 'Delete the backup' }).click();
  await expect(selected.locator('.action-result')).toContainText(/was deleted\.|newest successful backup/, { timeout: 30_000 });
  await expect(selected.locator('.action-result')).toBeFocused();

  await box.getByRole('button', { name: 'Columns' }).click();
  await box.getByRole('switch', { name: 'Key', exact: true }).uncheck();
  await expect(box.locator('thead th').filter({ hasText: /^Key$/ })).toHaveCount(0);
  await page.reload();
  await expect(page.getByRole('region', { name: 'Catalog' }).locator('thead th').filter({ hasText: /^Key$/ })).toHaveCount(0);
  await page.evaluate(() => localStorage.removeItem('laganor.catalog.columns'));
}

async function jobs(page: Page): Promise<void> {
  if (sqlServerPort === '') {
    return;
  }
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/sources/erp-production');
  await page.getByRole('link', { name: 'Jobs (1)' }).click();
  await expect(page).toHaveURL(/\/sources\/erp-production\/jobs$/);
  const table = page.getByRole('region', { name: 'Jobs', exact: true });
  await expect(table.getByRole('row', { name: /Full backup/ })).toContainText('Every day at 03:00');
  await expect(table).toContainText('A job decides which type of backup runs when.');
  await expect(table).toContainText('A log job every 15 minutes would bring that down to 15\u00a0min for 3 of 4 databases');
  await expect(page.getByRole('region', { name: 'A week of this schedule' })).toContainText('when it ends is not known yet');
  await expect(page.getByRole('region', { name: 'What the job gives you' })).toContainText('No unsaved changes.');
  await variants(page, 'jobs-01-first-use');
  await wideVariants(page, 'jobs-01-first-use');

  await table.getByRole('button', { name: 'Add a differential job' }).click();
  await page.locator('#j-name').fill('Six-hourly differential');
  await expect(table.getByRole('row', { name: /Six-hourly differential/ })).toContainText('new, not saved');
  await expect(table.getByRole('row', { name: /Six-hourly differential/ })).toContainText('Every 6 hours from 00:00');
  const editor = page.getByRole('region', { name: 'Edit job' });
  await expect(editor).toContainText('A copy-only full cannot be the base of a differential backup');
  await editor.getByRole('button', { name: 'Turn off Copy-only on the full job' }).click();
  await expect(editor).not.toContainText('A copy-only full cannot be the base');

  await table.getByRole('button', { name: 'Add job' }).click();
  await expect(editor.getByRole('radio', { name: 'Log', includeHidden: true })).toBeChecked();
  await page.locator('#j-name').fill('Log every 15 minutes');
  await expect(editor).toContainText('Left out: Archive2019.');
  await page.locator('#j-at').fill('25:00');
  await expect(editor).toContainText('Enter the time as HH:mm');
  await expect(editor).toContainText('Fix the schedule to see the next runs.');
  await page.getByRole('button', { name: 'Save changes' }).click();
  await expect(page.getByRole('alert').filter({ hasText: /fix the marked fields first/i }).first()).toBeVisible();
  await page.locator('#j-at').fill('00:00');
  await expect(editor).toContainText(/(Mon|Tue|Wed|Thu|Fri|Sat|Sun) \d\d-\d\d \d\d:(00|15|30|45), /);
  await expect(editor).toContainText('calculated for the schedule on the screen; not saved yet');

  const give = page.getByRole('region', { name: 'What the 3 jobs give you' });
  await give.getByRole('button', { name: 'Set an objective' }).click();
  await page.locator('#j-loss').fill('15');
  await page.locator('#j-downtime').fill('60');
  await give.getByRole('button', { name: 'Done' }).click();
  await expect(give).toContainText('Lose at most 15\u00a0min of data, be back within 1\u00a0h');
  await expect(give).toContainText('for Archive2019: The database uses the simple recovery model', { timeout: 15_000 });
  await expect(give).toContainText('Not saved yet:');
  await checkChoices(page, 'the jobs of a source');
  await variants(page, 'jobs-02-edited');
  await wideVariants(page, 'jobs-02-edited');

  await page.getByRole('button', { name: 'Save changes' }).click();
  await expect(give).toContainText('Everything on this page is stored.');
  await expect(page.getByRole('link', { name: 'Jobs (3)' })).toBeVisible();
  await expect(table.getByRole('row', { name: /Log every 15 minutes/ })).not.toContainText('not saved');

  await runJob(page, 'Full backup');
  await runJob(page, 'Six-hourly differential');
  await expect(table.getByRole('row', { name: /Six-hourly differential/ })).not.toContainText('A full backup was taken instead for 4 of 4 databases');
  await runJob(page, 'Log every 15 minutes');
  for (const language of [turkish, 'English']) {
    await pick(page, language);
    for (const width of [1280, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      await page.waitForTimeout(300);
      const fits = await page.evaluate(() => {
        const table = document.querySelector('table.jobs');
        const box = table?.closest('.box');
        return table instanceof HTMLElement && box instanceof HTMLElement && table.getBoundingClientRect().right <= box.getBoundingClientRect().right + 1;
      });
      expect(fits, `the jobs table fits its box at ${width} px in ${language}`).toBe(true);
    }
  }
  await expect(table.getByRole('row', { name: /Log every 15 minutes/ })).toContainText('Succeeded');
  await restores(page);
  await page.goto('/sources/erp-production/jobs');
  await expect(page.getByRole('region', { name: 'A week of this schedule' })).toContainText('Full backup ends around');
  await dockAndToolbarsKeepTheirSpace(page);
  await variants(page, 'jobs-03-after-runs');
  await wideVariants(page, 'jobs-03-after-runs');

  await table.getByRole('button', { name: 'Pause all until...' }).click();
  await expect(page.locator('#j-pause-date')).not.toHaveValue('');
  await variants(page, 'jobs-04-pause-form');
  await table.getByRole('button', { name: 'Pause', exact: true }).click();
  await expect(table).toContainText('Scheduled starts of every job are paused until');
  await variants(page, 'jobs-05-paused');
  await table.getByRole('button', { name: 'Resume now' }).click();
  await expect(table).not.toContainText('are paused until');

  await table.getByRole('button', { name: 'Full backup', exact: true }).click();
  await page.locator('#j-name').fill('Nightly full');
  await page.getByRole('link', { name: 'Summary', exact: true }).click();
  const leave = page.getByRole('alertdialog').filter({ hasText: 'Leave without saving?' });
  await expect(leave).toBeVisible();
  await expect(page).toHaveURL(/\/jobs$/);
  await shot(page, 'jobs-06-leave-dark-en');
  await leave.getByRole('button', { name: 'Stay on this page' }).click();
  await give.getByRole('button', { name: 'Discard' }).click();
  await give.getByRole('alertdialog').getByRole('button', { name: 'Discard changes' }).click();
  await expect(table.getByRole('button', { name: 'Full backup', exact: true })).toBeVisible();

  await table.getByRole('button', { name: 'Log every 15 minutes', exact: true }).click();
  await table.getByRole('button', { name: 'Delete', exact: true }).click();
  const remove = table.getByRole('alertdialog');
  await expect(remove).toContainText('Delete the job \u201cLog every 15 minutes\u201d?');
  await variants(page, 'jobs-07-delete-confirm');
  await remove.getByRole('button', { name: 'Delete job' }).click();
  await expect(table.getByRole('row', { name: /Log every 15 minutes/ })).toHaveCount(0);
  await expect(page.getByRole('link', { name: 'Jobs (2)' })).toBeVisible();

  await page.getByRole('link', { name: 'Backups', exact: true }).click();
  const list = page.getByRole('region', { name: 'Backups' });
  await expect(list).toContainText('Differential');
  await expect(list).toContainText('Log');
}

test('first-time setup wizard, resume, authenticator and second sign-in step', async ({ page }) => {
  test.setTimeout(1_200_000);
  const problems: string[] = [];
  page.on('console', (message: ConsoleMessage) => {
    const expectedRefusal = message.text().startsWith('Failed to load resource: the server responded with a status of 4');
    const provider = process.env.LAGANOR_E2E_KEYCLOAK_ISSUER;
    const external = provider !== undefined && message.location().url.startsWith(new URL(provider).origin);
    if ((message.type() === 'error' || message.type() === 'warning') && !expectedRefusal && !external) {
      problems.push(`${message.type()}: ${message.text()} (${message.location().url})`);
    }
  });
  page.on('pageerror', (error) => problems.push(`page error: ${error.message}`));
  await page.addInitScript(() => {
    window.cspViolations = [];
    window.printCalls = 0;
    window.print = () => {
      window.printCalls = (window.printCalls ?? 0) + 1;
    };
    document.addEventListener('securitypolicyviolation', (event) => {
      window.cspViolations?.push(`${event.violatedDirective} ${event.blockedURI}`);
    });
  });
  await page.route('**/api/v1/system/clock', (route) =>
    route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify({ state: 'disabled', serverUtc: new Date().toISOString(), offsetSeconds: null, checkedUtc: null, server: null, skewThresholdSeconds: 5 })
    })
  );

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/');
  await expect(page).toHaveURL(/\/setup\?step=1$/);
  const heading = page.getByRole('heading', { level: 1 });
  await expect(heading).toHaveText('Check the setup token');
  await expect(page.getByText('Step 1 of 7', { exact: true })).toBeVisible();
  const status = page.getByRole('contentinfo');
  await expect(status).toContainText('Setup mode: only this page is served until an administrator exists');
  await expect(page.getByRole('navigation', { name: 'Setup steps' })).toBeVisible();
  const steps = page.locator('nav.steps');
  await expect(steps).toContainText('Set up Laganor');
  await expect(steps.getByRole('link')).toHaveCount(1);
  await expect(steps.locator('[aria-disabled="true"]')).toHaveCount(6);
  await expect(steps.getByRole('link', { name: /Setup token/ })).toHaveAttribute('aria-current', 'step');
  await expect(page.getByRole('region', { name: 'Setup token' })).toContainText(join(home, 'private', 'setup-token'));
  await expect(page.locator('#step-2')).toBeHidden();
  await expect(page.locator('#w-user')).toBeHidden();
  const continueTo = (name: string): Locator => page.getByRole('button', { name: `Continue: ${name}` });
  const back = page.getByRole('button', { name: 'Back', exact: true });
  const outcome = page.locator('.guide-outcome');
  await expect(continueTo('First administrator')).toBeDisabled();
  await expect(back).toHaveCount(0);
  await steps.locator('[aria-disabled="true"]', { hasText: 'Encryption key' }).click({ force: true });
  await expect(page).toHaveURL(/\/setup\?step=1$/);
  await page.goto('/setup?step=4');
  await expect(heading).toHaveText('Check the setup token');
  await expect(page).toHaveURL(/\/setup\?step=1$/);
  await variants(page, 'guided-01-token-open');
  await page.setViewportSize({ width: 860, height: 900 });
  await expect(steps.locator('.steps-line')).toHaveText('Step 1 of 7 \u00b7 Setup token');
  await expect(steps.locator('ol')).toBeHidden();
  await shot(page, 'guided-01-token-narrow-dark-en');
  await page.setViewportSize({ width: 1440, height: 900 });

  await page.locator('#w-tok').fill('lgs_' + 'A'.repeat(43));
  await expect(page.locator('#w-tok-result')).toContainText('Not accepted');
  await expect(continueTo('First administrator')).toBeDisabled();
  await page.locator('#w-tok').fill(token);
  await expect(page.locator('#w-tok-result')).toContainText('Accepted.');
  await expect(outcome).toHaveText('The setup token was accepted.');
  await expect(outcome).toHaveAttribute('role', 'status');
  await expect(continueTo('First administrator')).toBeEnabled();
  await expect(continueTo('First administrator')).toBeFocused();
  await expect(heading).toHaveText('Check the setup token');
  await expect(steps.getByRole('link', { name: /Setup token/ })).toHaveAttribute('aria-current', 'step');
  await variants(page, 'guided-01-token-done');
  await continueTo('First administrator').click();
  await expect(page).toHaveURL(/\/setup\?step=2$/);
  await expect(heading).toHaveText('Create the first administrator');
  await expect(steps.getByRole('link', { name: /First administrator/ })).toHaveAttribute('aria-current', 'step');
  await back.click();
  await expect(heading).toHaveText('Check the setup token');
  await expect(page.locator('#w-tok')).toHaveValue(token);
  await page.goBack();
  await expect(page).toHaveURL(/\/setup\?step=2$/);
  await expect(heading).toHaveText('Create the first administrator');
  await page.goForward();
  await expect(heading).toHaveText('Check the setup token');
  await continueTo('First administrator').click();
  await expect(heading).toHaveText('Create the first administrator');
  await expect(continueTo('Language and time')).toBeDisabled();
  await variants(page, 'guided-02-administrator-open');
  if (screenshots !== '') {
    await page.setViewportSize({ width: 2552, height: 1308 });
    const column = await page.locator('.guide').boundingBox();
    const pane = await page.locator('main.pane').boundingBox();
    expect(column?.width ?? 0).toBeLessThanOrEqual(768);
    expect(Math.abs((column?.x ?? 0) + (column?.width ?? 0) / 2 - ((pane?.x ?? 0) + (pane?.width ?? 0) / 2))).toBeLessThanOrEqual(2);
    await variants(page, 'guided-02-administrator-open-2552');
    await page.setViewportSize({ width: 1440, height: 900 });
  }

  const admin = page.locator('#step-2');
  await page.locator('#w-name').fill('First administrator');
  await page.locator('#w-pw').fill('Password1234');
  await expect(admin).toContainText('12 characters. At least 12 are needed. It is in the list of known leaked passwords.');
  await page.locator('#w-pw').fill(password);
  await expect(admin).toContainText('20 characters. At least 12 are needed. It is not in the list of known leaked passwords.');
  await page.locator('#w-pw2').fill('something-else-entirely');
  await page.getByRole('button', { name: 'Create administrator' }).click();
  await expect(page.locator('#w-pw2')).toBeFocused();
  await expect(admin).toContainText('The passwords do not match.');
  await page.locator('#w-pw2').fill(password);
  await expect(admin.getByRole('switch', { name: 'Set up the authenticator app right after setup' })).toBeChecked();
  await variants(page, 'wizard-02-administrator-filled');
  await page.getByRole('button', { name: 'Create administrator' }).click();

  await expect(status).toContainText('Setup mode: the console shows only this page until setup is finished');
  await expect(outcome).toHaveText('The administrator admin was created and is signed in; the authenticator app is set up right after setup.');
  await expect(heading).toHaveText('Create the first administrator');
  await expect(continueTo('Language and time')).toBeFocused();
  await expect(page.locator('#w-pw')).toHaveCount(0);
  await expect(steps.getByRole('link', { name: /Language and time/ })).toContainText('open');
  await variants(page, 'guided-02-administrator-done');
  await steps.getByRole('link', { name: /Setup token/ }).click();
  await expect(page.getByRole('region', { name: 'Setup token' })).toContainText('The token was used up');
  await expect(outcome).toHaveText('The setup token was accepted and used up when the administrator was created.');
  await continueTo('First administrator').click();
  await continueTo('Language and time').click();
  await expect(page).toHaveURL(/\/setup\?step=3$/);
  await expect(heading).toHaveText('Choose the language and time zone');
  await expect(continueTo('Encryption key')).toBeDisabled();
  await checkChoices(page, 'wizard language and time');
  await variants(page, 'guided-03-time-open');

  const time = page.locator('#step-3');
  await time.getByRole('radio', { name: turkish }).check();
  await expect(page.locator('html')).toHaveAttribute('lang', 'tr');
  await expect(steps.getByRole('link', { name: /Dil ve saat/ })).toBeVisible();
  await expect(heading).toHaveText('Dili ve saat dilimini se\u00e7in');
  await page.getByRole('region', { name: 'Dil ve saat' }).getByRole('radio', { name: 'English' }).check();
  await expect(page.locator('html')).toHaveAttribute('lang', 'en');
  await expect(page.locator('#w-tz')).not.toBeDisabled();
  await page.locator('#w-tz').selectOption('Europe/Istanbul');
  await expect(page.locator('#w-tz option:checked')).toHaveText(/Europe\/Istanbul, UTC\+03:00/);

  await page.locator('#w-ntp').fill(synchronised);
  await page.unroute('**/api/v1/system/clock');
  await time.getByRole('button', { name: 'Save' }).click();
  await expect(time).toContainText('synchronised, off by');
  await variants(page, 'wizard-03-clock-synchronised', time);
  await page.locator('#w-ntp').fill(skewed);
  await time.getByRole('button', { name: 'Save' }).click();
  await expect(time).toContainText('compared with');
  await shot(page, 'wizard-03-clock-skewed-dark-en', time);
  await page.locator('#w-ntp').fill(silent);
  await time.getByRole('button', { name: 'Save' }).click();
  await expect(time).toContainText('did not answer', { timeout: 15_000 });
  await shot(page, 'wizard-03-clock-unreachable-dark-en', time);
  await time.getByRole('switch', { name: 'Check the clock of this machine against a time server' }).uncheck();
  await expect(time).toContainText('the check against a time server is turned off');
  await shot(page, 'wizard-03-clock-disabled-dark-en', time);
  await time.getByRole('button', { name: 'Use this time zone' }).click();
  await expect(time).toContainText('Schedules are read in Europe/Istanbul');
  await expect(outcome).toHaveText('Schedules are read in Europe/Istanbul.');
  await expect(steps.getByRole('link', { name: /Language and time/ })).toHaveAttribute('aria-current', 'step');
  await expect(continueTo('Encryption key')).toBeFocused();
  await variants(page, 'guided-03-time-done');
  await continueTo('Encryption key').click();
  await expect(steps.getByRole('link', { name: /Encryption key/ })).toHaveAttribute('aria-current', 'step');

  const key = page.locator('#step-4');
  await checkChoices(page, 'wizard encryption key');
  await pick(page, turkish);
  const keyChoice = key.getByRole('radiogroup');
  await expect(keyChoice).toContainText('Emanet kopyas\u0131ndan al');
  expect((await keyChoice.boundingBox())?.height ?? 0).toBeLessThanOrEqual(30);
  await pick(page, 'English');
  await expect(page.locator('html')).toHaveAttribute('lang', 'en');
  await variants(page, 'guided-04-key-open');
  await key.getByRole('button', { name: 'Create the key' }).click();
  await expect(key).toContainText('Kept in');
  await expect(key.locator('.value.mono')).toHaveText(/^[0-9a-f]{4}(-[0-9a-f]{4})+$/);
  const keyId = (await key.locator('.value.mono').textContent()) ?? '';
  await expect(key).toContainText('The vault on this machine, protected by a key from the environment of the service.');
  await expect(outcome).toHaveText(`The encryption key ${keyId} was created and is active.`);
  await expect(continueTo('Escrow copy')).toBeFocused();
  await variants(page, 'guided-04-key-done');
  await continueTo('Escrow copy').click();
  await expect(steps.getByRole('link', { name: /Escrow copy/ })).toHaveAttribute('aria-current', 'step');

  const escrow = page.locator('#step-5');
  await expect(continueTo('Console address')).toBeDisabled();
  await expect(escrow.getByRole('button', { name: 'Choose the exported file' })).toBeDisabled();
  await expect(escrow).toContainText('available after export');
  const chooseBox = await escrow.getByRole('button', { name: 'Choose the exported file' }).boundingBox();
  const afterExportBox = await page.locator('#w-pp-file-state').boundingBox();
  expect(afterExportBox?.y ?? 0).toBeGreaterThanOrEqual((chooseBox?.y ?? 0) + (chooseBox?.height ?? 0) - 1);
  await variants(page, 'guided-05-escrow-open');
  await page.locator('#w-pp').fill('short');
  await escrow.getByRole('button', { name: 'Export escrow file' }).click();
  await expect(page.locator('#w-pp')).toBeFocused();
  await page.locator('#w-pp').fill(passphrase);
  await page.locator('#w-pp2').fill(passphrase);
  await back.click();
  await expect(heading).toHaveText('Create the encryption key');
  await expect(page.locator('#w-pp')).toBeHidden();
  await continueTo('Escrow copy').click();
  await expect(page.locator('#w-pp')).toHaveValue(passphrase);
  await expect(page.locator('#w-pp2')).toHaveValue(passphrase);
  const download = page.waitForEvent('download');
  await escrow.getByRole('button', { name: 'Export escrow file' }).click();
  const file = await download;
  const escrowPath = join(tmpdir(), `laganor-e2e-escrow-${Date.now()}.json`);
  await file.saveAs(escrowPath);
  expect(readFileSync(escrowPath, 'utf8')).toContain('laganor-key-escrow');
  expect(readFileSync(escrowPath, 'utf8')).not.toContain(passphrase);
  await expect(escrow.getByRole('button', { name: 'Choose the exported file' })).toBeEnabled();
  await escrow.getByRole('button', { name: 'Print recovery sheet' }).click();
  await expect.poll(() => page.evaluate(() => window.printCalls ?? 0)).toBe(1);
  await page.emulateMedia({ media: 'print' });
  await expect(page.locator('.print-sheet')).toBeVisible();
  await expect(page.locator('.print-sheet')).toContainText('Laganor recovery sheet');
  await expect(page.locator('.print-sheet')).not.toContainText(passphrase);
  await shot(page, 'recovery-sheet-print-en');
  await pick(page, turkish);
  await expect(page.locator('.print-sheet')).toContainText('Laganor kurtarma sayfas\u0131');
  await shot(page, 'recovery-sheet-print-tr');
  await page.emulateMedia({ media: 'screen' });
  await pick(page, 'English');
  await expect(page.locator('html')).toHaveAttribute('lang', 'en');
  await variants(page, 'wizard-05-escrow-exported');

  await steps.getByRole('link', { name: /First administrator/ }).click();
  await expect(page).toHaveURL(/\/setup\?step=2$/);
  await page.reload();
  await expect(page).toHaveURL(/\/setup\?step=5$/);
  await expect(heading).toHaveText('Keep a copy of the key somewhere else');
  await expect(steps.getByRole('link', { name: /Escrow copy/ })).toHaveAttribute('aria-current', 'step');
  await expect(steps.getByRole('link', { name: /Encryption key/ })).toContainText('done');
  await expect(steps.locator('[aria-disabled="true"]')).toHaveCount(2);
  await shot(page, 'wizard-06-resumed-after-reload-dark-en');

  const chooser = page.waitForEvent('filechooser');
  await escrow.getByRole('button', { name: 'Choose the exported file' }).click();
  await (await chooser).setFiles(escrowPath);
  await page.locator('#w-pp3').fill(passphrase);
  await escrow.getByRole('button', { name: 'Confirm the copy' }).click();
  await expect(escrow).toContainText('The stored copy opens with its passphrase.');
  await expect(outcome).toHaveText(`The escrow copy of ${keyId} was exported and confirmed.`);
  await expect(continueTo('Console address')).toBeFocused();
  writeFileSync(escrowPath, '');
  await variants(page, 'guided-05-escrow-done');
  await continueTo('Console address').click();
  await expect(steps.getByRole('link', { name: /Console address/ })).toHaveAttribute('aria-current', 'step');

  const network = page.locator('#step-6');
  await expect(network).toContainText("Set by the service's environment");
  await expect(network.getByRole('radio', { name: 'Only from this machine' })).toBeDisabled();
  await expect(network.locator('.value.mono.path')).toHaveText(/^([0-9A-F]{2}:){31}[0-9A-F]{2}$/);
  await checkChoices(page, 'wizard console address');
  await variants(page, 'guided-06-network-open');
  await network.getByRole('button', { name: 'Use these settings' }).click();
  await expect(network).toContainText('Saved. The console stays at');
  await expect(outcome).toContainText('The console answers at https:');
  await expect(continueTo('Finish')).toBeFocused();
  await variants(page, 'guided-06-network-done');
  await continueTo('Finish').click();

  const finish = page.locator('#step-7');
  await expect(heading).toHaveText('Check the summary and finish');
  await expect(page.getByRole('button', { name: /^Continue/ })).toHaveCount(0);
  await expect(back).toBeVisible();
  await expect(finish).toContainText('All steps are done.');
  await expect(finish).toContainText('Exported and confirmed');
  await expect(finish).toContainText('Nothing. Laganor does not send usage data and has no licence check.');
  await variants(page, 'guided-07-finish-open');
  await finish.getByRole('button', { name: 'Finish setup' }).click();

  await expect(page).toHaveURL(/\/account\/security\/authenticator$/);
  await expect(page.getByRole('heading', { level: 1, name: 'Set up the authenticator app' })).toBeVisible();
  const secret = (await page.locator('.secret').textContent())?.replace(/\s/g, '') ?? '';
  expect(secret).toMatch(/^[A-Z2-7]{32}$/);
  await expect(page.getByRole('img', { name: 'QR code with the key for the authenticator app' })).toBeVisible();
  expect((await page.locator('main section.box').first().boundingBox())?.width ?? 0).toBeLessThanOrEqual(722);
  await variants(page, 'authenticator-01-scan');
  await page.locator('#enrol-code').fill('000000');
  await page.getByRole('button', { name: 'Confirm', exact: true }).click();
  await expect(page.getByRole('alert')).toBeVisible();
  await page.locator('#enrol-code').fill(totp(secret));
  await page.getByRole('button', { name: 'Confirm', exact: true }).click();
  const codes = page.locator('ol.codes li');
  await expect(codes).toHaveCount(10);
  await variants(page, 'authenticator-02-recovery-codes');

  const tree = page.getByRole('tree', { name: 'Inventory' });
  await expect(tree).toBeVisible();
  await page.getByRole('button', { name: new RegExp(`^${userName}@`) }).click();
  await page.getByRole('menuitem', { name: 'Security' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Security' })).toBeVisible();
  await expect(page.getByRole('region', { name: 'Authenticator app' })).toContainText('On since');
  for (const box of await page.locator('main section.box').all()) {
    expect((await box.boundingBox())?.width ?? 0).toBeLessThanOrEqual(722);
  }
  await checkChoices(page, 'security');
  await variants(page, 'security-page');

  await page.getByRole('button', { name: new RegExp(`^${userName}@`) }).click();
  await page.waitForTimeout(61_000);
  await page.getByRole('menuitem', { name: 'Sign out' }).click();
  await expect(page).toHaveURL(/\/sign-in$/);
  await expect(page.getByRole('heading', { level: 1, name: 'Sign in' })).toBeVisible();
  await cardCentred(page);
  await page.setViewportSize({ width: 1440, height: 900 });
  await variants(page, 'sign-in');
  await wideVariants(page, 'sign-in');
  await page.getByLabel('User name').fill(userName);
  await page.getByLabel('Password').fill(password);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('heading', { level: 1, name: /Second step/ })).toBeVisible();
  await cardCentred(page);
  await page.setViewportSize({ width: 1440, height: 900 });
  await checkChoices(page, 'sign-in second step');
  await variants(page, 'sign-in-second-step');
  await page.getByRole('radio', { name: 'Use a recovery code' }).check();
  await expect(page.locator('#sign-in-code')).toHaveAttribute('autocomplete', 'off');
  await shot(page, 'sign-in-recovery-code-dark-en');
  await page.getByRole('radio', { name: 'Authenticator code' }).check();
  await page.locator('#sign-in-code').fill('000000');
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('alert')).toBeVisible();
  await page.locator('#sign-in-code').fill(totp(secret, 1));
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(tree).toBeVisible();
  await expect(status).toContainText('Role: Administrator');

  await page.getByRole('radio', { name: 'Light' }).check();
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');
  await tree.getByRole('treeitem', { name: /System/ }).click();
  await expect(page).toHaveURL(/\/administration\/system$/);
  await page.reload();
  await expect(page.getByRole('heading', { level: 1, name: 'System' })).toBeVisible();
  await page.getByRole('radio', { name: 'Dark' }).check();

  await addSources(page);
  await addTargets(page);
  await backups(page);
  await jobs(page);
  await keysAndUsers(page);
  await auditLog(page);
  await overview(page);
  await catalog(page);
  await notifications(page);
  await recoveryDrill(page);
  await editing(page);
  await secretSources(page);
  await directWrite(page);
  await singleSignOn(page);

  const violations = await page.evaluate(() => window.cspViolations ?? []);
  expect(violations).toEqual([]);
  expect(problems).toEqual([]);
});
