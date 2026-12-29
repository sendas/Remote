# Testa as peças de deploy\mudar-servidor.ps1 num Windows de teste (só GitHub Actions), em Windows PowerShell 5.1.
# A mesma máquina faz de servidor antigo e novo. Não cobre o que precisa de domínio: partilha, GPO e outros servidores.
$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'Só corre no GitHub Actions (variável CI).' }
$root = Split-Path $PSScriptRoot; $T = "$env:RUNNER_TEMP\mud"
New-Item $T -ItemType Directory -Force | Out-Null
[Net.ServicePointManager]::SecurityProtocol = 'Tls12'; $ProgressPreference = 'SilentlyContinue'
Invoke-WebRequest https://github.com/sendas/Remote/releases/download/auto/SalaViva-Servidor.zip -OutFile "$T\s.zip" -UseBasicParsing
Expand-Archive "$T\s.zip" "$T\antigo"
. "$root\deploy\mudar-servidor.ps1" -SoFuncoes
function Confirma($c, $t) { if (-not $c) { throw "FALHOU: $t" }; Write-Host "ok  $t" -ForegroundColor Green }

$exe = "$T\antigo\ClassroomServer.exe"
& $exe add-teacher teste palavra-passe-de-teste | Out-Null
$pin = (& $exe show-pin | Select-Object -Last 1).Trim(); $chave = (& $exe show-key | Select-Object -Last 1).Trim()
New-Item "$T\antigo\data\update" -ItemType Directory -Force | Out-Null; 'x' | Set-Content "$T\antigo\data\update\estado.json"

Confirma ((Estado $Eu 'NaoHa') -eq 'NAO_EXISTE') 'serviço inexistente'
Confirma (-not (Responde $Eu 1)) 'sem servidor não responde'

$origem = "\\$Eu\" + "$T\antigo".Replace(':', '$')
Copiar $origem $Dir /XD "$origem\data"
Confirma ((Test-Path "$Dir\wwwroot\index.html") -and -not (Test-Path "$Dir\data")) 'programa copiado pela rede, sem dados'
InstalarAqui $origem 8444
Confirma (Responde $Eu 30) 'servidor responde pelo pipe'
Confirma ((& "$Dir\ClassroomServer.exe" show-pin | Select-Object -Last 1).Trim() -eq $pin) 'mesmo certificado'
Confirma ((& "$Dir\ClassroomServer.exe" show-key | Select-Object -Last 1).Trim() -eq $chave) 'mesma chave'
Confirma ((& "$Dir\ClassroomServer.exe" list-teachers) -match 'teste') 'mesmos utilizadores'
Confirma (-not ((Test-Path "$Dir\data\update\estado.json") -and (Get-Content "$Dir\data\update\estado.json") -eq 'x')) 'estado das atualizações não copiado'
Confirma ((netsh advfirewall firewall show rule name="Sala de Aula (servidor)" | Out-String) -match '8444') 'firewall'
Confirma (PortaOcupada 8444) 'deteta porta ocupada'

Parar $Eu $Svc
Confirma ((Estado $Eu $Svc) -eq 'STOPPED') 'parar'
New-Item 'C:\SalaVivaRelay' -ItemType Directory -Force | Out-Null
Copy-Item $exe $RelayExe
Reencaminhar $Eu 'servidor-que-nao-existe'
Confirma (-not (Responde $Eu 5)) 'reencaminhador sem destino não engana o teste'
Reencaminhar $Eu $Eu 'SalaVivaTeste'
Confirma ((ScExe "\\$Eu" qc $RelaySvc) -match "relay $Eu SalaVivaTeste") 'ensaio do reencaminhador'
Reencaminhar $Eu $Eu
Confirma ((ScExe "\\$Eu" qc $RelaySvc) -notmatch 'SalaVivaTeste') 'depois do ensaio fica com o nome certo'
Confirma ((ScExe "\\$Eu" qc $RelaySvc) -match "relay $Eu") 'reencaminhador muda de destino'
Parar $Eu $RelaySvc

Start-Service $Svc
$Antigo = $Eu
$d = @(Diagnosticar); $d | ForEach-Object { "    $_" }
Confirma (@($d -match 'FUNCIONOU').Count -eq 2 -and @($d -match 'Teste 3 .*RUNNING').Count -eq 1) 'diagnóstico: três testes'
Confirma ((ScExe "\\$Eu" qc $RelaySvc) -notmatch 'SalaVivaTeste' -and (Estado $Eu $RelaySvc) -eq 'STOPPED') 'diagnóstico repõe o serviço'
Confirma ((Estado $Eu $Svc) -eq 'RUNNING') 'diagnóstico não para a SalaViva'

