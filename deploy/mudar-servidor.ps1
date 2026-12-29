#Requires -RunAsAdministrator
<#
  Muda a SalaViva do ESEQ-SERVER para este servidor (SERVIDOR-PN). Corre SEMPRE no servidor NOVO,
  em PowerShell como administrador do domínio.

    .\mudar-servidor.ps1            # só verifica, não altera nada
    .\mudar-servidor.ps1 -Mudar     # faz a mudança (se algo falhar, volta sozinho ao servidor antigo)
    .\mudar-servidor.ps1 -Partilha  # a instalação automática continua no servidor antigo, com os ficheiros deste (cópia de hora a hora)
    .\mudar-servidor.ps1 -Gpo       # só quando todas as escolas chegarem a este servidor: a instalação automática passa a vir daqui
    .\mudar-servidor.ps1 -Voltar    # desfaz tudo e volta ao servidor antigo
    .\mudar-servidor.ps1 -Diagnostico   # descobre porque é que o reencaminhador não arranca no servidor antigo

  Mantêm-se utilizadores, palavras-passe, salas, chave e certificado. O servidor antigo fica só a
  reencaminhar, para os PCs já instalados continuarem a funcionar sem reinstalar. Nada é apagado lá.
#>
param(
    [switch]$Mudar,
    [switch]$Gpo,
    [switch]$Partilha,
    [switch]$Voltar,
    [switch]$Diagnostico,
    [string]$Antigo = 'ESEQ-SERVER',
    [string]$Relay = 'ebvg-server01',
    [string]$Ip = '10.136.126.250',
    [int]$Porta = 0,                       # 0 = a mesma de agora; se estiver ocupada, 8444
    [string]$NomeGpo = 'Sala de Aula - Agente',
    [switch]$SoFuncoes                     # para os testes automáticos
)
$ErrorActionPreference = 'Stop'
$Dir = 'C:\ClassroomServer'; $Deploy = 'C:\Deploy\SalaDeAula'; $Svc = 'ClassroomServer'; $RelaySvc = 'SalaVivaRelay'
$RelayExe = 'C:\SalaVivaRelay\ClassroomServer.exe'
$Eu = $env:COMPUTERNAME

function Passo($t) { Write-Host ">> $t" -ForegroundColor Cyan }
function Certo($t) { Write-Host "   OK      $t" -ForegroundColor Green }
function Aviso($t) { Write-Host "   AVISO   $t" -ForegroundColor Yellow }
function Erro($t) { Write-Host "   ERRO    $t" -ForegroundColor Red }

