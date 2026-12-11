#Requires -RunAsAdministrator
<#
  Instala o reencaminhador SalaViva noutro servidor a que todas as redes chegam (ex.: o controlador de domínio
  ebvg-server01, visível a partir da Wi-Fi minedu). Os agentes que não chegam ao ESEQ-SERVER ligam-se a esse
  servidor, que passa a ligação para o ESEQ-SERVER. Não abre portas novas (usa a 445) e não guarda dados.

  Corre no ESEQ-SERVER, como administrador do domínio:
      .\instalar-reencaminhador.ps1 -Servidor ebvg-server01
      .\instalar-reencaminhador.ps1 -Servidor ebvg-server01 -Remover
#>
param(
    [Parameter(Mandatory)][string]$Servidor,
    [string]$Exe = 'C:\ClassroomServer\ClassroomServer.exe',
    [string]$Partilha = 'C:\Deploy\SalaDeAula',
    [switch]$Remover
)
$ErrorActionPreference = 'Continue'
$env:SV_HOST = $Servidor
$url = "pipe://$Servidor/SalaDeAula"
$json = Join-Path $Partilha 'instalar.json'

if ($Remover) {
    sc.exe --% \\%SV_HOST% stop SalaVivaRelay
    sc.exe --% \\%SV_HOST% delete SalaVivaRelay
    $n = Get-Content $json -Raw | ConvertFrom-Json
    $n.ServerUrls = @($n.ServerUrls | Where-Object { $_ -ne $url })
    $n | ConvertTo-Json -Depth 5 | Set-Content $json -Encoding UTF8
    Write-Host 'Reencaminhador removido.' -ForegroundColor Green
    return
}

Write-Host ">> A verificar o acesso a \\$Servidor\C$" -ForegroundColor Cyan
if (-not (Test-Path "\\$Servidor\C$")) { throw "Não consigo abrir \\$Servidor\C$ (nome errado ou sem permissões de administrador)." }

Write-Host '>> A copiar o programa' -ForegroundColor Cyan
sc.exe --% \\%SV_HOST% stop SalaVivaRelay | Out-Null
Start-Sleep 3
New-Item "\\$Servidor\C$\SalaVivaRelay" -ItemType Directory -Force | Out-Null
Copy-Item $Exe "\\$Servidor\C$\SalaVivaRelay\ClassroomServer.exe" -Force

Write-Host '>> A criar o serviço SalaVivaRelay' -ForegroundColor Cyan
$env:SV_TARGET = $env:COMPUTERNAME
$existe = (sc.exe \\$Servidor query SalaVivaRelay | Select-String 'SERVICE_NAME') -ne $null
if (-not $existe) {
    sc.exe --% \\%SV_HOST% create SalaVivaRelay binPath= "\"C:\SalaVivaRelay\ClassroomServer.exe\" relay %SV_TARGET%" start= auto DisplayName= "SalaViva - reencaminhador"
} else {
    sc.exe --% \\%SV_HOST% config SalaVivaRelay binPath= "\"C:\SalaVivaRelay\ClassroomServer.exe\" relay %SV_TARGET%" start= auto
}
sc.exe --% \\%SV_HOST% failure SalaVivaRelay reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
sc.exe --% \\%SV_HOST% start SalaVivaRelay
Start-Sleep 5
$estado = sc.exe \\$Servidor query SalaVivaRelay | Select-String 'RUNNING'

Write-Host '>> A acrescentar o reencaminhador à configuração dos agentes (instalar.json)' -ForegroundColor Cyan
$n = Get-Content $json -Raw | ConvertFrom-Json
if (@($n.ServerUrls) -notcontains $url) { $n.ServerUrls = @($n.ServerUrls) + $url }
$n | ConvertTo-Json -Depth 5 | Set-Content $json -Encoding UTF8

Write-Host ''
if ($estado) { Write-Host '=== Reencaminhador a correr ===' -ForegroundColor Green }
else { Write-Host '=== ATENÇÃO: o serviço não arrancou (ver o Visualizador de Eventos nesse servidor) ===' -ForegroundColor Red }
Write-Host "Servidor     : $Servidor  ->  $env:COMPUTERNAME"
Write-Host "Endereço novo: $url (os agentes tentam-no quando não chegam ao $env:COMPUTERNAME)"
Write-Host 'Os PCs já instalados recebem o endereço novo na próxima instalação/atualização;'
Write-Host 'os portáteis da minedu: reinstalar com o pacote para pen (descarregar outra vez).'
