const binaryUnits = ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB', 'EiB'];

const pad = (value: number, length = 2): string => String(value).padStart(length, '0');

function toDate(value: string | Date | null | undefined): Date | null {
  if (value === null || value === undefined || value === '') {
    return null;
  }
  const date = value instanceof Date ? value : new Date(value);
  return Number.isNaN(date.getTime()) ? null : date;
}

export function utcDate(date: Date): string {
  return `${pad(date.getUTCFullYear(), 4)}-${pad(date.getUTCMonth() + 1)}-${pad(date.getUTCDate())}`;
}

export function utcTime(date: Date): string {
  return `${pad(date.getUTCHours())}:${pad(date.getUTCMinutes())}:${pad(date.getUTCSeconds())}`;
}

export function formatUtc(value: string | Date | null | undefined): string {
  const date = toDate(value);
  return date === null ? '' : `${utcDate(date)} ${utcTime(date)}Z`;
}

export function formatUtcTime(value: string | Date | null | undefined): string {
  const date = toDate(value);
  return date === null ? '' : utcTime(date);
}

export function formatClock(date: Date): string {
  return `${utcDate(date)} ${utcTime(date)} UTC`;
}

export function formatBytes(bytes: number, language: string): string {
  if (!Number.isFinite(bytes) || bytes < 0) {
    return '';
  }
  let unit = 0;
  let value = bytes;
  while (value >= 1024 && unit < binaryUnits.length - 1) {
    value /= 1024;
    unit += 1;
  }
  const digits = unit === 0 || value >= 100 ? 0 : 1;
  const number = new Intl.NumberFormat(language, { maximumFractionDigits: digits, minimumFractionDigits: 0 }).format(value);
  return `${number}\u00a0${binaryUnits[unit]}`;
}

export function formatDuration(totalSeconds: number, days: (count: number) => string): string {
  if (!Number.isFinite(totalSeconds) || totalSeconds < 0) {
    return '';
  }
  const seconds = Math.floor(totalSeconds);
  const day = Math.floor(seconds / 86400);
  const rest = seconds % 86400;
  const clock = `${pad(Math.floor(rest / 3600))}:${pad(Math.floor((rest % 3600) / 60))}:${pad(rest % 60)}`;
  return day > 0 ? `${days(day)} ${clock}` : clock;
}

export function secondsBetween(start: string | null | undefined, end: string | Date | null | undefined): number | null {
  const from = toDate(start);
  const to = toDate(end);
  return from === null || to === null ? null : Math.max(0, (to.getTime() - from.getTime()) / 1000);
}

export function formatUtcMinute(value: string | Date | null | undefined): string {
  const date = toDate(value);
  return date === null ? '' : `${utcDate(date)} ${pad(date.getUTCHours())}:${pad(date.getUTCMinutes())} UTC`;
}

export function formatUtcDay(value: string | Date | null | undefined): string {
  const date = toDate(value);
  return date === null ? '' : utcDate(date);
}

export function wholeDaysBetween(start: string | Date | null | undefined, end: string | Date | null | undefined): number | null {
  const seconds = secondsBetween(start instanceof Date ? start.toISOString() : start, end);
  return seconds === null ? null : Math.floor(seconds / 86400);
}
