<#
.SYNOPSIS
  Instalador do agente do Bonomi Infrastructure Manager para Windows Server (SDD §29, D50–D52).

.DESCRIPTION
  Baixa o pacote do próprio BIM, confere o SHA-256, instala em "C:\Program Files\Bonomi\Agent", grava a configuração em
  "C:\ProgramData\Bonomi\Agent\agent.json" (só Administradores e SYSTEM) e cria o serviço "BonomiAgent" (LocalSystem,
  início automático, reinicia sozinho). Reexecutar atualiza o programa e mantém a configuração e a identidade do agente.
  Funciona no Windows PowerShell 5.1 (padrão do Windows Server) e no PowerShell 7.

.EXAMPLE
  # O comando pronto aparece na tela Servidores depois do cadastro:
  & ([scriptblock]::Create((irm https://bim.exemplo.com.br/agent/install.ps1))) -Bim https://bim.exemplo.com.br `
      -Grpc https://10.8.0.10:8443 -ServerId <id> -Token <token>

.EXAMPLE
  # Servidor SQL: acrescente a conexão e as pastas (pode ser numa segunda execução; o resto fica como estava).
  ... -SqlConnection "Server=localhost;User Id=bim_agent;Password=...;TrustServerCertificate=True" `
      -BackupDirectory D:\BIM\Backups -InboxDirectory D:\BIM\Inbox -ShippingRoots D:\BIM -PeerPort 8444
#>
[CmdletBinding()]
param(
    [string]$Bim,
    [string]$ServerId,
    [string]$Token,
    [string]$Grpc,
    [string]$SqlConnection,
    [string]$BackupDirectory,
    [string]$InboxDirectory,
    [string[]]$ShippingRoots,
    [int]$PeerPort = 0,
    [string]$PeerAllowFrom = 'LocalSubnet',
    [switch]$DockerOperations,
    [string]$Package,
    [string]$Sha256,
    [string]$Root,
    [switch]$NoStart,
    [switch]$DryRun,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'BonomiAgent'
$OnWindows = $env:OS -eq 'Windows_NT'

function Say([string]$Text) { Write-Host "==> $Text" }
function Fail([string]$Text) { Write-Host "ERRO: $Text" -ForegroundColor Red; exit 1 }

if ($Root) {
    # Modo de teste: tudo dentro de uma pasta, sem serviço, ACL nem firewall.
    $InstallDir = Join-Path $Root 'Program Files\Bonomi\Agent'
    $ConfigPath = Join-Path $Root 'ProgramData\Bonomi\Agent\agent.json'
    $StateDir = Join-Path $Root 'ProgramData\Bonomi\Agent'
    $NoStart = $true
} else {
    $InstallDir = Join-Path $env:ProgramFiles 'Bonomi\Agent'
    $ConfigPath = Join-Path $env:ProgramData 'Bonomi\Agent\agent.json'
    $StateDir = Join-Path $env:ProgramData 'Bonomi\Agent'
    if (-not $OnWindows) { Fail 'use install.sh no Linux.' }
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $DryRun -and -not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Fail 'abra o PowerShell como Administrador.'
    }
}
$ExeName = if ($OnWindows) { 'Bonomi.BIM.Agent.exe' } else { 'Bonomi.BIM.Agent' }
$Exe = Join-Path $InstallDir $ExeName
if ($Bim) { $Bim = $Bim.TrimEnd('/') }

if ($Uninstall) {
    Say "Removendo o serviço e o programa (configuração e identidade ficam em $StateDir)"
    if ($DryRun) { exit 0 }
    if (-not $Root -and (Get-Service $ServiceName -ErrorAction SilentlyContinue)) {
        Stop-Service $ServiceName -Force -ErrorAction SilentlyContinue
        & sc.exe delete $ServiceName | Out-Null
        Get-NetFirewallRule -DisplayName 'Bonomi Agent*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    }
    if (Test-Path $InstallDir) { Remove-Item $InstallDir -Recurse -Force }
    Say 'Agente removido.'
    exit 0
}

[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$name = 'bonomi-agent-win-x64.zip'
if (-not $Package) {
    if (-not $Bim) { Fail 'informe -Bim (URL do painel do BIM) ou -Package.' }
    try { $list = Invoke-RestMethod -UseBasicParsing -Uri "$Bim/agent/packages" }
    catch { Fail "não consegui ler $Bim/agent/packages: $($_.Exception.Message)" }
    $entry = @($list.packages | Where-Object { $_.file -eq $name })[0]
    if (-not $entry) { Fail "o BIM não tem o pacote $name." }
    $Sha256 = $entry.sha256
}
if (-not $Sha256) { Fail 'com -Package, informe também -Sha256.' }

Say "Pacote $name (sha256 $Sha256)"
Say "Programa em $InstallDir, configuração em $ConfigPath"
if (-not $NoStart) { Say "Serviço $ServiceName (LocalSystem, automático, reinicia sozinho)" }
if ($PeerPort -gt 0 -and -not $Root) { Say "Firewall: entrada TCP $PeerPort (envio direto entre agentes) a partir de $PeerAllowFrom" }
if ($DryRun) { Say '-DryRun: nada foi alterado.'; exit 0 }

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("bim-agent-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    if (-not $Package) {
        $Package = Join-Path $tmp $name
        try { Invoke-WebRequest -UseBasicParsing -Uri "$Bim/agent/packages/$name" -OutFile $Package }
        catch { Fail "falha ao baixar ${name}: $($_.Exception.Message)" }
    }
    $got = (Get-FileHash -Algorithm SHA256 -Path $Package).Hash.ToLowerInvariant()
    if ($got -ne $Sha256.ToLowerInvariant()) { Fail "SHA-256 do pacote não confere (esperado $Sha256, veio $got). Nada foi instalado." }

    $service = if ($Root) { $null } else { Get-Service $ServiceName -ErrorAction SilentlyContinue }
    if ($service -and $service.Status -ne 'Stopped') {
        Say 'Parando o agente para atualizar'
        Stop-Service $ServiceName -Force
        $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    }
    New-Item -ItemType Directory -Force -Path $InstallDir, $StateDir | Out-Null
    Expand-Archive -Path $Package -DestinationPath $InstallDir -Force
    if (-not $OnWindows) { & chmod 755 $Exe }

    if (-not $Root) {
        # Pasta da configuração e da identidade: só SYSTEM (S-1-5-18) e Administradores (S-1-5-32-544), por SID
        # para funcionar com Windows em português ("Administradores").
        & icacls.exe $StateDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
        if ($LASTEXITCODE -ne 0) { Fail "não consegui restringir as permissões de $StateDir." }
    }

    # Só as chaves informadas mudam; o resto do agent.json fica como estava (D51).
    $pairs = @()
    if ($Bim) { $pairs += "Agent:ServerUrl=$Bim/" }
    if ($ServerId) { $pairs += "Agent:ServerId=$ServerId" }
    if ($Token) { $pairs += "Agent:EnrollmentToken=$Token" }
    if ($Grpc) { $pairs += "Agent:GrpcUrl=$Grpc" }
    if ($SqlConnection) { $pairs += "Agent:SqlServer:ConnectionString=$SqlConnection" }
    if ($BackupDirectory) { $pairs += "Agent:SqlServer:BackupDirectory=$BackupDirectory" }
    if ($InboxDirectory) { $pairs += "Agent:SqlServer:InboxDirectory=$InboxDirectory" }
    if ($PeerPort -gt 0) { $pairs += "Agent:Peer:Port=$PeerPort" }
    if ($DockerOperations) { $pairs += 'Agent:Docker:AllowOperations=true' }
    if ($Root) { $pairs += "Agent:StateDirectory=$StateDir" }
    $i = 0
    # Aceita lista do PowerShell (-ShippingRoots D:\A, E:\B) ou texto com vírgulas (powershell -File ... "D:\A,E:\B").
    foreach ($r in @($ShippingRoots | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() })) { if ($r) { $pairs += "Agent:SqlServer:ShippingRoots:$i=$r"; $i++ } }
    & $Exe configure --config $ConfigPath @pairs | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "não consegui gravar $ConfigPath." }

    if (-not $Root) {
        $bin = '"' + $Exe + '"'
        if (-not (Get-Service $ServiceName -ErrorAction SilentlyContinue)) {
            New-Service -Name $ServiceName -BinaryPathName $bin -DisplayName 'Bonomi Infrastructure Agent' -StartupType Automatic `
                -Description 'Agente do Bonomi Infrastructure Manager: métricas, SQL Server, backups e sincronização.' | Out-Null
        } else {
            & sc.exe config $ServiceName binPath= $bin start= auto | Out-Null
        }
        # Reinicia sozinho se cair: 5 s, 5 s e depois 30 s; o contador zera em 1 dia.
        & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null

        if ($PeerPort -gt 0) {
            $rule = 'Bonomi Agent (envio direto)'
            Get-NetFirewallRule -DisplayName $rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
            New-NetFirewallRule -DisplayName $rule -Direction Inbound -Protocol TCP -LocalPort $PeerPort -RemoteAddress $PeerAllowFrom `
                -Action Allow -Profile Any | Out-Null
        }
    }

    if (-not $NoStart) {
        Start-Service $ServiceName
        (Get-Service $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
        Say 'Agente instalado e rodando. Ele aparece como Online na tela Servidores em alguns segundos.'
        if ($Grpc) {
            $u = [Uri]$Grpc
            $ok = $false
            try { $c = New-Object Net.Sockets.TcpClient; $ok = $c.ConnectAsync($u.Host, $u.Port).Wait(5000) -and $c.Connected; $c.Close() } catch { }
            if (-not $ok) { Write-Warning "Não alcancei $($u.Host):$($u.Port). Confira o túnel WireGuard e o firewall da VPS." }
        }
    } else {
        Say 'Agente instalado (serviço não iniciado).'
    }
}
finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