function ScExe { # sc.exe sem parar o script quando o serviço não existe
    $ErrorActionPreference = 'Continue'
    (& sc.exe @args 2>&1 | ForEach-Object { "$_" }) -join "`n"
}
function Estado($pc, $s) {
    $o = ScExe "\\$pc" query $s
    if ($o -match '1060') { return 'NAO_EXISTE' }
    if ($o -match ':\s+\d+\s+(RUNNING|STOPPED|START_PENDING|STOP_PENDING)') { return $Matches[1] }
    return 'DESCONHECIDO'
}
function Parar($pc, $s) {
    if ((Estado $pc $s) -eq 'NAO_EXISTE') { return }
    ScExe "\\$pc" stop $s | Out-Null
    foreach ($i in 1..40) { if ((Estado $pc $s) -eq 'STOPPED') { return }; Start-Sleep 1 }
    # preso a parar: terminar só o processo deste serviço
    $id = if ((ScExe "\\$pc" queryex $s) -match 'PID\s+:\s+(\d+)') { [int]$Matches[1] } else { 0 }
    if ($id -gt 0) { $ErrorActionPreference = 'Continue'; & taskkill.exe /s $pc /f /pid $id 2>&1 | Out-Null; Start-Sleep 3 }
    if ((Estado $pc $s) -ne 'STOPPED') { throw "O serviço $s em $pc não parou." }
}
function Arrancar($pc, $s) {
    $saida = ''
    # o primeiro arranque num servidor lento pode passar do limite do Windows (30 s): tenta até 4 vezes
    foreach ($vez in 1..4) {
        if ((Estado $pc $s) -eq 'STOPPED') { $saida = ScExe "\\$pc" start $s }
        foreach ($i in 1..40) {
            $e = Estado $pc $s
            if ($e -eq 'RUNNING') { Start-Sleep 2; if ((Estado $pc $s) -eq 'RUNNING') { return } }
            if ($e -eq 'STOPPED' -and $i -gt 5) { break }
            Start-Sleep 1
        }
    }
    throw "O serviço $s em $pc não arrancou (estado: $(Estado $pc $s)). Resposta do Windows: $($saida -replace '\s+', ' ')"
}
function Copiar($de, $para) {
    $ErrorActionPreference = 'Continue'
    & robocopy.exe $de $para /E /R:3 /W:2 /NFL /NDL /NJH /NJS /NP @args | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "A cópia de $de falhou (robocopy $LASTEXITCODE)." }
}
function PortaAberta($h, $p) {
    $c = New-Object Net.Sockets.TcpClient
    try { $a = $c.BeginConnect($h, $p, $null, $null); return ($a.AsyncWaitHandle.WaitOne(3000) -and $c.Connected) }
    catch { return $false } finally { $c.Close() }
}
# Pergunta "estás aí?" (ping WebSocket) pelo pipe; só responde um servidor SalaViva verdadeiro, mesmo através de um reencaminhador.
function Responde($h, $segundos = 45) {
    $fim = (Get-Date).AddSeconds($segundos)
    do {
        $p = New-Object IO.Pipes.NamedPipeClientStream($h, 'SalaDeAula', [IO.Pipes.PipeDirection]::InOut, [IO.Pipes.PipeOptions]::Asynchronous)
        try {
            $p.Connect(5000)
            $p.Write([byte[]](0x89, 0x80, 1, 2, 3, 4), 0, 6); $p.Flush()
            $b = New-Object byte[] 2
            $r = $p.BeginRead($b, 0, 2, $null, $null)
            if ($r.AsyncWaitHandle.WaitOne(12000) -and $p.EndRead($r) -gt 0 -and $b[0] -eq 0x8A) { return $true }
        }
        catch { } finally { $p.Dispose() }
        Start-Sleep 2
    } while ((Get-Date) -lt $fim)
    return $false
}
function Reencaminhar($pc, $destino, $pipe = '') { # serviço SalaVivaRelay em $pc -> $destino ($pipe: só para ensaiar)
    $bin = "$RelayExe relay $destino $pipe".Trim()
    if ((Estado $pc $RelaySvc) -eq 'NAO_EXISTE') {
        ScExe "\\$pc" create $RelaySvc binPath= $bin start= auto DisplayName= 'SalaViva - reencaminhador' | Out-Null
    } else {
        Parar $pc $RelaySvc
        ScExe "\\$pc" config $RelaySvc binPath= $bin start= auto | Out-Null
    }
    if ((ScExe "\\$pc" qc $RelaySvc) -notmatch "(?m)$([regex]::Escape($bin))\s*$") { throw "Não consegui configurar o reencaminhador em $pc." }
    ScExe "\\$pc" failure $RelaySvc reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
    Arrancar $pc $RelaySvc
}
# Se este servidor não chega ao do reencaminhador, este fica como está (a apontar para o antigo, que passa para aqui).
$RelayDireto = $null
function RelayAcessivel {
    if ($null -eq $script:RelayDireto) { $script:RelayDireto = [bool](Test-Path "\\$Relay\C$\Windows" -ErrorAction SilentlyContinue) }
    $script:RelayDireto
}
function PortaOcupada($p) { [bool](Get-NetTCPConnection -LocalPort $p -State Listen -ErrorAction SilentlyContinue) }

