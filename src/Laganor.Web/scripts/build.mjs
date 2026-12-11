import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const lock = join(root, 'node_modules.lock');
const stamp = join(root, 'dist', '.laganor-build');
const installedMarker = join(root, 'node_modules', '.package-lock.json');
const inputs = ['src', 'public', 'api', 'scripts', 'index.html', 'package.json', 'package-lock.json', 'vite.config.ts', 'svelte.config.js', 'tsconfig.json'];
const staleLockMilliseconds = 15 * 60 * 1000;

const sleep = (milliseconds) => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, milliseconds);

function newestTime(path) {
  const full = join(root, path);
  if (!existsSync(full)) {
    return 0;
  }
  const info = statSync(full);
  if (!info.isDirectory()) {
    return info.mtimeMs;
  }
  return readdirSync(full).reduce((newest, name) => Math.max(newest, newestTime(join(path, name))), info.mtimeMs);
}

function acquireLock() {
  for (;;) {
    try {
      mkdirSync(lock);
      return;
    } catch (error) {
      if (error.code !== 'EEXIST') {
        throw error;
      }
      if (Date.now() - statSync(lock).mtimeMs > staleLockMilliseconds) {
        rmSync(lock, { recursive: true, force: true });
        continue;
      }
      sleep(500);
    }
  }
}

function run(command) {
  const result = spawnSync(`npm ${command}`, { cwd: root, stdio: 'inherit', shell: true });
  if (result.status !== 0) {
    throw new Error(`laganor-web: npm ${command} failed with exit code ${result.status ?? 'unknown'}`);
  }
}

acquireLock();
try {
  const lockTime = Math.max(newestTime('package.json'), newestTime('package-lock.json'));
  if (!existsSync(installedMarker) || statSync(installedMarker).mtimeMs < lockTime) {
    run('ci --no-audit --no-fund');
  }
  const inputTime = Math.max(...inputs.map(newestTime));
  if (!existsSync(stamp) || statSync(stamp).mtimeMs < inputTime) {
    run('run build');
    writeFileSync(stamp, new Date().toISOString());
  }
} catch (error) {
  console.error(error instanceof Error ? error.message : String(error));
  process.exitCode = 1;
} finally {
  rmSync(lock, { recursive: true, force: true });
}