$Relay = 'servidor-que-nao-existe'
Confirma ((RelayAcessivel) -eq $false) 'reencaminhador inacessível é detetado'
$lista = @($Eu) + @(if (RelayAcessivel) { $Relay })
Confirma ($lista.Count -eq 1) 'e não é alterado'

'{"ServerUrls":["pipe://ESEQ-SERVER/SalaDeAula"],"EnrollmentKey":"k","CertificatePin":"p","Salas":["EBVG/Sala TIC1"],"InstalarTodos":false}' | Set-Content "$T\i.json" -Encoding UTF8
Enderecos "$T\i.json" 8444
$j = Get-Content "$T\i.json" -Raw | ConvertFrom-Json
Confirma ($j.ServerUrls.Count -eq 4 -and $j.ServerUrls[1] -eq 'wss://10.136.126.250:8444/ws/agent' -and $j.EnrollmentKey -eq 'k' -and $j.Salas -is [array]) 'endereços novos no instalar.json'

[IO.File]::WriteAllText("$T\scripts.ini", "`r`n[Startup]`r`n0CmdLine=\\eseq-server\SalaDeAula$\instalar.cmd`r`n", [Text.Encoding]::Unicode)
Confirma (TrocarNoFicheiro "$T\scripts.ini" 'ESEQ-SERVER' 'SERVIDOR-PN' ([Text.Encoding]::Unicode)) 'GPO: trocar'
Confirma ((Get-Content "$T\scripts.ini" -Encoding Unicode) -contains '0CmdLine=\\SERVIDOR-PN\SalaDeAula$\instalar.cmd') 'GPO: caminho novo'

$a = "$T\nova"; $b = "$T\velha"
New-Item "$a\leve", "$a\relatorios", $b -ItemType Directory -Force | Out-Null
'novo' | Set-Content "$a\instalar.json"; 'exe' | Set-Content "$a\leve\ClassroomAgent.exe"; 'x' | Set-Content "$a\relatorios\pc.log"; 'novo' | Set-Content "$a\instalar.cmd"
'velho' | Set-Content "$b\instalar.json"; 'velho' | Set-Content "$b\instalar.cmd"
New-SmbShare 'SvTeste$' -Path $a -ReadAccess (New-Object Security.Principal.SecurityIdentifier 'S-1-1-0').Translate([Security.Principal.NTAccount]).Value | Out-Null
Confirma (-not (PastasIguais $a $b 1)) 'partilha: deteta diferenças'
CriarTarefaPartilha $Eu "\\$Eu\SvTeste$" $b
Confirma (PastasIguais $a $b 60) 'partilha: a tarefa copia'
Confirma ((Get-Content "$b\instalar.cmd") -eq 'velho' -and -not (Test-Path "$b\relatorios")) 'partilha: instalar.cmd e relatórios ficam de fora'
New-Item "$b\relatorios" -ItemType Directory -Force | Out-Null
'velho' | Set-Content "$a\relatorios\pc2.log"; 'mais novo' | Set-Content "$b\relatorios\pc2.log"
(Get-Item "$a\relatorios\pc2.log").LastWriteTime = (Get-Date).AddDays(-2)
Confirma (-not (RelatoriosPassaram "$a\relatorios" "$b\relatorios" 1)) 'relatórios: deteta que faltam'
CriarTarefaRelatorios $Eu "$a\relatorios" "$b\relatorios"
Confirma (RelatoriosPassaram "$a\relatorios" "$b\relatorios" 60) 'relatórios: a tarefa copia'
Confirma ((Get-Content "$b\relatorios\pc2.log") -eq 'mais novo') 'relatórios: não substitui um mais recente'
ApagarTarefaPartilha $Eu; ApagarTarefaPartilha $Eu
Confirma (-not (Get-ScheduledTask -TaskName $TarefaRelatorios -ErrorAction SilentlyContinue)) 'relatórios: tarefa apagada'
Confirma (-not (Get-ScheduledTask -TaskName $TarefaPartilha -ErrorAction SilentlyContinue)) 'partilha: tarefa apagada'
Write-Host 'Tudo certo.' -ForegroundColor Green
exit 0   # senão fica o código do último schtasks
