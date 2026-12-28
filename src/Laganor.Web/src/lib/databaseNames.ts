export function resolveNames(wanted: readonly string[], existing: readonly string[]): Set<string> {
  const names = new Set(existing);
  return new Set(
    wanted.flatMap((name) => (names.has(name) ? [name] : existing.filter((other) => other.toLowerCase() === name.toLowerCase())))
  );
}
