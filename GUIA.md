# SalaViva — Guia de instalação e utilização

*A sala inteira, num só ecrã.* — Agrupamento de Escolas Eça de Queirós
(EB Vasco da Gama · ES Eça de Queirós · EB Parque das Nações)

Situação atual (desde 27/12/2026): o servidor está no **SERVIDOR-PN** (`C:\ClassroomServer`) e a consola em
**https://10.136.126.250:8443/**. O **ESEQ-SERVER** já não tem a consola: só reencaminha os PCs para o
SERVIDOR-PN e **tem de ficar ligado** (o `ebvg-server01` também passa por ele). A GPO **Sala de Aula - Agente**
usa `\\ESEQ-SERVER\SalaDeAula$`, porque a Vasco da Gama não chega ao SERVIDOR-PN. A tarefa **SalaVivaPartilha**
(criada com `C:\mudar-servidor.ps1 -Partilha`) copia para lá, de hora a hora, os ficheiros do SERVIDOR-PN, e a tarefa **SalaVivaRelatorios** traz de lá o que os
PCs disseram, para aparecer na consola. Só quando
todas as escolas chegarem ao SERVIDOR-PN se corre `-Gpo`, que passa a instalação para `\\SERVIDOR-PN\SalaDeAula$`. Para desfazer a mudança: o mesmo programa com `-Voltar`. Para instalar do zero, vê o `README.md`.

Folha para o técnico que instala nos PCs: ver a secção 3 (é o mesmo conteúdo, resumido).

---

## 1. Atualizações

**Automáticas.** Quando há versão nova no GitHub, o servidor instala-a sozinho entre as **20:00 e as 07:00**,
só se **nenhuma consola estiver aberta** (fecha o browser ao fim do dia). Ao mesmo tempo renova o agente na
partilha, e cada PC ligado atualiza-se sozinho (⟳ no cartão, desaparece em 1–2 min).

**Atualizar já** — no **SERVIDOR-PN** (confirma com `hostname`), PowerShell como administrador:

```powershell
cd C:\ClassroomServer
.\ClassroomServer.exe update
```

Aparece "Nova versão descarregada… vai reiniciar dentro de ~1 minuto". Passados 3 minutos:

```powershell
(Get-Item C:\ClassroomServer\ClassroomServer.exe).VersionInfo.ProductVersion
```

(Ou na consola: ⚙️ Sistema e instalação → **Atualizar já**.) A versão também aparece no topo da consola.

**Proteções.** Cada versão só é publicada depois de passar testes em Windows (instalação, ligação por todos os
caminhos, atualização). Se uma versão nova do servidor não arrancar em 90 segundos, é **reposta a anterior** e a
consola diz-o em ⚙️ Sistema e instalação → Resultado. Os PCs que não chegam à partilha (switch, minedu) recebem a
atualização do agente pela própria ligação, desde que já tenham a versão 2.1.59 ou mais recente.

> O **reencaminhador** (secção 7) não se atualiza sozinho: depois de uma atualização que o altere,
> repete o `Copy-Item` da secção 7.

**Cópia de segurança.** Todos os dias o servidor guarda utilizadores, salas, chave e certificado em
`C:\ProgramData\SalaViva\copias` (30 dias; vê-se em ⚙️ **Sistema e instalação**). Só os administradores a abrem,
porque contém a chave. Está no mesmo disco: pede que essa pasta entre na cópia de segurança do servidor. Para repor:
`Stop-Service ClassroomServer`, extrair o ZIP do dia para `C:\ClassroomServer\data`, `Start-Service ClassroomServer`.

## 2. Primeira configuração na consola

Menu com o teu nome (canto superior direito):

**🏫 Escolas e salas**
1. Escolhe a escola (EBVG, ESEQ, EBPN). Cada linha é uma pasta do AD com as contas MAC dos PCs.
2. **Nome na consola** — como a sala aparece (pastas com o mesmo nome ficam juntas).
3. **Instalar** — marca as salas de alunos. **Não** marques Direção, Professores, Coordenação, SIGE, TV Box.
4. **Guardar.** O botão **👁 PCs** mostra os PCs da pasta, quais estão ligados e, para os que faltam,
   a última mensagem do instalador (📝).

**👥 Utilizadores** — ＋ Novo colega → acesso a todas as escolas, a uma escola ou a salas soltas.

**⚙️ Sistema e instalação**
- *Atualizar automaticamente / horário* e **Contas de alunos** (`a#, prova*, exame*`: `#` = números,
  `*` = qualquer coisa) → **Guardar**. Usado nos PCs partilhados (secção 5).
- ☐ **Instalar em todos os PCs, mesmo sem sala no AD** — os PCs sem sala instalam na mesma e aparecem em
  **"Por atribuir"** (escondidos quando é um professor/funcionário a usá-los). Depois passa-os para a
  sala certa com ✏️ Editar PC.