function InstalarAqui($origem, $porta) { # copia dados do servidor antigo (já parado) e arranca o serviço aqui
    $data = "$Dir\data"
    New-Item $data -ItemType Directory -Force | Out-Null
    & icacls.exe $data /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
    Copiar "$origem\data" $data /XD "$origem\data\update"
    $f = "$data\classroom-server.json"
    $t = [IO.File]::ReadAllText($f)
    [IO.File]::WriteAllText($f, ([regex]'"Port"\s*:\s*\d+').Replace($t, "`"Port`": $porta", 1))
    $exe = "$Dir\ClassroomServer.exe"
    if (-not (Get-Service $Svc -ErrorAction SilentlyContinue)) {
        New-Service -Name $Svc -BinaryPathName "`"$exe`"" -DisplayName 'Sala de Aula - Servidor' -StartupType Automatic | Out-Null
    } else { Set-Service $Svc -StartupType Automatic }
    ScExe failure $Svc reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
    $regra = 'Sala de Aula (servidor)'
    $ErrorActionPreference = 'Continue'
    & netsh.exe advfirewall firewall delete rule name="$regra" | Out-Null
    & netsh.exe advfirewall firewall add rule name="$regra" dir=in action=allow protocol=TCP localport=$porta remoteip=10.0.0.0/8,172.16.0.0/12,192.168.0.0/16 | Out-Null
    $ErrorActionPreference = 'Stop'
    Arrancar $Eu $Svc
    foreach ($i in 1..60) { if (PortaAberta '127.0.0.1' $porta) { return }; Start-Sleep 1 }
    throw "O servidor não abriu a porta $porta."
}
function Enderecos($json, $porta) { # endereços que os PCs passam a usar
    $n = [IO.File]::ReadAllText($json).TrimStart([char]0xFEFF) | ConvertFrom-Json
    $n.ServerUrls = @("pipe://$Eu/SalaDeAula", "wss://${Ip}:$porta/ws/agent", "pipe://$Relay/SalaDeAula", "pipe://$Antigo/SalaDeAula")
    [IO.File]::WriteAllText($json, ($n | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding $false))
}
function Partilhar {
    $dn = [string](([ADSI]'LDAP://RootDSE').defaultNamingContext)
    $dom = (New-Object Security.Principal.SecurityIdentifier(([ADSI]"LDAP://$dn").objectSid[0], 0)).Value
    & icacls.exe $Deploy /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "*$dom-512:(OI)(CI)F" "*$dom-515:(OI)(CI)RX" | Out-Null
    if (-not (Get-SmbShare 'SalaDeAula$' -ErrorAction SilentlyContinue)) {
        $nome = { param($s) (New-Object Security.Principal.SecurityIdentifier $s).Translate([Security.Principal.NTAccount]).Value }
        New-SmbShare 'SalaDeAula$' -Path $Deploy -ReadAccess (& $nome 'S-1-1-0') -FullAccess (& $nome 'S-1-5-32-544') | Out-Null
    }
}
function TrocarNoFicheiro($f, $de, $para, $enc) {
    $t = [IO.File]::ReadAllText($f, $enc)
    $n = [regex]::Replace($t, [regex]::Escape("\\$de\"), "\\$para\", 'IgnoreCase')
    $n = [regex]::Replace($n, 'changed="[^"]*"', ('changed="{0:yyyy-MM-dd HH:mm:ss}"' -f (Get-Date)))
    if ($n -eq $t) { return $false }
    [IO.File]::WriteAllText($f, $n, $enc); return $true
}
function MudarGpo($de, $para) {
    $dn = [string](([ADSI]'LDAP://RootDSE').defaultNamingContext)
    $dominio = (Get-WmiObject Win32_ComputerSystem).Domain
    $r = (New-Object DirectoryServices.DirectorySearcher([ADSI]"LDAP://CN=Policies,CN=System,$dn", "(&(objectClass=groupPolicyContainer)(displayName=$NomeGpo))")).FindOne()
    if (-not $r) { throw "Não encontro a GPO '$NomeGpo'." }
    $ad = $r.GetDirectoryEntry()
    $pol = "\\$dominio\SYSVOL\$dominio\Policies\$([string]$ad.Properties['cn'][0])"
    $copia = "$Dir\data\gpo-antes-{0:yyyyMMdd-HHmmss}" -f (Get-Date)
    Copiar $pol $copia
    $mudou = $false
    $ini = "$pol\Machine\Scripts\scripts.ini"; $xml = "$pol\Machine\Preferences\ScheduledTasks\ScheduledTasks.xml"
    foreach ($x in @(@($ini, [Text.Encoding]::Unicode), @($xml, (New-Object Text.UTF8Encoding $false)))) {
        if ((Test-Path $x[0]) -and [IO.File]::ReadAllText($x[0], $x[1]) -match [regex]::Escape("\\$de\")) {
            if (TrocarNoFicheiro $x[0] $de $para $x[1]) { $mudou = $true }
        }
    }
    if (-not $mudou) { Certo "A GPO não aponta para $de; nada a mudar."; return }
    $v = [int]$ad.Properties['versionNumber'][0] + 1
    $ad.Put('versionNumber', $v); $ad.SetInfo()
    (Get-Content "$pol\GPT.INI") -replace '^Version=\d+', "Version=$v" | Set-Content "$pol\GPT.INI" -Encoding ASCII
    Certo "GPO aponta para \\$para (cópia da anterior em $copia)"
}

function Verificar { # devolve a porta a usar; termina se houver um impedimento
    $falhas = 0
    Passo "Verificações em $Eu (não altera nada)"
    $cs = Get-WmiObject Win32_ComputerSystem; $os = Get-WmiObject Win32_OperatingSystem
    Write-Host "   $($os.Caption), domínio $($cs.Domain), $([math]::Round((Get-PSDrive C).Free / 1GB)) GB livres"
    if ($Eu -ieq $Antigo -or $Eu -ieq $Relay) { throw "Estás no $Eu. Corre isto no servidor NOVO (SERVIDOR-PN)." }
    if (@(Get-WmiObject Win32_NetworkAdapterConfiguration -Filter 'IPEnabled=True' | ForEach-Object { $_.IPAddress }) -contains $Ip) { Certo "Endereço $Ip" }
    else { Erro "Este servidor não tem o endereço $Ip"; $falhas++ }
    if ((Get-PSDrive C).Free -lt 3GB) { Erro 'Menos de 3 GB livres no disco C:'; $falhas++ }

    if (Test-Path "\\$Antigo\C$\Windows") { Certo "Acesso de administrador a $Antigo" }
    else { Erro "Sem acesso a \\$Antigo\C$ (entra com uma conta de administrador do domínio)"; $falhas++ }
    $direto = RelayAcessivel
    if ($direto) { Certo "Acesso de administrador a $Relay" }
    else { Aviso "Sem acesso ao ${Relay}: não é alterado; continua a passar pelo $Antigo, que tem de ficar ligado" }
    $p = 8443
    $j = "\\$Antigo\C$\ClassroomServer\data\classroom-server.json"
    if (Test-Path $j) {
        $c = [IO.File]::ReadAllText($j) | ConvertFrom-Json
        $p = [int]$c.Port
        Certo "SalaViva encontrada no $Antigo ($(@($c.Teachers).Count) utilizadores)"
        if ($c.CertificatePath) { Erro "Usa um certificado próprio ($($c.CertificatePath)), que é preciso copiar à mão"; $falhas++ }
    } else { Erro "Não encontro a SalaViva no $Antigo"; $falhas++ }
    if (Test-Path "\\$Antigo\C$\Deploy\SalaDeAula\instalar.json") { Certo 'Pasta de instalação encontrada' }
    else { Erro "Não encontro C:\Deploy\SalaDeAula\instalar.json no $Antigo"; $falhas++ }
    Write-Host "   Serviços: $Antigo $Svc=$(Estado $Antigo $Svc) | $Relay $RelaySvc=$(if ($direto) { Estado $Relay $RelaySvc } else { 'não alterado' }) | $Eu $Svc=$(Estado $Eu $Svc)"
    if ($direto -and (Estado $Relay $RelaySvc) -eq 'NAO_EXISTE') { Erro "O reencaminhador não existe no $Relay"; $falhas++ }

    if ($Porta) { $p = $Porta }
    if ((Estado $Eu $Svc) -ne 'RUNNING' -and (PortaOcupada $p)) {
        $q = (Get-NetTCPConnection -LocalPort $p -State Listen | Select-Object -First 1).OwningProcess
        Aviso "A porta $p já é usada por '$((Get-Process -Id $q -ErrorAction SilentlyContinue).ProcessName)'"
        if (-not $Porta) { $p = 8444 }
        if (PortaOcupada $p) { Erro "A porta $p também está ocupada (escolhe outra com -Porta)"; $falhas++ }
    }
    Certo "Porta da consola: $p"

    # os reencaminhadores têm de chegar a este servidor pela 445
    foreach ($pc in @($Antigo) + @(if ($direto) { $Relay })) {
        try {
            $ok = Invoke-Command -ComputerName $pc -ArgumentList $Ip -ErrorAction Stop -ScriptBlock {
                param($h) $c = New-Object Net.Sockets.TcpClient
                try { $a = $c.BeginConnect($h, 445, $null, $null); $a.AsyncWaitHandle.WaitOne(3000) -and $c.Connected } catch { $false } finally { $c.Close() }
            }
            if ($ok) { Certo "$pc chega a este servidor pela porta 445" } else { Erro "$pc NÃO chega a este servidor pela porta 445"; $falhas++ }
        } catch { Aviso "Não consegui testar a porta 445 a partir do $pc (é confirmado durante a mudança)" }
    }

    $iis = Get-Service W3SVC -ErrorAction SilentlyContinue
    if ($iis -and $iis.Status -eq 'Running') { Aviso 'O IIS está LIGADO neste servidor (era por aí que vinham os ataques)' }
    else { Certo 'IIS desligado ou não instalado' }
    if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') { Aviso 'Falta reiniciar este servidor para concluir as atualizações' }
    $kb = @(Get-HotFix | Where-Object { $_.InstalledOn -ge [datetime]'2026-12-08' })
    if ($kb.Count) { Certo "Atualizações desde 8/12/2026: $(($kb | ForEach-Object { $_.HotFixID }) -join ', ')" }
    else { Aviso 'Nenhuma atualização do Windows instalada desde 8/12/2026' }

    Write-Host ''
    if ($falhas) { throw "$falhas problema(s) a resolver antes de mudar. Nada foi alterado." }
    Write-Host 'Tudo pronto para mudar.' -ForegroundColor Green
    return $p
}

# Tarefa no servidor da partilha antiga que, de hora a hora, copia de $origem (agente, instalar.json com salas e endereços).
# Não copia os relatórios nem o instalar.cmd, que tem o nome do servidor onde os PCs escrevem o relatório.
$TarefaPartilha = 'SalaVivaPartilha'
function CriarTarefaPartilha($pc, $origem, $destino) {
    $ErrorActionPreference = 'Continue'
    $cmd = "robocopy.exe $origem $destino /E /XD relatorios /XF instalar.cmd /R:2 /W:5 /NP /LOG:C:\SalaVivaRelay\partilha.log"
    $o = & schtasks.exe /create /s $pc /tn $TarefaPartilha /ru SYSTEM /sc hourly /tr $cmd /f 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE) { throw "Não consegui criar a tarefa em ${pc}: $o" }
    $o = & schtasks.exe /run /s $pc /tn $TarefaPartilha 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE) { throw "Não consegui correr a tarefa em ${pc}: $o" }
}
# E o contrário: os relatórios que os PCs escrevem no servidor antigo passam para a partilha do novo (só os mais recentes).
$TarefaRelatorios = 'SalaVivaRelatorios'
function CriarTarefaRelatorios($pc, $origem, $destino) {
    $ErrorActionPreference = 'Continue'
    $cmd = "robocopy.exe $origem $destino *.log /XO /R:2 /W:5 /NP /LOG:C:\SalaVivaRelay\relatorios.log"
    $o = & schtasks.exe /create /s $pc /tn $TarefaRelatorios /ru SYSTEM /sc hourly /tr $cmd /f 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE) { throw "Não consegui criar a tarefa em ${pc}: $o" }
    $o = & schtasks.exe /run /s $pc /tn $TarefaRelatorios 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE) { throw "Não consegui correr a tarefa em ${pc}: $o" }
}
function RelatoriosPassaram($a, $b, $segundos = 90) { # todos os relatórios de $a já existem em $b
    $fim = (Get-Date).AddSeconds($segundos)
    do {
        $falta = @(Get-ChildItem $a -Filter *.log | Where-Object { -not (Test-Path (Join-Path $b $_.Name)) })
        if (-not $falta.Count) { return $true }
        Start-Sleep 2
    } while ((Get-Date) -lt $fim)
    return $false
}
function ApagarTarefaPartilha($pc) {
    $ErrorActionPreference = 'Continue'
    foreach ($t in $TarefaPartilha, $TarefaRelatorios) {
        & schtasks.exe /query /s $pc /tn $t 2>&1 | Out-Null
        if ($LASTEXITCODE) { continue }
        & schtasks.exe /delete /s $pc /tn $t /f 2>&1 | Out-Null
        if ($LASTEXITCODE) { throw "Não consegui apagar a tarefa $t em $pc." }
    }
}
function PastasIguais($a, $b, $segundos = 90) { # instalar.json e agente iguais nos dois lados
    $fim = (Get-Date).AddSeconds($segundos)
    do {
        $dif = @(@(Get-Item "$a\instalar.json") + @(Get-ChildItem "$a\leve" -File) | Where-Object {
            $f = $b + $_.FullName.Substring($a.Length)
            try { -not (Test-Path $f) -or (Get-FileHash $_.FullName).Hash -ne (Get-FileHash $f).Hash } catch { $true }
        })
        if (-not $dif.Count) { return $true }
        Start-Sleep 5
    } while ((Get-Date) -lt $fim)
    Aviso "Ficheiros diferentes: $(($dif | ForEach-Object { $_.Name }) -join ', ')"
    return $false
}

