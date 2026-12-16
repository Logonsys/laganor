import { describe, expect, it } from 'vitest';
import { redirectHostProblem, tunnelTo } from './redirectAddress';

describe('redirectHostProblem', () => {
  it('accepts localhost and domain names with a public ending', () => {
    expect(redirectHostProblem('localhost')).toBeNull();
    expect(redirectHostProblem('127.0.0.1')).toBeNull();
    expect(redirectHostProblem('[::1]')).toBeNull();
    expect(redirectHostProblem('backup.example.com')).toBeNull();
    expect(redirectHostProblem('laganor.example.com.')).toBeNull();
  });

  it('names an IP address', () => {
    expect(redirectHostProblem('192.168.1.67')).toBe('ip-address');
    expect(redirectHostProblem('[fd00::5]')).toBe('ip-address');
  });

  it('names a local name', () => {
    expect(redirectHostProblem('yekdev')).toBe('local-name');
    expect(redirectHostProblem('yekdev.local')).toBe('local-name');
    expect(redirectHostProblem('NAS.LAN')).toBe('local-name');
    expect(redirectHostProblem('db.corp.internal')).toBe('local-name');
    expect(redirectHostProblem('router.home.arpa')).toBe('local-name');
  });
});

describe('tunnelTo', () => {
  it('forwards the same port to localhost on the server for a name', () => {
    expect(tunnelTo({ hostname: 'yekdev.local', port: '8443', protocol: 'https:' })).toEqual({ localPort: 8443, command: 'ssh -L 8443:localhost:8443 yekdev.local' });
  });

  it('forwards to the address itself when the console was opened with an IPv4 address', () => {
    expect(tunnelTo({ hostname: '192.168.1.67', port: '9000', protocol: 'https:' })).toEqual({ localPort: 9000, command: 'ssh -L 9000:192.168.1.67:9000 192.168.1.67' });
  });

  it('uses a local port above 1023 when the console runs on the default port', () => {
    expect(tunnelTo({ hostname: 'backup.lan', port: '', protocol: 'https:' })).toEqual({ localPort: 8443, command: 'ssh -L 8443:localhost:443 backup.lan' });
  });

  it('forwards to localhost for an IPv6 address', () => {
    expect(tunnelTo({ hostname: '[fd00::5]', port: '8443', protocol: 'https:' }).command).toBe('ssh -L 8443:localhost:8443 fd00::5');
  });
});