- Linha **GPO**: script de arranque ✅ e instalar sem reiniciar ✅. Se algum estiver ❌, ver secção 3.
- **💾 Pacote para pen USB** — ZIP com tudo para instalar à mão (secção 3).
- **🖥 O que os PCs disseram** — resultado do instalador em cada PC (instalado, sem sala, falta .NET…).

## 3. Instalar o agente nos PCs

**A. Automático (sem ir aos PCs).** Os PCs das salas com *Instalar* ativo instalam o agente:
- ao **reiniciar** (Iniciar → Energia → **Reiniciar**; "Encerrar" no Windows 10/11 não chega);
- ou, sem reiniciar, quando aplicam a GPO (até ~2 h; num PC: `gpupdate /force`).
Se faltar o .NET (Windows 7 com SP1), instala-o sozinho primeiro (até 10 min).

**B. À mão, PC a PC (técnico)** — 1–2 minutos por PC:
1. PC ligado **por cabo à rede da escola** (na Wi-Fi minedu não chega ao servidor).
2. Pasta **SalaViva** (pen com o *Pacote para pen USB*, ou copiada de `\\SERVIDOR-PN\SalaDeAula$` a partir
   de um PC que funcione: `instalar.json`, `instalar.cmd`, `Instalar-SalaViva.cmd`, pastas `leve` e `dotnet`).
3. Duplo clique em **Instalar-SalaViva.cmd** (se fechar logo: botão direito → Executar como administrador)
   → credenciais de administrador do domínio.
4. No assistente: **escola**, **sala**, nome a mostrar (deixar "Nome completo…"), *PC partilhado* só no PC do
   professor ou num PC usado por professores e alunos → **Instalar neste computador**.
5. Tem de aparecer **✔ Instalado e LIGADO ao servidor**. Se aparecer **✖**, o motivo vem escrito por baixo:
   fotografa a janela.

A pasta SalaViva tem a **chave do servidor** (`instalar.json`): não a envies por link público nem a deixes
em pastas partilhadas com outras pessoas; apaga-a no fim.

## 4. Teste num PC antes de usar numa aula

| Teste | Resultado esperado |
|---|---|
| O cartão do PC | Nome do aluno e, por baixo, o PC e a sala |
| 🔍 1× 2× 3× | Miniaturas maiores e nítidas |
| Duplo clique / ⛶ | Ecrã em grande / ecrã inteiro; o aluno vê "O professor está a ver" |
| 🔒 Bloquear → 5 min | Ecrã inteiro com a cor e contagem; desbloqueia sozinho |
| 📣 Aviso → canto / ecrã inteiro | Aviso colorido; com "Quando acabar: Bloquear", bloqueia no fim |
| 🚫 Sem Internet / 🌐 Com Internet | Sites deixam de abrir / voltam a abrir |
| 📁 Enviar ficheiro / 📥 Recolher | Pasta "Recebidos do professor" / um ZIP por aluno |
| 🗳 Pergunta | Botões no PC; resultados ao vivo |
| 🎬 Mostrar este ecrã à turma | Os outros PCs veem o ecrã desse aluno |
| ✋ Levantar a mão (ícone junto ao relógio) | ✋ no cartão e na coluna de mensagens |

## 5. Gerir os PCs à distância

- **✏️ Editar PC** (botão direito no cartão; vários PCs selecionados = todos): escola, sala, nome mostrado
  (nome completo, início de sessão, nome do computador ou outro) e *PC partilhado*. O PC volta a ligar-se em
  segundos na sala nova; a GPO e o AD deixam de mudar a sala desse PC.
- **PC partilhado**: aparece só quando a sessão é de um aluno (*Contas de alunos*, secção 2); com um professor
  fica escondido e não envia imagens.
- **Por atribuir**: PCs instalados sem sala (opção "Instalar em todos") — edita-os para a sala certa.

## 6. Numa aula — referência rápida

| Quero… | Faço… |
|---|---|
| Ver só a minha sala | Menu **Sala** no topo (fica memorizado) |
| Ver melhor | 🔍 **2×** ou **3×** na barra; duplo clique num PC; ⛶ ecrã inteiro |
| Chamar a atenção | 🔒 **Bloquear** (cor + texto) ou 📣 **Aviso** em ecrã inteiro |
| "Faltam 5 minutos" e parar | 📣 Aviso, 5 min, "Quando acabar: Bloquear o PC" |
| Teste sem Internet | Todos → 🚫 **Sem Internet** (no fim: 🌐 Com Internet) |
| Dar a ficha / recolher | 📁 **Enviar ficheiro** / 📥 **Recolher trabalhos** |
| Mostrar o meu ecrã / o de um aluno | 📺 **Partilhar o meu ecrã** / botão direito → 🎬 **Mostrar este ecrã à turma** |
| Falar com um aluno | Botão direito → 💬 **Conversar** |
| Presenças | ⋯ Mais → 📋 **Exportar lista** |

