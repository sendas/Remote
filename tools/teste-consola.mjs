// Consola de professor simulada, para os testes automáticos.
// uso: node teste-consola.mjs <segundos> <idDoPC> <condições separadas por vírgula>
//   ficheiro=<caminho> (envia-o ao PC; quem chama confirma que chegou)
//   ligado  thumb  grande  atual (agente na versão da partilha)  por-atribuir
import { readFileSync } from "node:fs";
import { basename } from "node:path";
const [secs, id, conds] = process.argv.slice(2);
const want = new Set(conds.split(",").filter((c) => !c.startsWith("ficheiro=")));
const file = conds.split(",").find((c) => c.startsWith("ficheiro="))?.slice(9);
const base = "127.0.0.1:8443";
const r = await fetch(`https://${base}/api/login`, { method: "POST", headers: { "Content-Type": "application/json" },
  body: JSON.stringify({ username: "teste", password: "palavra-passe-de-teste" }) });
if (!r.ok) { console.error("login:", r.status, await r.text()); process.exit(1); }
const { token } = await r.json();
const ws = new WebSocket(`wss://${base}/ws/teacher?token=${token}`);
ws.binaryType = "arraybuffer";
const done = new Set();
let last = null, biggest = 0;
const check = async () => { if ([...want].every((c) => done.has(c))) {
  if (file) {
    ws.onmessage = null;
    const up = await fetch(`https://${base}/api/files`, { method: "POST", body: readFileSync(file),
      headers: { Authorization: "Bearer " + token, "X-File-Name": basename(file) } }).then((x) => x.json());
    ws.send(JSON.stringify({ type: "cmd", action: "sendFile", targets: [last.id], fileId: up.id }));
    await new Promise((ok) => setTimeout(ok, 5000));
  } console.log("OK:", [...done].join(", "), "| maior imagem:", biggest); process.exit(0); } };
function agent(a) {
  if (a.id.toLowerCase() !== id.toLowerCase()) return;
  if (!done.has("ligado") && want.has("grande")) ws.send(JSON.stringify({ type: "cmd", action: "watch", targets: [a.id] }));
  last = a; done.add("ligado");
  if (!a.outdated && want.has("atual")) setTimeout(() => { if (last && !last.outdated) { done.add("atual"); check(); } }, 3000);
  if (a.room === "Por atribuir") done.add("por-atribuir");
  check();
}
ws.onopen = () => ws.send(JSON.stringify({ type: "prefs", thumbMinIntervalMs: 0, room: null, thumbScale: 1 }));
ws.onmessage = (e) => {
  if (typeof e.data !== "string") {
    const b = new Uint8Array(e.data);
    biggest = Math.max(biggest, b.length);
    done.add(b[0] === 1 ? "thumb" : "grande");
    return check();
  }
  const m = JSON.parse(e.data);
  if (m.type === "hello") m.agents.forEach(agent);
  else if (m.agent) agent(m.agent);
  else if (m.type === "agentLeft" && m.id.toLowerCase() === id.toLowerCase()) { last = null; done.delete("atual"); }
};
setTimeout(() => { console.error("FALHOU. Pedido:", [...want].join(","), "| visto:", [...done].join(","), "|", JSON.stringify(last)); process.exit(1); }, secs * 1000);