function VoltarAtras {
    $mal = 0
    $passos = @(
        @("Parar a SalaViva em $Eu", { if ((Estado $Eu $Svc) -ne 'NAO_EXISTE') { Parar $Eu $Svc; ScExe config $Svc start= disabled | Out-Null } }),
        @("Parar o reencaminhador do $Antigo", { if ((Estado $Antigo $RelaySvc) -ne 'NAO_EXISTE') { Parar $Antigo $RelaySvc; ScExe "\\$Antigo" config $RelaySvc start= disabled | Out-Null } }),
        @("Parar a cópia da pasta de instalação no $Antigo", { ApagarTarefaPartilha $Antigo }),
        # passagem da consola (netsh portproxy) criada depois da mudança: ocupava a porta da SalaViva antiga
        @("Retirar a passagem da consola do $Antigo", { Invoke-WmiMethod -ComputerName $Antigo -Class Win32_Process -Name Create -ArgumentList 'netsh.exe interface portproxy delete v4tov4 listenaddress=10.114.80.251 listenport=8443' | Out-Null; Start-Sleep 5 }),
        @("Ligar a SalaViva no $Antigo", { ScExe "\\$Antigo" config $Svc start= auto | Out-Null; Arrancar $Antigo $Svc }),
        @("$Relay aponta para $Antigo", { if (RelayAcessivel) { Reencaminhar $Relay $Antigo } else { Aviso "Sem acesso ao ${Relay}: não alterado" } }),
        @("GPO volta a apontar para $Antigo", { MudarGpo $Eu $Antigo })
    )
    foreach ($x in $passos) { Passo $x[0]; try { & $x[1] } catch { Erro $_.Exception.Message; $mal++ } }
    if ((Responde $Antigo) -and -not $mal) { Write-Host "=== De volta ao $Antigo ===" -ForegroundColor Green }
    else { Write-Host "=== ATENÇÃO: houve erros a voltar. Copia este texto todo e envia-o. ===" -ForegroundColor Red }
}

