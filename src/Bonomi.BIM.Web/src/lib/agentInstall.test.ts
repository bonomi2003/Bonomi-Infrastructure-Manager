import { describe, expect, it } from 'vitest';
import { installCommands, psQuote, shQuote } from './agentInstall';

const input = {
  bimUrl: 'https://bim.exemplo.com.br/',
  grpcUrl: 'https://10.8.0.10:8443',
  serverId: '6a1b6b2e-6f1c-4b9a-9a55-2f1e8f0b7c11',
  token: "abc'def",
};

describe('agentInstall', () => {
  it('quotes for PowerShell by doubling single quotes', () => {
    expect(psQuote("it's")).toBe("'it''s'");
  });

  it('quotes for sh by closing and escaping single quotes', () => {
    expect(shQuote("it's")).toBe(`'it'\\''s'`);
  });

  it('builds the Windows Server command with TLS 1.2 and the installer from the BIM', () => {
    const { windows } = installCommands(input);
    expect(windows).toBe(
      "[Net.ServicePointManager]::SecurityProtocol = 'Tls12'; " +
        "& ([scriptblock]::Create((irm 'https://bim.exemplo.com.br/agent/install.ps1'))) " +
        "-Bim 'https://bim.exemplo.com.br' -Grpc 'https://10.8.0.10:8443' " +
        "-ServerId '6a1b6b2e-6f1c-4b9a-9a55-2f1e8f0b7c11' -Token 'abc''def'",
    );
  });

  it('adds -SqlServer for a Windows server with SQL Server (SDD §30, D59)', () => {
    const { windows } = installCommands({ ...input, sqlServer: true });
    expect(windows.endsWith("-Token 'abc''def' -SqlServer")).toBe(true);
    expect(installCommands(input).windows).not.toContain('-SqlServer');
  });

  it('builds the Linux command piping the installer to sudo sh', () => {
    const { linux } = installCommands(input);
    expect(linux).toBe(
      "curl -fsSL 'https://bim.exemplo.com.br/agent/install.sh' | sudo sh -s -- " +
        "--bim 'https://bim.exemplo.com.br' --grpc 'https://10.8.0.10:8443' " +
        `--server-id '6a1b6b2e-6f1c-4b9a-9a55-2f1e8f0b7c11' --token 'abc'\\''def'`,
    );
  });

  it('keeps the manual environment variables as a fallback', () => {
    expect(installCommands(input).env).toBe(
      'Agent__ServerUrl=https://bim.exemplo.com.br/\nAgent__ServerId=6a1b6b2e-6f1c-4b9a-9a55-2f1e8f0b7c11\n' +
        "Agent__EnrollmentToken=abc'def\nAgent__GrpcUrl=https://10.8.0.10:8443",
    );
  });

  it('falls back to the panel host on 8443 when the BIM has no public gateway URL', () => {
    const { windows } = installCommands({ ...input, grpcUrl: null });
    expect(windows).toContain("-Grpc 'https://bim.exemplo.com.br:8443'");
  });
});
