import { describe, expect, it } from 'vitest';
import {
  alignmentPositions,
  byteCapacity,
  chooseVersion,
  encode,
  encodeData,
  formatBits,
  interleave,
  maskApplies,
  rawDataModules,
  reedSolomonDivisor,
  reedSolomonRemainder,
  svgPath,
  symbolSize,
  versionBits,
  type ErrorCorrection,
  type QrSymbol
} from './qr';

function hamming(a: number, b: number): number {
  let value = a ^ b;
  let count = 0;
  while (value !== 0) {
    count += value & 1;
    value >>>= 1;
  }
  return count;
}

function readFormat(symbol: QrSymbol): number {
  const at = (x: number, y: number): number => (symbol.modules[y]?.[x] ? 1 : 0);
  let bits = 0;
  for (let i = 0; i <= 5; i++) {
    bits |= at(8, i) << i;
  }
  bits |= at(8, 7) << 6;
  bits |= at(8, 8) << 7;
  bits |= at(7, 8) << 8;
  for (let i = 9; i < 15; i++) {
    bits |= at(14 - i, 8) << i;
  }
  return bits;
}

function readSecondFormat(symbol: QrSymbol): number {
  const at = (x: number, y: number): number => (symbol.modules[y]?.[x] ? 1 : 0);
  let bits = 0;
  for (let i = 0; i < 8; i++) {
    bits |= at(symbol.size - 1 - i, 8) << i;
  }
  for (let i = 8; i < 15; i++) {
    bits |= at(8, symbol.size - 15 + i) << i;
  }
  return bits;
}

function isFunctionModule(version: number, x: number, y: number): boolean {
  const size = symbolSize(version);
  if (x === 6 || y === 6) {
    return true;
  }
  if ((x < 9 && y < 9) || (x >= size - 8 && y < 9) || (x < 9 && y >= size - 8)) {
    return true;
  }
  if (version >= 7 && ((x >= size - 11 && x < size - 8 && y < 6) || (y >= size - 11 && y < size - 8 && x < 6))) {
    return true;
  }
  const positions = alignmentPositions(version);
  const last = positions.length - 1;
  return positions.some((cx, i) =>
    positions.some((cy, j) => !((i === 0 && j === 0) || (i === 0 && j === last) || (i === last && j === 0)) && Math.abs(x - cx) <= 2 && Math.abs(y - cy) <= 2)
  );
}

function readCodewords(symbol: QrSymbol): number[] {
  const bits: number[] = [];
  const size = symbol.size;
  for (let right = size - 1; right >= 1; right -= 2) {
    if (right === 6) {
      right = 5;
    }
    for (let vertical = 0; vertical < size; vertical++) {
      for (let column = 0; column < 2; column++) {
        const x = right - column;
        const y = ((right + 1) & 2) === 0 ? size - 1 - vertical : vertical;
        if (!isFunctionModule(symbol.version, x, y)) {
          const dark = symbol.modules[y]?.[x] ?? false;
          bits.push((dark !== maskApplies(symbol.mask, x, y)) ? 1 : 0);
        }
      }
    }
  }
  const codewords: number[] = [];
  for (let i = 0; i + 8 <= bits.length; i += 8) {
    codewords.push(bits.slice(i, i + 8).reduce((value, bit) => (value << 1) | bit, 0));
  }
  return codewords;
}