Atalhos: clique seleciona; **Ctrl/Cmd + clique** vários; **duplo clique** em grande; **botão direito** menu do PC.
Bloqueios e "Sem Internet" esquecidos são levantados à meia-noite: não passam para as aulas do dia seguinte.
No telemóvel a consola também funciona (a página desliza; um cartão por linha).

## 7. Redes que não chegam ao servidor (switch das salas TIC, Wi-Fi minedu)

Alguns PCs estão numa parte da rede que **não chega ao servidor** (erros "O caminho da rede não foi
encontrado" / "O nome de rede especificado já não está disponível"), mas chegam ao controlador de domínio
da sua escola. O **reencaminhador** no `ebvg-server01` recebe-os e passa a ligação ao ESEQ-SERVER,
que a passa ao SERVIDOR-PN (não abre portas novas, não guarda dados). Os agentes tentam-no sozinhos quando o caminho direto falha.

Instalado no `ebvg-server01` (serviço **SalaVivaRelay**, `C:\SalaVivaRelay`). Para o atualizar/reinstalar,
no ESEQ-SERVER:

```powershell
$s = 'ebvg-server01'
sc.exe \\$s stop SalaVivaRelay
Start-Sleep 3
Copy-Item C:\ClassroomServer\ClassroomServer.exe "\\$s\C$\SalaVivaRelay\" -Force
sc.exe \\$s start SalaVivaRelay
Start-Sleep 10
tasklist /s $s /fi "imagename eq ClassroomServer.exe"
$p = New-Object System.IO.Pipes.NamedPipeClientStream($s,'SalaDeAula','InOut')
$p.Connect(5000); "Ligado ao reencaminhador: $($p.IsConnected)"; $p.Dispose()
```

Tem de aparecer o processo e **True**. O endereço `pipe://ebvg-server01/SalaDeAula` está no
`C:\Deploy\SalaDeAula\instalar.json`; os PCs que já tinham o agente antes disso têm de ser **reinstalados**
(secção 3B) para o receberem. Para outra escola, o mesmo com o controlador de domínio dela
(`deploy\instalar-reencaminhador.ps1 -Servidor NOME`).

**Consola na Vasco da Gama.** Essa escola não chega ao SERVIDOR-PN (testado a 27/12/2026: portas 443, 445 e 8443
fechadas). Depois de criada a passagem, os professores usam **https://10.114.80.251:8443/**: o ESEQ-SERVER passa a consola ao SERVIDOR-PN com
`netsh interface portproxy` (ver as regras: `netsh interface portproxy show all`, no ESEQ-SERVER).

## 8. Resolução de problemas

| Problema | O que fazer |
|---|---|
| A consola não abre | No SERVIDOR-PN: `Get-Service ClassroomServer` → Running; senão `Start-Service ClassroomServer` |
| "A sua ligação não é privada" / o Chrome não guarda a palavra-passe | Ecrã de entrada → 🔒 *Tirar o aviso…* → descarregar o certificado e confiar nele (Mac: Porta-chaves → Confiar sempre) |
| Um PC não aparece | 👁 PCs da sala ou 🖥 O que os PCs disseram mostram o motivo |
| "Sem sala: nenhum MAC…" | Instala com o assistente (escolhes a sala) ou ativa *Instalar em todos* |
| "Windows 7 SEM Service Pack 1" | Instalar o SP1 (KB976932) nesse PC; sem ele o .NET 4.8 não instala |
| ✖ "não conseguiu ligar ao servidor" | Ver o motivo na janela; rede do switch/minedu → secção 7 |
| PC com ⟳ que não desaparece | Diz qual; reinstala-o com o assistente |
| Aparece a conta em vez do nome | A conta não tem "Nome a apresentar" no AD |
| "Sem Internet" não corta | A escola usa proxy interno: o corte tem de ser feito no proxy/firewall |
| Comandos no servidor errado | Começa sempre por `hostname`: tem de dizer o servidor indicado (a consola está no **SERVIDOR-PN**) |

## 9. Privacidade (RGPD)

- Antes de usar com turmas, informa o Encarregado de Proteção de Dados e inclui a monitorização no regulamento interno.
- Não instales em PCs de funcionários sem o conhecimento deles; para PCs usados também por professores usa *PC partilhado*.
- O aluno vê o ícone SalaViva e um aviso sempre que abres o ecrã dele em grande.
- Não há gravação de ecrãs. A auditoria (`C:\ClassroomServer\data\auditoria`) guarda quem fez o quê e quando.
