export type RedirectHostProblem = 'ip-address' | 'local-name';

export interface ConsoleLocation {
  hostname: string;
  port: string;
  protocol: string;
}

export interface Tunnel {
  localPort: number;
  command: string;
}

const localSuffixes = ['.local', '.lan', '.home', '.internal', '.intranet', '.corp', '.localdomain', '.home.arpa'];

function bare(hostname: string): string {
  return hostname.toLowerCase().replace(/^\[/, '').replace(/\]$/, '').replace(/\.$/, '');
}

function isIpAddress(host: string): boolean {
  return /^\d{1,3}(\.\d{1,3}){3}$/.test(host) || host.includes(':');
}

export function redirectHostProblem(hostname: string): RedirectHostProblem | null {
  const host = bare(hostname);
  if (host === 'localhost' || host === '127.0.0.1' || host === '::1') {
    return null;
  }
  if (isIpAddress(host)) {
    return 'ip-address';
  }
  if (!host.includes('.') || localSuffixes.some((suffix) => host.endsWith(suffix))) {
    return 'local-name';
  }
  return null;
}

export function tunnelTo(location: ConsoleLocation): Tunnel {
  const host = bare(location.hostname);
  const port = location.port !== '' ? Number(location.port) : location.protocol === 'http:' ? 80 : 443;
  const localPort = port < 1024 ? 8443 : port;
  const target = isIpAddress(host) && !host.includes(':') ? host : 'localhost';
  return { localPort, command: `ssh -L ${localPort}:${target}:${port} ${host}` };
}
