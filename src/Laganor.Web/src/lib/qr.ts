export type ErrorCorrection = 'L' | 'M' | 'Q' | 'H';

export interface QrSymbol {
  version: number;
  errorCorrection: ErrorCorrection;
  mask: number;
  size: number;
  modules: boolean[][];
}

const levelIndex: Record<ErrorCorrection, number> = { L: 0, M: 1, Q: 2, H: 3 };
const levelFormatBits: Record<ErrorCorrection, number> = { L: 1, M: 0, Q: 3, H: 2 };

const eccCodewordsPerBlock: readonly (readonly number[])[] = [
  [-1, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18, 20, 24, 26, 30, 22, 24, 28, 30, 28, 28, 28, 28, 30, 30, 26, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
  [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26, 26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28],
  [-1, 13, 22, 18, 26, 18, 24, 18, 22, 20, 24, 28, 26, 24, 20, 30, 24, 28, 28, 26, 30, 28, 30, 30, 30, 30, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
  [-1, 17, 28, 22, 16, 22, 28, 26, 26, 24, 28, 24, 28, 22, 24, 24, 30, 28, 28, 26, 28, 30, 24, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30]
];

const errorCorrectionBlocks: readonly (readonly number[])[] = [
  [-1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 4, 4, 6, 6, 6, 6, 7, 8, 8, 9, 9, 10, 12, 12, 12, 13, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 24, 25],
  [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5, 5, 8, 9, 9, 10, 10, 11, 13, 14, 16, 17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49],
  [-1, 1, 1, 2, 2, 4, 4, 6, 6, 8, 8, 8, 10, 12, 16, 12, 17, 16, 18, 21, 20, 23, 23, 25, 27, 29, 34, 34, 35, 38, 40, 43, 45, 48, 51, 53, 56, 59, 62, 65, 68],
  [-1, 1, 1, 2, 4, 4, 4, 5, 6, 8, 8, 11, 11, 16, 16, 18, 16, 19, 21, 25, 25, 25, 34, 30, 32, 35, 37, 40, 42, 45, 48, 51, 54, 57, 60, 63, 66, 70, 74, 77, 81]
];

export const minVersion = 1;
export const maxVersion = 40;

export function symbolSize(version: number): number {
  return version * 4 + 17;
}

export function rawDataModules(version: number): number {
  let result = (16 * version + 128) * version + 64;
  if (version >= 2) {
    const alignments = Math.floor(version / 7) + 2;
    result -= (25 * alignments - 10) * alignments - 55;
    if (version >= 7) {
      result -= 36;
    }
  }
  return result;
}

export function dataCodewords(version: number, level: ErrorCorrection): number {
  const index = levelIndex[level];
  return Math.floor(rawDataModules(version) / 8) - (eccCodewordsPerBlock[index]?.[version] ?? 0) * (errorCorrectionBlocks[index]?.[version] ?? 0);
}

function countBits(version: number): number {
  return version <= 9 ? 8 : 16;
}

export function byteCapacity(version: number, level: ErrorCorrection): number {
  return Math.floor((dataCodewords(version, level) * 8 - 4 - countBits(version)) / 8);
}

export function alignmentPositions(version: number): number[] {
  if (version === 1) {
    return [];
  }
  const count = Math.floor(version / 7) + 2;
  const step = version === 32 ? 26 : Math.ceil((version * 4 + 4) / (count * 2 - 2)) * 2;
  const result = [6];
  for (let position = symbolSize(version) - 7; result.length < count; position -= step) {
    result.splice(1, 0, position);
  }
  return result;
}

function gfMultiply(x: number, y: number): number {
  let z = 0;
  for (let i = 7; i >= 0; i--) {
    z = (z << 1) ^ ((z >>> 7) * 0x11d);
    z ^= ((y >>> i) & 1) * x;
  }
  return z & 0xff;
}

export function reedSolomonDivisor(degree: number): number[] {
  const result = new Array<number>(degree).fill(0);
  result[degree - 1] = 1;
  let root = 1;
  for (let i = 0; i < degree; i++) {
    for (let j = 0; j < result.length; j++) {
      result[j] = gfMultiply(result[j] ?? 0, root);
      if (j + 1 < result.length) {
        result[j] = (result[j] ?? 0) ^ (result[j + 1] ?? 0);
      }
    }
    root = gfMultiply(root, 0x02);
  }
  return result;
}

export function reedSolomonRemainder(data: readonly number[], divisor: readonly number[]): number[] {
  const result = new Array<number>(divisor.length).fill(0);
  for (const value of data) {
    const factor = value ^ (result.shift() ?? 0);
    result.push(0);
    divisor.forEach((coefficient, index) => {
      result[index] = (result[index] ?? 0) ^ gfMultiply(coefficient, factor);
    });
  }
  return result;
}

export function formatBits(level: ErrorCorrection, mask: number): number {
  const data = (levelFormatBits[level] << 3) | mask;
  let remainder = data;
  for (let i = 0; i < 10; i++) {
    remainder = (remainder << 1) ^ ((remainder >>> 9) * 0x537);
  }
  return ((data << 10) | remainder) ^ 0x5412;
}

export function versionBits(version: number): number {
  let remainder = version;
  for (let i = 0; i < 12; i++) {
    remainder = (remainder << 1) ^ ((remainder >>> 11) * 0x1f25);
  }
  return (version << 12) | remainder;
}

export function encodeData(bytes: Uint8Array, version: number, level: ErrorCorrection): number[] {
  const capacity = dataCodewords(version, level) * 8;
  const bits: number[] = [];
  const append = (value: number, length: number): void => {
    for (let i = length - 1; i >= 0; i--) {
      bits.push((value >>> i) & 1);
    }
  };
  append(0b0100, 4);
  append(bytes.length, countBits(version));
  bytes.forEach((value) => append(value, 8));
  append(0, Math.min(4, capacity - bits.length));
  append(0, (8 - (bits.length % 8)) % 8);
  for (let pad = 0xec; bits.length < capacity; pad ^= 0xec ^ 0x11) {
    append(pad, 8);
  }
  const codewords: number[] = [];
  for (let i = 0; i < bits.length; i += 8) {
    codewords.push(bits.slice(i, i + 8).reduce((value, bit) => (value << 1) | bit, 0));
  }
  return codewords;
}

export function interleave(data: readonly number[], version: number, level: ErrorCorrection): number[] {
  const index = levelIndex[level];
  const blocks = errorCorrectionBlocks[index]?.[version] ?? 1;
  const eccLength = eccCodewordsPerBlock[index]?.[version] ?? 0;
  const rawCodewords = Math.floor(rawDataModules(version) / 8);
  const shortBlocks = blocks - (rawCodewords % blocks);
  const shortLength = Math.floor(rawCodewords / blocks);
  const divisor = reedSolomonDivisor(eccLength);
  const pieces: number[][] = [];
  let offset = 0;
  for (let block = 0; block < blocks; block++) {
    const length = shortLength - eccLength + (block < shortBlocks ? 0 : 1);
    const chunk = data.slice(offset, offset + length);
    offset += length;
    const ecc = reedSolomonRemainder(chunk, divisor);
    if (block < shortBlocks) {
      chunk.push(0);
    }
    pieces.push([...chunk, ...ecc]);
  }
  const result: number[] = [];
  const total = pieces[0]?.length ?? 0;
  for (let i = 0; i < total; i++) {
    pieces.forEach((piece, block) => {
      if (i !== shortLength - eccLength || block >= shortBlocks) {
        result.push(piece[i] ?? 0);
      }
    });
  }
  return result;
}

class Grid {
  readonly size: number;
  readonly modules: boolean[][];
  readonly reserved: boolean[][];

  constructor(size: number) {
    this.size = size;
    this.modules = Array.from({ length: size }, () => new Array<boolean>(size).fill(false));
    this.reserved = Array.from({ length: size }, () => new Array<boolean>(size).fill(false));
  }

  set(x: number, y: number, dark: boolean): void {
    const row = this.modules[y];
    const reservedRow = this.reserved[y];
    if (row !== undefined && reservedRow !== undefined && x >= 0 && x < this.size) {
      row[x] = dark;
      reservedRow[x] = true;
    }
  }

  get(x: number, y: number): boolean {
    return this.modules[y]?.[x] ?? false;
  }

  isReserved(x: number, y: number): boolean {
    return this.reserved[y]?.[x] ?? false;
  }
}

function drawFinder(grid: Grid, centerX: number, centerY: number): void {
  for (let dy = -4; dy <= 4; dy++) {
    for (let dx = -4; dx <= 4; dx++) {
      const x = centerX + dx;
      const y = centerY + dy;
      if (x >= 0 && x < grid.size && y >= 0 && y < grid.size) {
        const distance = Math.max(Math.abs(dx), Math.abs(dy));
        grid.set(x, y, distance !== 2 && distance !== 4);
      }
    }
  }
}

function drawAlignment(grid: Grid, centerX: number, centerY: number): void {
  for (let dy = -2; dy <= 2; dy++) {
    for (let dx = -2; dx <= 2; dx++) {
      grid.set(centerX + dx, centerY + dy, Math.max(Math.abs(dx), Math.abs(dy)) !== 1);
    }
  }
}

function drawFormat(grid: Grid, level: ErrorCorrection, mask: number): void {
  const bits = formatBits(level, mask);
  const bit = (i: number): boolean => ((bits >>> i) & 1) === 1;
  for (let i = 0; i <= 5; i++) {
    grid.set(8, i, bit(i));
  }
  grid.set(8, 7, bit(6));
  grid.set(8, 8, bit(7));
  grid.set(7, 8, bit(8));
  for (let i = 9; i < 15; i++) {
    grid.set(14 - i, 8, bit(i));
  }
  for (let i = 0; i < 8; i++) {
    grid.set(grid.size - 1 - i, 8, bit(i));
  }
  for (let i = 8; i < 15; i++) {
    grid.set(8, grid.size - 15 + i, bit(i));
  }
  grid.set(8, grid.size - 8, true);
}

function drawVersion(grid: Grid, version: number): void {
  if (version < 7) {
    return;
  }
  const bits = versionBits(version);
  for (let i = 0; i < 18; i++) {
    const dark = ((bits >>> i) & 1) === 1;
    const a = grid.size - 11 + (i % 3);
    const b = Math.floor(i / 3);
    grid.set(a, b, dark);
    grid.set(b, a, dark);
  }
}

function drawFunctionPatterns(grid: Grid, version: number, level: ErrorCorrection): void {
  for (let i = 0; i < grid.size; i++) {
    grid.set(6, i, i % 2 === 0);
    grid.set(i, 6, i % 2 === 0);
  }
  drawFinder(grid, 3, 3);
  drawFinder(grid, grid.size - 4, 3);
  drawFinder(grid, 3, grid.size - 4);
  const positions = alignmentPositions(version);
  const last = positions.length - 1;
  positions.forEach((x, i) => {
    positions.forEach((y, j) => {
      if (!((i === 0 && j === 0) || (i === 0 && j === last) || (i === last && j === 0))) {
        drawAlignment(grid, x, y);
      }
    });
  });
  drawFormat(grid, level, 0);
  drawVersion(grid, version);
}

function drawCodewords(grid: Grid, codewords: readonly number[]): void {
  let index = 0;
  const totalBits = codewords.length * 8;
  for (let right = grid.size - 1; right >= 1; right -= 2) {
    if (right === 6) {
      right = 5;
    }
    for (let vertical = 0; vertical < grid.size; vertical++) {
      for (let column = 0; column < 2; column++) {
        const x = right - column;
        const upward = ((right + 1) & 2) === 0;
        const y = upward ? grid.size - 1 - vertical : vertical;
        if (!grid.isReserved(x, y) && index < totalBits) {
          const row = grid.modules[y];
          if (row !== undefined) {
            row[x] = (((codewords[index >>> 3] ?? 0) >>> (7 - (index & 7))) & 1) === 1;
          }
          index++;
        }
      }
    }
  }
}

export function maskApplies(mask: number, x: number, y: number): boolean {
  switch (mask) {
    case 0:
      return (x + y) % 2 === 0;
    case 1:
      return y % 2 === 0;
    case 2:
      return x % 3 === 0;
    case 3:
      return (x + y) % 3 === 0;
    case 4:
      return (Math.floor(x / 3) + Math.floor(y / 2)) % 2 === 0;
    case 5:
      return ((x * y) % 2) + ((x * y) % 3) === 0;
    case 6:
      return (((x * y) % 2) + ((x * y) % 3)) % 2 === 0;
    default:
      return (((x + y) % 2) + ((x * y) % 3)) % 2 === 0;
  }
}

function applyMask(grid: Grid, mask: number): void {
  for (let y = 0; y < grid.size; y++) {
    const row = grid.modules[y];
    for (let x = 0; x < grid.size; x++) {
      if (row !== undefined && !grid.isReserved(x, y) && maskApplies(mask, x, y)) {
        row[x] = !row[x];
      }
    }
  }
}

export function penalty(modules: readonly (readonly boolean[])[]): number {
  const size = modules.length;
  const at = (x: number, y: number): boolean => modules[y]?.[x] ?? false;
  let score = 0;
  for (let pass = 0; pass < 2; pass++) {
    for (let a = 0; a < size; a++) {
      let run = 1;
      for (let b = 1; b <= size; b++) {
        const same = b < size && (pass === 0 ? at(b, a) === at(b - 1, a) : at(a, b) === at(a, b - 1));
        if (same) {
          run++;
        } else {
          if (run >= 5) {
            score += 3 + (run - 5);
          }
          run = 1;
        }
      }
    }
  }
  for (let y = 0; y < size - 1; y++) {
    for (let x = 0; x < size - 1; x++) {
      const color = at(x, y);
      if (color === at(x + 1, y) && color === at(x, y + 1) && color === at(x + 1, y + 1)) {
        score += 3;
      }
    }
  }
  const patterns = [
    [true, false, true, true, true, false, true, false, false, false, false],
    [false, false, false, false, true, false, true, true, true, false, true]
  ];
  for (let a = 0; a < size; a++) {
    for (let b = 0; b + 11 <= size; b++) {
      for (const pattern of patterns) {
        if (pattern.every((dark, k) => at(b + k, a) === dark)) {
          score += 40;
        }
        if (pattern.every((dark, k) => at(a, b + k) === dark)) {
          score += 40;
        }
      }
    }
  }
  let dark = 0;
  modules.forEach((row) => row.forEach((value) => (dark += value ? 1 : 0)));
  const total = size * size;
  const k = Math.ceil(Math.abs(dark * 20 - total * 10) / total) - 1;
  score += Math.max(0, k) * 10;
  return score;
}

export function chooseVersion(length: number, level: ErrorCorrection, maximum = maxVersion): number | null {
  for (let version = minVersion; version <= maximum; version++) {
    if (byteCapacity(version, level) >= length) {
      return version;
    }
  }
  return null;
}

export function encode(input: string | Uint8Array, level: ErrorCorrection = 'M', options: { maxVersion?: number; mask?: number } = {}): QrSymbol | null {
  const bytes = typeof input === 'string' ? new TextEncoder().encode(input) : input;
  const version = chooseVersion(bytes.length, level, options.maxVersion ?? maxVersion);
  if (version === null) {
    return null;
  }
  const codewords = interleave(encodeData(bytes, version, level), version, level);
  let best: { mask: number; grid: Grid; score: number } | null = null;
  const masks = options.mask === undefined ? [0, 1, 2, 3, 4, 5, 6, 7] : [options.mask];
  for (const mask of masks) {
    const grid = new Grid(symbolSize(version));
    drawFunctionPatterns(grid, version, level);
    drawCodewords(grid, codewords);
    applyMask(grid, mask);
    drawFormat(grid, level, mask);
    const score = penalty(grid.modules);
    if (best === null || score < best.score) {
      best = { mask, grid, score };
    }
  }
  if (best === null) {
    return null;
  }
  return { version, errorCorrection: level, mask: best.mask, size: best.grid.size, modules: best.grid.modules };
}

export function svgPath(symbol: QrSymbol, quietZone = 4): string {
  const parts: string[] = [];
  symbol.modules.forEach((row, y) => {
    let x = 0;
    while (x < row.length) {
      if (!row[x]) {
        x++;
        continue;
      }
      let end = x;
      while (end < row.length && row[end]) {
        end++;
      }
      parts.push(`M${x + quietZone} ${y + quietZone}h${end - x}v1h${x - end}z`);
      x = end;
    }
  });
  return parts.join('');
}