# Experimenta o reencaminhador no servidor antigo com outro nome de pipe, sem parar a SalaViva.
# Resultado curto, para caber numa fotografia.
function Processo($pc, $comando, $segundos) { # corre em $pc e devolve o que escreveu
    $f = 'SalaVivaRelay\teste.txt'
    Remove-Item "\\$pc\C$\$f" -Force -ErrorAction SilentlyContinue
    $r = Invoke-WmiMethod -ComputerName $pc -Class Win32_Process -Name Create -ArgumentList "cmd.exe /c $comando > C:\$f 2>&1"
    if ($r.ReturnValue -ne 0) { return "não foi lançado (código $($r.ReturnValue))" }
    Start-Sleep $segundos
    $x = @(Get-WmiObject Win32_Process -ComputerName $pc -Filter "Name='ClassroomServer.exe'" | Where-Object { $_.CommandLine -match 'SalaVivaTeste' })
    if ($x.Count) { $x | ForEach-Object { [void]$_.Terminate() }; Start-Sleep 2 }
    $t = (@(Get-Content "\\$pc\C$\$f" -ErrorAction SilentlyContinue | Where-Object { $_.Trim() } | Select-Object -First 6) -join ' ') -replace '\s+', ' '
    if ($t.Length -gt 400) { $t = $t.Substring(0, 400) }
    if ($x.Count) { 'FUNCIONOU' } else { "TERMINOU SOZINHO: $t" }
}
function Diagnosticar {
    $ErrorActionPreference = 'Continue'
    $pc = $Antigo; $inicio = (Get-Date).AddSeconds(-5)
    "SalaViva no ${pc}: $(Estado $pc $Svc)"
    "Ficheiros: " + (@(Get-ChildItem "\\$pc\C$\ClassroomServer" | ForEach-Object { $_.Name }) -join ', ')
    "Rede até ${Ip}: " + $(
        Invoke-WmiMethod -ComputerName $pc -Class Win32_Process -Name Create -ArgumentList "cmd.exe /c net view \\$Ip > C:\SalaVivaRelay\rede.txt 2>&1" | Out-Null
        Start-Sleep 12
        (@(Get-Content "\\$pc\C$\SalaVivaRelay\rede.txt" -ErrorAction SilentlyContinue | Where-Object { $_.Trim() } | Select-Object -First 2) -join ' '))
    "Teste 1 (pasta do reencaminhador): " + (Processo $pc "C:\SalaVivaRelay\ClassroomServer.exe relay $Eu SalaVivaTeste" 15)
    "Teste 2 (pasta da SalaViva): " + (Processo $pc "C:\ClassroomServer\ClassroomServer.exe relay $Eu SalaVivaTeste" 15)
    # teste 3: como serviço, que é como falhou
    $antes = if ((ScExe "\\$pc" qc $RelaySvc) -match 'BINARY_PATH_NAME\s*:\s*(.+)') { $Matches[1].Trim() } else { '' }
    if ($antes -and (Estado $pc $RelaySvc) -eq 'STOPPED') {
        ScExe "\\$pc" config $RelaySvc binPath= "$RelayExe relay $Eu SalaVivaTeste" start= demand | Out-Null
        try { Arrancar $pc $RelaySvc; Start-Sleep 5; "Teste 3 (como serviço): $(Estado $pc $RelaySvc)" }
        catch { "Teste 3 (como serviço): $($_.Exception.Message)" }
        try { Parar $pc $RelaySvc } catch { $_.Exception.Message }
        ScExe "\\$pc" config $RelaySvc binPath= $antes start= disabled | Out-Null
    } else { "Teste 3: não feito (serviço $(Estado $pc $RelaySvc))" }
    $t = [Management.ManagementDateTimeConverter]::ToDmtfDateTime($inicio)
    Get-WmiObject Win32_NTLogEvent -ComputerName $pc -Filter "TimeGenerated>='$t' AND EventType<=2 AND (Logfile='System' OR Logfile='Application')" |
        Where-Object { "$($_.Message) $($_.InsertionStrings)" -match 'SalaViva|ClassroomServer' } | Select-Object -First 4 | ForEach-Object {
            $m = "$($_.Message) $($_.InsertionStrings)" -replace '\s+', ' '
            "Registo [$($_.EventCode)]: " + $m.Substring(0, [math]::Min(500, $m.Length))
        }
    Remove-Item "\\$pc\C$\SalaVivaRelay\teste.txt", "\\$pc\C$\SalaVivaRelay\rede.txt" -Force -ErrorAction SilentlyContinue
    "SalaViva no $pc no fim: $(Estado $pc $Svc)"
}

