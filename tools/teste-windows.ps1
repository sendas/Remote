# Teste de ponta a ponta em Windows (corre no GitHub antes de publicar cada versão; se falhar, a versão não é
# publicada e o servidor da escola não a recebe). Usa os programas verdadeiros: servidor como serviço, reencaminhador,
# agente "leve" por todos os caminhos, instalação, atualização do agente e troca de versão do servidor com reposição.
# ATENÇÃO: instala e remove serviços e ficheiros. Só para máquinas de teste.
$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'Só corre no GitHub Actions (variável CI).' }
$env:NODE_TLS_REJECT_UNAUTHORIZED = '0'; $env:NODE_NO_WARNINGS = '1'
$root = Split-Path $PSScriptRoot
$T = Join-Path $env:RUNNER_TEMP 'sv'; $srv = "$T\srv"; $dep = "$T\deploy"; $pen = "$T\pen"
$pd = "$env:ProgramData\ClassroomAgent"; $pf = "$env:ProgramFiles\ClassroomAgent"
$pc = $env:COMPUTERNAME

function Passo($t) { Write-Host "`n=== $t ===" -ForegroundColor Cyan }
function Registos {
    foreach ($f in "$pd\agent.log", "$pd\instalar.log", "$T\relay.txt") { if (Test-Path $f) { Write-Host "--- $f"; Get-Content $f -Tail 40 } }
    Get-WinEvent -LogName Application -MaxEvents 40 -EA SilentlyContinue | Where-Object ProviderName -match 'ClassroomServer|\.NET Runtime|Application Error' |
        Select-Object -First 6 | ForEach-Object { "$($_.TimeCreated) $($_.Message)" }
}
function Consola($s, $c) { node "$root\tools\teste-consola.mjs" $s $pc $c; if ($LASTEXITCODE) { Registos; throw "Falhou: $c" } }
function EsperaServidor {
    foreach ($i in 1..40) { try { Invoke-RestMethod https://127.0.0.1:8443/api/brand -SkipCertificateCheck -TimeoutSec 5 | Out-Null; return } catch { $e = $_; Start-Sleep 1 } }
    Registos; Get-Service ClassroomServer; netstat -ano | findstr 8443; throw "O servidor não responde: $e"
}
function Json($o, $f) { $o | ConvertTo-Json -Depth 5 | Set-Content $f -Encoding utf8 }
function Hash($f) { (Get-FileHash $f).Hash }

Passo 'Servidor como serviço'
New-Item $dep, "$dep\dotnet", $pen, $pd -ItemType Directory -Force | Out-Null
Copy-Item "$root\publish\server" $srv -Recurse
Copy-Item "$root\publish\agent\leve" "$dep\leve" -Recurse
Copy-Item "$root\publish\agent\leve" "$pen\leve" -Recurse
'x' | Set-Content "$dep\dotnet\ndp48-x86-x64-allos-enu.exe"   # evita descarregar o .NET verdadeiro
& "$srv\ClassroomServer.exe" add-teacher teste palavra-passe-de-teste | Out-Null
$cfgFile = "$srv\data\classroom-server.json"
$cfg = Get-Content $cfgFile -Raw | ConvertFrom-Json
$cfg.StudentLogins = $env:USERNAME   # senão os PCs "Por atribuir" ficam (e bem) escondidos
$cfg.DeployDir = $dep; $cfg.AutoUpdate = $false; $cfg.TlsEngine = 'managed'   # o motor usado no Server 2008 R2
Json $cfg $cfgFile
$pin = (& "$srv\ClassroomServer.exe" show-pin | Select-Object -Last 1).Trim()
New-Service ClassroomServer -BinaryPathName "`"$srv\ClassroomServer.exe`"" | Out-Null
Start-Service ClassroomServer
EsperaServidor

Passo 'Cópia de segurança'
$copias = "$env:ProgramData\SalaViva\copias"
foreach ($i in 1..40) { if (Get-ChildItem $copias -Filter *.zip -EA SilentlyContinue) { break }; Start-Sleep 1 }
$zip = Get-ChildItem $copias -Filter *.zip | Select-Object -First 1
if (-not $zip) { Registos; throw 'Não fez a cópia de segurança.' }
Expand-Archive $zip.FullName "$T\copia"
foreach ($f in 'classroom-server.json', 'server.pfx') { if ((Hash "$T\copia\$f") -ne (Hash "$srv\data\$f")) { throw "Cópia de segurança errada: $f" } }
$quem = (Get-Acl $zip.FullName).Access | ForEach-Object { $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique
if (($quem -join ',') -ne 'S-1-5-18,S-1-5-32-544') { throw "A cópia de segurança pode ser aberta por: $quem" }

Passo 'Reencaminhador'
Copy-Item "$srv\ClassroomServer.exe" "$T\Reencaminhador.exe"
Start-Process "$T\Reencaminhador.exe" 'relay localhost SalaDeAulaR' -RedirectStandardOutput "$T\relay.txt" -WindowStyle Hidden

$rotas = [ordered]@{
    'pipe'            = @('pipe://localhost/SalaDeAula')
    'HTTPS'           = @('wss://127.0.0.1:8443/ws/agent')
    'reencaminhador'  = @('pipe://servidor-que-nao-existe/SalaDeAula', 'wss://127.0.0.1:1/ws/agent', 'pipe://localhost/SalaDeAulaR')
}
foreach ($r in $rotas.Keys) {
    Passo "Agente por $r"
    Json @{ ServerUrls = $rotas[$r]; EnrollmentKey = $cfg.EnrollmentKey; CertificatePin = $pin; Room = 'Teste'; School = 'EBVG' } "$pd\agent.json"
    $a = Start-Process "$dep\leve\ClassroomAgent.exe" '--console' -PassThru
    $n = $r + '.bin'; $fx = [byte[]]::new(3MB); [Random]::new(1).NextBytes($fx); [IO.File]::WriteAllBytes("$T\$n", $fx)
    try {
        Consola 60 "ligado,thumb,grande,ficheiro=$T\$n"
        $c = Get-ChildItem "$env:PUBLIC\Documents" -Recurse -Filter $n -EA SilentlyContinue | Select-Object -First 1
        if (-not $c -or (Hash $c.FullName) -ne (Hash "$T\$n")) { Registos; throw "O ficheiro não chegou inteiro por $r." }
    } finally { Stop-Process $a -Force -EA SilentlyContinue; Start-Sleep 1 }
}

Passo 'Chave errada não pode parecer ligada'
Remove-Item "$pd\agent.log"
Json @{ ServerUrls = @('pipe://localhost/SalaDeAulaR'); EnrollmentKey = 'errada'; Room = 'Teste' } "$pd\agent.json"
$a = Start-Process "$dep\leve\ClassroomAgent.exe" '--console' -PassThru
Start-Sleep 8; Stop-Process $a -Force
$l = Get-Content "$pd\agent.log" -Raw
if ($l -match 'Ligado a' -or $l -notmatch 'falhou') { $l; throw 'O agente disse que estava ligado com a chave errada.' }

Passo 'Instalação num PC sem sala (Instalar em todos)'
Remove-Item "$pd\*" -Recurse -Force
$inst = @{ ServerUrls = @('pipe://localhost/SalaDeAulaR'); EnrollmentKey = $cfg.EnrollmentKey; CertificatePin = $pin; PastaSalas = ''; SoAbaixoDe = ''; Salas = @('EBVG/Sala X'); InstalarTodos = $false }
Json $inst "$pen\instalar.json"
Start-Process "$pen\leve\ClassroomAgent.exe" '--instalar' -Wait
if (Get-Service ClassroomAgent -EA SilentlyContinue) { throw 'Instalou sem a opção "Instalar em todos".' }
$inst.InstalarTodos = $true; Json $inst "$pen\instalar.json"; Json $inst "$dep\instalar.json"
Start-Process "$pen\leve\ClassroomAgent.exe" '--instalar' -Wait
Consola 60 'ligado,por-atribuir,atual'

Passo 'O agente atualiza-se sozinho pela ligação (sem acesso à partilha)'
Stop-Service ClassroomServer -Force
$novo = "$dep\leve\ClassroomAgent.exe"
$bytes = [IO.File]::ReadAllBytes($novo); [IO.File]::WriteAllBytes($novo, $bytes + [byte[]](0, 0, 0, 0))  # "versão nova"
Start-Service ClassroomServer; EsperaServidor
foreach ($i in 1..60) { if ((Hash "$pf\ClassroomAgent.exe") -eq (Hash $novo)) { break }; Start-Sleep 1 }
if ((Hash "$pf\ClassroomAgent.exe") -ne (Hash $novo)) { Registos; throw 'O agente não se atualizou.' }
Consola 60 'ligado,por-atribuir,atual'

Passo 'Versão nova do servidor que não arranca: repõe a anterior'
$upd = "$srv\data\update"; New-Item $upd, "$T\ma\wwwroot", "$T\boa\wwwroot" -ItemType Directory -Force | Out-Null
$antes = Hash "$srv\ClassroomServer.exe"
Copy-Item "$env:WINDIR\System32\whoami.exe" "$T\ma\ClassroomServer.exe"; 'estragado' | Set-Content "$T\ma\wwwroot\index.html"
& "$T\Reencaminhador.exe" swap-script "$T\ma" $srv $upd
cmd /c "$upd\trocar.cmd" | Out-Null
EsperaServidor
if ((Hash "$srv\ClassroomServer.exe") -ne $antes) { throw 'Não repôs o programa anterior.' }
if ((Get-Content "$srv\wwwroot\index.html" -Raw) -match 'estragado') { throw 'Não repôs a consola anterior.' }
if (-not (Test-Path "$upd\falhou.txt")) { throw 'Não registou a falha.' }

Passo 'Versão nova boa: troca'
Copy-Item "$srv\wwwroot\*" "$T\boa\wwwroot" -Recurse -Force; 'novo' | Set-Content "$T\boa\wwwroot\novo.txt"
Copy-Item "$srv\ClassroomServer.exe" "$T\boa"
& "$T\Reencaminhador.exe" swap-script "$T\boa" $srv $upd
cmd /c "$upd\trocar.cmd" | Out-Null
EsperaServidor
if (-not (Test-Path "$srv\wwwroot\novo.txt") -or (Test-Path "$upd\falhou.txt")) { throw 'A troca não ficou feita.' }
Consola 60 'ligado'

Write-Host "`nTodos os testes passaram." -ForegroundColor Green