describe('QR encoder', () => {
  it('computes the byte capacities of the standard', () => {
    expect(byteCapacity(1, 'L')).toBe(17);
    expect(byteCapacity(1, 'M')).toBe(14);
    expect(byteCapacity(1, 'Q')).toBe(11);
    expect(byteCapacity(1, 'H')).toBe(7);
    expect(byteCapacity(10, 'M')).toBe(213);
    expect(byteCapacity(7, 'M')).toBe(122);
    expect(byteCapacity(25, 'L')).toBe(1273);
    expect(byteCapacity(40, 'L')).toBe(2953);
    expect(byteCapacity(40, 'H')).toBe(1273);
    expect(rawDataModules(1)).toBe(208);
    expect(rawDataModules(40)).toBe(29648);
  });

  it('produces the Reed-Solomon codewords of the HELLO WORLD 1-M example', () => {
    const data = [32, 91, 11, 120, 209, 114, 220, 77, 67, 64, 236, 17, 236, 17, 236, 17];
    expect(reedSolomonRemainder(data, reedSolomonDivisor(10))).toEqual([196, 35, 39, 119, 235, 215, 231, 226, 93, 23]);
  });

  it('builds the format information words of the standard', () => {
    expect(formatBits('L', 0)).toBe(0b111011111000100);
    expect(formatBits('M', 0)).toBe(0b101010000010010);
    expect(formatBits('Q', 0)).toBe(0b011010101011111);
    expect(formatBits('H', 0)).toBe(0b001011010001001);
    const words: number[] = [];
    for (const level of ['L', 'M', 'Q', 'H'] as ErrorCorrection[]) {
      for (let mask = 0; mask < 8; mask++) {
        words.push(formatBits(level, mask));
      }
    }
    for (let i = 0; i < words.length; i++) {
      for (let j = i + 1; j < words.length; j++) {
        expect(hamming(words[i] ?? 0, words[j] ?? 0)).toBeGreaterThanOrEqual(7);
      }
    }
  });

  it('builds the version information words of the standard', () => {
    expect(versionBits(7)).toBe(0b000111110010010100);
    expect(versionBits(8)).toBe(0b001000010110111100);
    expect(versionBits(40)).toBe(0b101000110001101001);
  });

  it('places the alignment patterns of the standard', () => {
    expect(alignmentPositions(1)).toEqual([]);
    expect(alignmentPositions(2)).toEqual([6, 18]);
    expect(alignmentPositions(7)).toEqual([6, 22, 38]);
    expect(alignmentPositions(32)).toEqual([6, 34, 60, 86, 112, 138]);
    expect(alignmentPositions(36)).toEqual([6, 24, 50, 76, 102, 128, 154]);
    expect(alignmentPositions(40)).toEqual([6, 30, 58, 86, 114, 142, 170]);
  });

  it('pads the data with the alternating pad codewords', () => {
    const codewords = encodeData(new TextEncoder().encode('A'), 1, 'M');
    expect(codewords).toHaveLength(16);
    expect(codewords.slice(0, 3)).toEqual([0x40, 0x14, 0x10]);
    expect(codewords.slice(3, 7)).toEqual([0xec, 0x11, 0xec, 0x11]);
  });

  it('chooses the smallest version that fits and refuses data that does not', () => {
    expect(chooseVersion(14, 'M')).toBe(1);
    expect(chooseVersion(15, 'M')).toBe(2);
    expect(chooseVersion(2954, 'L')).toBeNull();
    expect(encode('x'.repeat(600), 'L', { maxVersion: 10 })).toBeNull();
  });

  it('draws finder, timing, dark module and both format copies', () => {
    const symbol = encode('HELLO WORLD', 'M');
    expect(symbol).not.toBeNull();
    if (symbol === null) {
      return;
    }
    expect(symbol.version).toBe(1);
    expect(symbol.size).toBe(21);
    const at = (x: number, y: number): boolean => symbol.modules[y]?.[x] ?? false;
    for (const [cx, cy] of [
      [3, 3],
      [17, 3],
      [3, 17]
    ] as const) {
      expect(at(cx, cy)).toBe(true);
      expect(at(cx - 2, cy)).toBe(false);
      expect(at(cx - 3, cy)).toBe(true);
    }
    for (let i = 8; i < 13; i++) {
      expect(at(i, 6)).toBe(i % 2 === 0);
      expect(at(6, i)).toBe(i % 2 === 0);
    }
    expect(at(8, symbol.size - 8)).toBe(true);
    expect(readFormat(symbol)).toBe(formatBits('M', symbol.mask));
    expect(readSecondFormat(symbol)).toBe(formatBits('M', symbol.mask));
  });

  it('stores exactly the interleaved codewords under the chosen mask', () => {
    for (const [text, level] of [
      ['otpauth-test-value', 'M'],
      ['x'.repeat(300), 'L'],
      ['y'.repeat(120), 'H']
    ] as const) {
      for (let mask = 0; mask < 8; mask++) {
        const symbol = encode(text, level, { mask });
        expect(symbol).not.toBeNull();
        if (symbol === null) {
          return;
        }
        const expected = interleave(encodeData(new TextEncoder().encode(text), symbol.version, level), symbol.version, level);
        expect(readCodewords(symbol).slice(0, expected.length)).toEqual(expected);
      }
    }
  });

  it('writes the version information for version 7 and later', () => {
    const symbol = encode('v'.repeat(120), 'M');
    expect(symbol?.version).toBe(7);
    if (symbol === null) {
      return;
    }
    let bits = 0;
    for (let i = 0; i < 18; i++) {
      bits |= (symbol.modules[Math.floor(i / 3)]?.[symbol.size - 11 + (i % 3)] ? 1 : 0) << i;
    }
    expect(bits).toBe(versionBits(7));
  });

  it('renders dark modules as one path inside a quiet zone', () => {
    const symbol = encode('A', 'L');
    expect(symbol).not.toBeNull();
    if (symbol !== null) {
      const path = svgPath(symbol);
      expect(path.startsWith('M4 4h7v1h-7z')).toBe(true);
      expect(path).not.toContain('NaN');
    }
  });
});