if ($SoFuncoes) { return }

if ($Diagnostico) {
    Write-Host 'A testar no servidor antigo, sem parar a SalaViva. Demora cerca de 2 minutos...' -ForegroundColor Cyan
    Diagnosticar | ForEach-Object { Write-Host "* $_" }
    Write-Host '=== FIM: tira uma fotografia a este texto ===' -ForegroundColor Green
    return
}

if ($Voltar) {
    Write-Host "Volta a SalaViva para o $Antigo. O que foi mudado na consola depois da mudança (utilizadores, salas) não passa para lá." -ForegroundColor Yellow
    if ((Read-Host 'Escreve VOLTAR para continuar') -cne 'VOLTAR') { return }
    VoltarAtras; return
}
if ($Partilha) {
    if ($Eu -ieq $Antigo) { throw "Estás no $Eu. Corre isto no servidor NOVO." }
    if (-not (Responde $Eu 10)) { throw "A SalaViva não está a correr em $Eu." }
    $novos = @(([IO.File]::ReadAllText("$Deploy\instalar.json") | ConvertFrom-Json).ServerUrls)
    if ($novos -notcontains "pipe://$Antigo/SalaDeAula") { throw "Falta o endereço do $Antigo em $Deploy\instalar.json. Nada foi alterado." }
    Passo "Dar leitura da pasta de instalação aos servidores do domínio"
    $dn = [string](([ADSI]'LDAP://RootDSE').defaultNamingContext)
    $dom = (New-Object Security.Principal.SecurityIdentifier(([ADSI]"LDAP://$dn").objectSid[0], 0)).Value
    & icacls.exe $Deploy /grant "*$dom-516:(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE) { throw 'Não consegui mudar as permissões.' }
    Passo "Guardar o instalar.json antigo do $Antigo"
    $velho = "\\$Antigo\C$\Deploy\SalaDeAula"
    if (-not (Test-Path "$velho\instalar.json.antes-pn")) { Copy-Item "$velho\instalar.json" "$velho\instalar.json.antes-pn" }
    Passo "Copiar para o $Antigo, agora e de hora a hora"
    CriarTarefaPartilha $Antigo "\\$Eu\SalaDeAula$" $Deploy
    if (-not (PastasIguais $Deploy $velho)) { throw "A cópia não ficou completa. Os PCs continuam a funcionar; envia este texto." }
    Certo "Pasta de instalação do $Antigo igual à deste servidor"
    Passo "Trazer para aqui os relatórios que os PCs escrevem no $Antigo"
    $rel = "$Deploy\relatorios"
    if ((Test-Path $rel) -and (Get-SmbShare 'SalaVivaRelatorios$' -ErrorAction SilentlyContinue)) {
        & icacls.exe $rel /grant "*$dom-516:(OI)(CI)M" | Out-Null
        if ($LASTEXITCODE) { throw 'Não consegui mudar as permissões dos relatórios.' }
        $dcs = (New-Object Security.Principal.SecurityIdentifier "$dom-516").Translate([Security.Principal.NTAccount]).Value
        Grant-SmbShareAccess 'SalaVivaRelatorios$' -AccountName $dcs -AccessRight Change -Force | Out-Null
        CriarTarefaRelatorios $Antigo "$Deploy\relatorios" "\\$Eu\SalaVivaRelatorios$"
        if (RelatoriosPassaram "$velho\relatorios" $rel) { Certo 'Relatórios visíveis na consola' }
        else { Write-Host 'Os relatórios ainda não chegaram todos. Não afeta a instalação; envia este texto.' -ForegroundColor Yellow }
    } else { Write-Host 'Não há partilha de relatórios neste servidor. Não afeta a instalação.' -ForegroundColor Yellow }
    Write-Host '=== Feito ===' -ForegroundColor Green
    Write-Host 'Os PCs das salas ativas atualizam-se quando ligarem ou em cerca de 90 minutos.'
    return
}
if ($Gpo) {
    if (-not (Responde $Eu 10)) { throw "A SalaViva não está a correr em $Eu. Faz primeiro -Mudar." }
    if (-not (RelayAcessivel)) { throw "A escola do $Relay ainda não chega a este servidor: com -Gpo, os PCs de lá deixavam de poder instalar. Usa -Partilha. Nada foi alterado." }
    Passo 'Instalação automática (GPO)'
    MudarGpo $Antigo $Eu
    Write-Host 'Os PCs passam a usar este servidor no próximo arranque ou em cerca de 90 minutos.' -ForegroundColor Green
    return
}

