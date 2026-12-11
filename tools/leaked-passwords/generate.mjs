import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';

const usage = 'usage: node tools/leaked-passwords/generate.mjs <top-100000.txt> <top-1000000.txt> <output.bin>';
const minimumPolicyLength = 12;
const [top100k, top1m, output] = process.argv.slice(2);
if (top100k === undefined || top1m === undefined || output === undefined) {
  console.error(usage);
  process.exit(2);
}

function lines(path) {
  return readFileSync(path, 'utf8')
    .split(/\r?\n/)
    .map((line) => line.normalize('NFKC'))
    .filter((line) => line.length > 0);
}

function isAscii(text) {
  return /^[\x20-\x7e]+$/.test(text);
}

const selected = new Set();
for (const entry of lines(top100k)) {
  if (isAscii(entry)) {
    selected.add(entry.toLowerCase());
  }
}
for (const entry of lines(top1m)) {
  if (isAscii(entry) && entry.length >= minimumPolicyLength) {
    selected.add(entry.toLowerCase());
  }
}

const prefixes = new Set();
for (const entry of selected) {
  prefixes.add(createHash('sha256').update(entry, 'utf8').digest().readUInt32BE(0));
}
const sorted = [...prefixes].sort((a, b) => a - b);

const buffer = Buffer.alloc(9 + sorted.length * 4);
buffer.write('LGLP', 0, 'ascii');
buffer.writeUInt8(1, 4);
buffer.writeUInt32BE(sorted.length, 5);
sorted.forEach((prefix, index) => buffer.writeUInt32BE(prefix, 9 + index * 4));
writeFileSync(output, buffer);
console.log(`${selected.size} passwords, ${sorted.length} prefixes, ${buffer.length} bytes written to ${output}`);
