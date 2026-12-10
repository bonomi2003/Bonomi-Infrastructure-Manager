/** Comandos de instalação do agente mostrados depois do cadastro do servidor (SDD §29, D54). */

export interface InstallInput {
  /** Endereço do painel do BIM, como o servidor o alcança (ex.: https://bim.suaempresa.com.br). */
  bimUrl: string;
  /** AgentGateway:PublicUrl do BIM (ex.: https://10.8.0.10:8443); sem ele, o host do painel na 8443. */
  grpcUrl: string | null | undefined;
  serverId: string;
  token: string;
  /** Windows com SQL Server: o instalador configura pastas, firewall e acesso ao SQL sozinho (SDD §30, D59). */
  sqlServer?: boolean;
}

export const psQuote = (v: string) => `'${v.replace(/'/g, "''")}'`;
export const shQuote = (v: string) => `'${v.replace(/'/g, `'\\''`)}'`;

export function installCommands({ bimUrl, grpcUrl, serverId, token, sqlServer }: InstallInput) {
  const bim = bimUrl.replace(/\/+$/, '');
  const grpc = grpcUrl || `https://${new URL(bim).hostname}:8443`;
  const windows =
    "[Net.ServicePointManager]::SecurityProtocol = 'Tls12'; " +
    `& ([scriptblock]::Create((irm ${psQuote(`${bim}/agent/install.ps1`)}))) ` +
    `-Bim ${psQuote(bim)} -Grpc ${psQuote(grpc)} -ServerId ${psQuote(serverId)} -Token ${psQuote(token)}` +
    (sqlServer ? ' -SqlServer' : '');
  const linux =
    `curl -fsSL ${shQuote(`${bim}/agent/install.sh`)} | sudo sh -s -- ` +
    `--bim ${shQuote(bim)} --grpc ${shQuote(grpc)} --server-id ${shQuote(serverId)} --token ${shQuote(token)}`;
  const env = [`Agent__ServerUrl=${bim}/`, `Agent__ServerId=${serverId}`, `Agent__EnrollmentToken=${token}`, `Agent__GrpcUrl=${grpc}`].join('\n');
  return { windows, linux, env };
}
