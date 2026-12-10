<#
.SYNOPSIS
  Instalador do agente do Bonomi Infrastructure Manager para Windows Server (SDD secao 29, D50-D52).

.DESCRIPTION
  Baixa o pacote do proprio BIM, confere o SHA-256, instala em "C:\Program Files\Bonomi\Agent", grava a configuracao em
  "C:\ProgramData\Bonomi\Agent\agent.json" (so Administradores e SYSTEM) e cria o servico "BonomiAgent" (LocalSystem,
  inicio automatico, reinicia sozinho). Reexecutar atualiza o programa e mantem a configuracao e a identidade do agente.
  Funciona no Windows PowerShell 5.1 (padrao do Windows Server) e no PowerShell 7.

.EXAMPLE
  # O comando pronto aparece na tela Servidores depois do cadastro:
  & ([scriptblock]::Create((irm https://bim.exemplo.com.br/agent/install.ps1))) -Bim https://bim.exemplo.com.br `
      -Grpc https://10.8.0.10:8443 -ServerId <id> -Token <token>

.EXAMPLE
  # Servidor SQL: acrescente a conexao e as pastas (pode ser numa segunda execucao; o resto fica como estava).
  ... -SqlConnection "Server=localhost;User Id=bim_agent;Password=...;TrustServerCertificate=True" `
      -BackupDirectory D:\BIM\Backups -InboxDirectory D:\BIM\Inbox -ShippingRoots D:\BIM -PeerPort 8444 -Databases FiadoDigital
  # -Databases: bancos com backup automatico (sem a lista, nenhum; "*" = todos).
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
    [string[]]$Databases,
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
    # Modo de teste: tudo dentro de uma pasta, sem servico, ACL nem firewall.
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
    Say "Removendo o servico e o programa (configuracao e identidade ficam em $StateDir)"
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
    catch { Fail "nao consegui ler $Bim/agent/packages: $($_.Exception.Message)" }
    $entry = @($list.packages | Where-Object { $_.file -eq $name })[0]
    if (-not $entry) { Fail "o BIM nao tem o pacote $name." }
    $Sha256 = $entry.sha256
}
if (-not $Sha256) { Fail 'com -Package, informe tambem -Sha256.' }

Say "Pacote $name (sha256 $Sha256)"
Say "Programa em $InstallDir, configuracao em $ConfigPath"
if (-not $NoStart) { Say "Servico $ServiceName (LocalSystem, automatico, reinicia sozinho)" }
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
    if ($got -ne $Sha256.ToLowerInvariant()) { Fail "SHA-256 do pacote nao confere (esperado $Sha256, veio $got). Nada foi instalado." }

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
        # Pasta da configuracao e da identidade: so SYSTEM (S-1-5-18) e Administradores (S-1-5-32-544), por SID
        # para funcionar com Windows em portugues ("Administradores").
        & icacls.exe $StateDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
        if ($LASTEXITCODE -ne 0) { Fail "nao consegui restringir as permissoes de $StateDir." }
    }

    # So as chaves informadas mudam; o resto do agent.json fica como estava (D51).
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
    elseif (-not $DockerOperations -and -not (Test-Path '\\.\pipe\docker_engine')) {
        $pairs += 'Agent:Docker:Enabled=false'  # servidor sem Docker: nao fica tentando ler o inventario
    }
    $i = 0
    # Aceita lista do PowerShell (-ShippingRoots D:\A, E:\B) ou texto com virgulas (powershell -File ... "D:\A,E:\B").
    foreach ($r in @($ShippingRoots | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() })) { if ($r) { $pairs += "Agent:SqlServer:ShippingRoots:$i=$r"; $i++ } }
    # Backup automatico so dos bancos listados (SDD secao 30, D55); "*" = todos.
    $i = 0
    foreach ($d in @($Databases | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() })) { if ($d) { $pairs += "Agent:SqlServer:Databases:$i=$d"; $i++ } }
    & $Exe configure --config $ConfigPath @pairs | Out-Null
    if ($LASTEXITCODE -ne 0) { Fail "nao consegui gravar $ConfigPath." }

    if (-not $Root) {
        $bin = '"' + $Exe + '"'
        if (-not (Get-Service $ServiceName -ErrorAction SilentlyContinue)) {
            New-Service -Name $ServiceName -BinaryPathName $bin -DisplayName 'Bonomi Infrastructure Agent' -StartupType Automatic `
                -Description 'Agente do Bonomi Infrastructure Manager: metricas, SQL Server, backups e sincronizacao.' | Out-Null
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
            if (-not $ok) { Write-Warning "Nao alcancei $($u.Host):$($u.Port). Confira o tunel WireGuard e o firewall da VPS." }
        }
    } else {
        Say 'Agente instalado (servico nao iniciado).'
    }
}
finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