$porta = Verificar
if (-not $Mudar) { Write-Host 'Para mudar: corre o mesmo comando com -Mudar no fim.'; return }

Write-Host ''
Write-Host "Vai parar a SalaViva no $Antigo e ligá-la em $Eu. As consolas e os PCs ficam sem ligação alguns minutos." -ForegroundColor Yellow
if ((Read-Host 'Escreve MUDAR para continuar') -cne 'MUDAR') { Write-Host 'Nada foi alterado.'; return }

$origem = "\\$Antigo\C$\ClassroomServer"
$comecou = $false
try {
    if ((Estado $Eu $Svc) -ne 'NAO_EXISTE') { Parar $Eu $Svc }
    if (Test-Path $Dir) {
        $guardar = "$Dir-antes-{0:yyyyMMdd-HHmmss}" -f (Get-Date)
        Passo "Já existia $Dir; fica guardada em $guardar"
        Move-Item $Dir $guardar
    }
    Passo 'A copiar o programa e a pasta de instalação'
    Copiar $origem $Dir /XD "$origem\data"
    Copiar "\\$Antigo\C$\Deploy\SalaDeAula" $Deploy
    Enderecos "$Deploy\instalar.json" $porta
    Partilhar
    New-Item "\\$Antigo\C$\SalaVivaRelay" -ItemType Directory -Force | Out-Null
    Copy-Item "$origem\ClassroomServer.exe" "\\$Antigo\C$\SalaVivaRelay\ClassroomServer.exe" -Force
    # ensaio com outro nome, ainda com a SalaViva antiga a funcionar: se falhar, ninguém fica sem ligação
    Passo "A ensaiar o reencaminhador no $Antigo (a SalaViva continua a funcionar)"
    Reencaminhar $Antigo $Eu 'SalaVivaTeste'
    Certo "Reencaminhador arranca no $Antigo"

    $comecou = $true
    Passo "A parar a SalaViva no $Antigo"
    Parar $Antigo $Svc
    ScExe "\\$Antigo" config $Svc start= disabled | Out-Null
    Passo "A copiar os dados e a ligar a SalaViva em $Eu"
    InstalarAqui $origem $porta
    if (-not (Responde $Eu)) { throw "A SalaViva não responde em $Eu." }
    Certo "SalaViva a responder em $Eu"
    foreach ($pc in @($Antigo) + @(if (RelayAcessivel) { $Relay })) {
        Passo "$pc passa a reencaminhar para $Eu"
        Reencaminhar $pc $Eu
        if (-not (Responde $pc)) { throw "O caminho por $pc não chega a $Eu (porta 445 fechada?)." }
        Certo "Caminho por $pc a funcionar"
    }
}
catch {
    Erro $_.Exception.Message
    if ($comecou) { Write-Host "A voltar ao $Antigo..." -ForegroundColor Yellow; VoltarAtras }
    else {
        try { Parar $Antigo $RelaySvc; ScExe "\\$Antigo" config $RelaySvc start= disabled | Out-Null } catch { }
        Write-Host "A SalaViva continua no $Antigo, sem interrupção."
    }
    return
}
Write-Host ''
Write-Host '=== Mudança feita ===' -ForegroundColor Green
Write-Host "Consola nova : https://${Ip}:$porta/"
Write-Host 'Utilizadores e palavras-passe são os mesmos.'
Write-Host 'Depois de testar com PCs: corre com -Partilha. Se algo correr mal: corre com -Voltar.'
