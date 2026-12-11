import { spawn, spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { chmodSync, createWriteStream, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { request } from 'node:https';
import { createSocket } from 'node:dgram';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { delimiter, dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const repository = join(root, '..', '..');
const serverProject = join(repository, 'src', 'Laganor.Server', 'Laganor.Server.csproj');
const serverAssembly = join(repository, 'src', 'Laganor.Server', 'bin', 'Release', 'net11.0', 'laganord.dll');
const sleep = (milliseconds) => new Promise((resolve) => setTimeout(resolve, milliseconds));
const pause = (milliseconds) => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, milliseconds);

function freePort() {
  return new Promise((resolve, reject) => {
    const server = createServer();
    server.once('error', reject);
    server.listen(0, '127.0.0.1', () => {
      const { port } = server.address();
      server.close(() => resolve(port));
    });
  });
}

function healthy(port) {
  return new Promise((resolve) => {
    const call = request({ host: '127.0.0.1', port, path: '/healthz', method: 'GET', rejectUnauthorized: false, timeout: 2000 }, (response) => {
      response.resume();
      resolve(response.statusCode === 200);
    });
    call.on('error', () => resolve(false));
    call.on('timeout', () => {
      call.destroy();
      resolve(false);
    });
    call.end();
  });
}

const ntpEpochOffset = 2208988800;

function writeTimestamp(buffer, offset, milliseconds) {
  const seconds = Math.floor(milliseconds / 1000) + ntpEpochOffset;
  const fraction = Math.floor(((milliseconds % 1000) / 1000) * 0x100000000);
  buffer.writeUInt32BE(seconds >>> 0, offset);
  buffer.writeUInt32BE(fraction >>> 0, offset + 4);
}

function timeServer(offsetSeconds, answer) {
  return new Promise((resolve) => {
    const socket = createSocket('udp4');
    socket.on('message', (message, remote) => {
      if (!answer || message.length < 48) {
        return;
      }
      const reply = Buffer.alloc(48);
      reply[0] = (4 << 3) | 4;
      reply[1] = 2;
      message.copy(reply, 24, 40, 48);
      const now = Date.now() + offsetSeconds * 1000;
      writeTimestamp(reply, 32, now);
      writeTimestamp(reply, 40, now);
      socket.send(reply, remote.port, remote.address);
    });
    socket.bind(0, '127.0.0.1', () => resolve(socket));
  });
}

function runAsync(command, options) {
  return new Promise((resolve) => {
    const child = spawn(command, options);
    child.on('exit', (code) => resolve({ status: code }));
    child.on('error', () => resolve({ status: 1 }));
  });
}

function removeDirectory(path) {
  for (let attempt = 0; attempt < 10; attempt++) {
    try {
      rmSync(path, { recursive: true, force: true });
      return;
    } catch {
      pause(300);
    }
  }
  console.error(`laganor-e2e: could not remove ${path}`);
}

const containerLabel = 'laganor.tests';
const sqlServerImage = 'mcr.microsoft.com/mssql/server:2022-latest';
const postgresImage = 'postgres:19.0-alpine';
const minioImage = 'pgsty/minio:RELEASE.2026-08-04T00-00-00Z';
const sftpImage = 'atmoz/sftp:alpine';
const keycloakImage = 'quay.io/keycloak/keycloak:26.8.2';
const keycloakSecret = `E2e-${randomBytes(12).toString('hex')}`;
const storageSecret = `E2e-${randomBytes(12).toString('hex')}`;
const databasePassword = `E2e-${randomBytes(9).toString('hex')}-Aa1`;

function docker(args, options = {}) {
  return spawnSync('docker', args, { encoding: 'utf8', ...options });
}

function dockerAvailable() {
  return process.env.LAGANOR_E2E_DATABASES !== '0' && docker(['info', '--format', '{{.ServerVersion}}']).status === 0;
}

function hostPort(container, port) {
  const output = docker(['port', container, `${port}/tcp`]).stdout ?? '';
  const line = output.split(/\r?\n/).find((entry) => entry.startsWith('127.0.0.1:')) ?? '';
  return line.slice(line.lastIndexOf(':') + 1).trim();
}

function startSqlServer(stagingRoot) {
  const run = docker([
    'run', '-d', '--label', containerLabel, '-e', 'ACCEPT_EULA=Y', '-e', `MSSQL_SA_PASSWORD=${databasePassword}`,
    '-p', '127.0.0.1::1433', '-v', `${stagingRoot}:/var/opt/laganor-staging`, sqlServerImage
  ]);
  return run.status === 0 ? run.stdout.trim() : null;
}

function startPostgres() {
  const run = docker(['run', '-d', '--label', containerLabel, '-e', `POSTGRES_PASSWORD=${databasePassword}`, '-p', '127.0.0.1::5432', postgresImage]);
  return run.status === 0 ? run.stdout.trim() : null;
}

function startMinio() {
  const run = docker([
    'run', '-d', '--label', containerLabel, '-e', 'MINIO_ROOT_USER=laganor-e2e', '-e', `MINIO_ROOT_PASSWORD=${storageSecret}`,
    '-p', '127.0.0.1::9000', minioImage, 'server', '/data'
  ]);
  return run.status === 0 ? run.stdout.trim() : null;
}

function startSftp() {
  const run = docker(['run', '-d', '--label', containerLabel, '-p', '127.0.0.1::22', sftpImage, `laganor:${storageSecret}:1001::upload`]);
  return run.status === 0 ? run.stdout.trim() : null;
}

function startKeycloak() {
  const folder = mkdtempSync(join(tmpdir(), 'laganor-e2e-keycloak-'));
  const user = (name, first, last, groups) => ({
    username: name,
    enabled: true,
    emailVerified: true,
    email: `${name}@corp.example`,
    firstName: first,
    lastName: last,
    credentials: [{ type: 'password', value: keycloakSecret, temporary: false }],
    groups: groups.map((group) => `/${group}`)
  });
  const realm = {
    realm: 'corp',
    enabled: true,
    groups: [{ name: 'backup-operators' }, { name: 'interns' }],
    users: [user('ayse', 'Ayse', 'Demir', ['backup-operators']), user('intern', 'Ian', 'Tern', ['interns'])],
    clients: [
      {
        clientId: 'laganor-console',
        enabled: true,
        publicClient: false,
        secret: keycloakSecret,
        standardFlowEnabled: true,
        directAccessGrantsEnabled: false,
        redirectUris: ['*'],
        attributes: { 'pkce.code.challenge.method': 'S256', 'post.logout.redirect.uris': '+' },
        protocolMappers: [
          {
            name: 'groups',
            protocol: 'openid-connect',
            protocolMapper: 'oidc-group-membership-mapper',
            config: { 'claim.name': 'groups', 'full.path': 'false', 'id.token.claim': 'true', 'access.token.claim': 'true', 'userinfo.token.claim': 'true' }
          }
        ]
      }
    ]
  };
  writeFileSync(join(folder, 'corp-realm.json'), JSON.stringify(realm));
  const run = docker([
    'run', '-d', '--label', containerLabel, '-e', 'KC_BOOTSTRAP_ADMIN_USERNAME=kc-admin', '-e', `KC_BOOTSTRAP_ADMIN_PASSWORD=${keycloakSecret}`,
    '-v', `${folder}:/opt/keycloak/data/import`, '-p', '127.0.0.1::8080', keycloakImage, 'start-dev', '--import-realm'
  ], { env: { ...process.env, MSYS_NO_PATHCONV: '1' } });
  return run.status === 0 ? { container: run.stdout.trim(), folder } : null;
}

function mc(container, ...args) {
  return docker(['exec', container, 'mc', ...args]);
}

function sqlcmd(container, query) {
  return docker(['exec', container, '/opt/mssql-tools18/bin/sqlcmd', '-C', '-b', '-S', 'localhost', '-U', 'sa', '-P', databasePassword, '-Q', query]);
}

async function waitUntil(check, seconds) {
  const deadline = Date.now() + seconds * 1000;
  while (Date.now() < deadline) {
    if (await check()) {
      return true;
    }
    await sleep(1000);
  }
  return false;
}
if (process.env.LAGANOR_E2E_SKIP_BUILD !== '1') {
  const build = spawnSync(`dotnet build "${serverProject}" -c Release --nologo -v:q`, { cwd: repository, stdio: 'inherit', shell: true });
  if (build.status !== 0) {
    console.error('laganor-e2e: building laganord failed');
    process.exit(1);
  }
}

if (!existsSync(serverAssembly)) {
  console.error(`laganor-e2e: ${serverAssembly} does not exist; build laganord in Release first`);
  process.exit(1);
}

const home = mkdtempSync(join(tmpdir(), 'laganor-e2e-'));
mkdirSync(join(home, 'staging'), { recursive: true });
if (process.platform !== 'win32') {
  const shared = join(home, 'staging', 'erp-production');
  mkdirSync(shared, { recursive: true });
  chmodSync(join(home, 'staging'), 0o777);
  chmodSync(shared, 0o777);
  const acl = spawnSync('setfacl', ['-d', '-m', `u:${process.getuid()}:rwX`, shared], { encoding: 'utf8' });
  if (acl.status !== 0) {
    console.warn(`setfacl failed: ${acl.stderr ?? acl.error?.message ?? ''}`);
  }
}
const containers = [];
const temporaryFolders = [];
const databaseEnvironment = {};
if (dockerAvailable()) {
  const sqlServer = startSqlServer(join(home, 'staging'));
  const postgres = startPostgres();
  if (sqlServer !== null) {
    containers.push(sqlServer);
  }
  if (postgres !== null) {
    containers.push(postgres);
  }
  if (sqlServer !== null && (await waitUntil(() => sqlcmd(sqlServer, 'SELECT 1').status === 0, 120))) {
    sqlcmd(
      sqlServer,
      'CREATE DATABASE Billing; CREATE DATABASE Ledger; CREATE DATABASE Inventory; CREATE DATABASE Archive2019; CREATE DATABASE ReportingTemp; ' +
        'ALTER DATABASE Archive2019 SET RECOVERY SIMPLE; ALTER DATABASE Archive2019 SET READ_ONLY; ALTER DATABASE ReportingTemp SET RECOVERY SIMPLE; ALTER DATABASE ReportingTemp SET OFFLINE;'
    );
    databaseEnvironment.LAGANOR_E2E_SQLSERVER_PORT = hostPort(sqlServer, 1433);
    databaseEnvironment.LAGANOR_E2E_SQLSERVER_CONTAINER = sqlServer;
    databaseEnvironment.LAGANOR_E2E_DATABASE_PASSWORD = databasePassword;
  }
  const minio = startMinio();
  const sftp = startSftp();
  if (minio !== null) {
    containers.push(minio);
  }
  if (sftp !== null) {
    containers.push(sftp);
  }
  const local = ['http:', '', '127.0.0.1:9000'].join('/');
  if (minio !== null && (await waitUntil(() => mc(minio, 'alias', 'set', 'e2e', local, 'laganor-e2e', storageSecret).status === 0, 60))) {
    mc(minio, 'mb', 'e2e/laganor-e2e');
    mc(minio, 'mb', '--with-lock', 'e2e/laganor-e2e-locked');
    databaseEnvironment.LAGANOR_E2E_S3_ENDPOINT = ['http:', '', `127.0.0.1:${hostPort(minio, 9000)}`].join('/');
    databaseEnvironment.LAGANOR_E2E_S3_ACCESS_KEY = 'laganor-e2e';
    databaseEnvironment.LAGANOR_E2E_S3_SECRET_KEY = storageSecret;
    databaseEnvironment.LAGANOR_E2E_S3_BUCKET = 'laganor-e2e';
    databaseEnvironment.LAGANOR_E2E_S3_LOCKED_BUCKET = 'laganor-e2e-locked';
  }
  if (sftp !== null && (await waitUntil(() => (docker(['logs', sftp]).stderr ?? '').includes('Server listening on') || (docker(['logs', sftp]).stdout ?? '').includes('Server listening on'), 60))) {
    databaseEnvironment.LAGANOR_E2E_SFTP_PORT = hostPort(sftp, 22);
    databaseEnvironment.LAGANOR_E2E_SFTP_PASSWORD = storageSecret;
  }
  const keycloak = startKeycloak();
  if (keycloak !== null) {
    containers.push(keycloak.container);
    temporaryFolders.push(keycloak.folder);
  }
  if (postgres !== null && (await waitUntil(() => docker(['exec', postgres, 'pg_isready', '-U', 'postgres']).status === 0, 60))) {
    docker(['exec', postgres, 'psql', '-U', 'postgres', '-c', 'CREATE DATABASE warehouse']);
    docker(['exec', postgres, 'psql', '-U', 'postgres', '-d', 'warehouse', '-c', 'CREATE TABLE facts AS SELECT g AS id, md5(g::text) || md5((g * 7)::text) || md5((g * 13)::text) AS payload FROM generate_series(1, 1500000) g']);
    databaseEnvironment.LAGANOR_E2E_POSTGRES_PORT = hostPort(postgres, 5432);
    databaseEnvironment.LAGANOR_E2E_POSTGRES_CONTAINER = postgres;
    databaseEnvironment.LAGANOR_E2E_DATABASE_PASSWORD = databasePassword;
  }
  if (keycloak !== null) {
    const issuer = ['http:', '', `localhost:${hostPort(keycloak.container, 8080)}`, 'realms', 'corp'].join('/');
    const discovery = `${issuer}/.well-known/openid-configuration`;
    if (await waitUntil(async () => (await fetch(discovery).catch(() => null))?.ok === true, 180)) {
      databaseEnvironment.LAGANOR_E2E_KEYCLOAK_ISSUER = issuer;
      databaseEnvironment.LAGANOR_E2E_KEYCLOAK_SECRET = keycloakSecret;
    }
  }
}
const toolsRoot = process.env.LAGANOR_TEST_POSTGRESQL_TOOLS;
const inheritedPath = Object.entries(process.env).find(([name]) => name.toUpperCase() === 'PATH')?.[1] ?? '';
const serverPath = toolsRoot !== undefined && existsSync(join(toolsRoot, '19', 'pgsql', 'bin'))
  ? `${join(toolsRoot, '19', 'pgsql', 'bin')}${delimiter}${inheritedPath}`
  : inheritedPath;
const withoutPath = Object.fromEntries(Object.entries(process.env).filter(([name]) => name.toUpperCase() !== 'PATH'));
const port = await freePort();
const timeServers = [await timeServer(0.2, true), await timeServer(42, true), await timeServer(0, false)];
const [synchronisedPort, skewedPort, silentPort] = timeServers.map((socket) => socket.address().port);
const log = createWriteStream(join(tmpdir(), `laganor-e2e-${port}.log`));
const server = spawn(
  'dotnet',
  [serverAssembly, '--home', home, `--Server:Listen:0=127.0.0.1:${port}`, '--Secrets:Protector=env'],
  { cwd: repository, env: { ...withoutPath, PATH: serverPath, LAGANOR_VAULT_KEY: randomBytes(32).toString('base64'), DOTNET_NOLOGO: '1' }, stdio: ['ignore', 'pipe', 'pipe'] }
);
server.stdout.pipe(log);
server.stderr.pipe(log);
let exited = false;
server.on('exit', () => {
  exited = true;
});
const recoveryHome = mkdtempSync(join(tmpdir(), 'laganor-e2e-recovery-'));
const recoveryPort = await freePort();
const recoveryLog = createWriteStream(join(tmpdir(), `laganor-e2e-${recoveryPort}.log`));
const recoveryServer = spawn(
  'dotnet',
  [serverAssembly, '--home', recoveryHome, `--Server:Listen:0=127.0.0.1:${recoveryPort}`, '--Secrets:Protector=env'],
  { cwd: repository, env: { ...withoutPath, PATH: serverPath, LAGANOR_VAULT_KEY: randomBytes(32).toString('base64'), DOTNET_NOLOGO: '1' }, stdio: ['ignore', 'pipe', 'pipe'] }
);
recoveryServer.stdout.pipe(recoveryLog);
recoveryServer.stderr.pipe(recoveryLog);
let recoveryExited = false;
recoveryServer.on('exit', () => {
  recoveryExited = true;
});

let status = 1;
try {
  const deadline = Date.now() + 60_000;
  while (!(await healthy(port))) {
    if (exited || Date.now() > deadline) {
      throw new Error(`laganord did not become healthy; see ${log.path}`);
    }
    await sleep(250);
  }
  while (!(await healthy(recoveryPort))) {
    if (recoveryExited || Date.now() > deadline) {
      throw new Error(`the second laganord did not become healthy; see ${recoveryLog.path}`);
    }
    await sleep(250);
  }
  const token = readFileSync(join(home, 'private', 'setup-token'), 'utf8').trim();
  const recoveryToken = readFileSync(join(recoveryHome, 'private', 'setup-token'), 'utf8').trim();
  const playwright = await runAsync('npx playwright test', {
    cwd: root,
    stdio: 'inherit',
    shell: true,
    env: {
      ...process.env,
      LAGANOR_E2E_URL: ['https:', '', `127.0.0.1:${port}`].join('/'),
      LAGANOR_E2E_TOKEN: token,
      LAGANOR_E2E_HOME: home,
      LAGANOR_E2E_RECOVERY_URL: ['https:', '', `127.0.0.1:${recoveryPort}`].join('/'),
      LAGANOR_E2E_RECOVERY_TOKEN: recoveryToken,
      LAGANOR_E2E_NTP_SYNCHRONISED: `127.0.0.1:${synchronisedPort}`,
      LAGANOR_E2E_NTP_SKEWED: `127.0.0.1:${skewedPort}`,
      LAGANOR_E2E_NTP_SILENT: `127.0.0.1:${silentPort}`,
      ...databaseEnvironment
    }
  });
  status = playwright.status ?? 1;
} catch (error) {
  console.error(error instanceof Error ? error.message : String(error));
} finally {
  if (!exited) {
    server.kill();
    const stopDeadline = Date.now() + 30_000;
    while (!exited && Date.now() < stopDeadline) {
      await sleep(100);
    }
    if (!exited) {
      server.kill('SIGKILL');
    }
  }
  if (!recoveryExited) {
    recoveryServer.kill();
    const stopDeadline = Date.now() + 30_000;
    while (!recoveryExited && Date.now() < stopDeadline) {
      await sleep(100);
    }
    if (!recoveryExited) {
      recoveryServer.kill('SIGKILL');
    }
  }
  log.end();
  recoveryLog.end();
  timeServers.forEach((socket) => socket.close());
  for (const folder of temporaryFolders) {
    removeDirectory(folder);
  }
  for (const container of containers) {
    docker(['rm', '-f', '-v', container]);
  }
  removeDirectory(home);
  removeDirectory(recoveryHome);
}

if (status === 0) {
  rmSync(log.path, { force: true });
  rmSync(recoveryLog.path, { force: true });
} else {
  console.error(`laganor-e2e: server logs kept at ${log.path} and ${recoveryLog.path}`);
}
process.exit(status);
