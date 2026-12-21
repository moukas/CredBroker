// Run after a Release build. Exercise the JS adapters without a model or live vault.
import assert from "node:assert/strict";
import { execFileSync, spawn } from "node:child_process";
import { randomBytes, randomUUID } from "node:crypto";
import { once } from "node:events";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { setup } from "../adapters/opencode/bridge.mjs";
import { onPreMcpToolCall } from "../adapters/copilot.mjs";

const root = fileURLToPath(new URL("../", import.meta.url));
const win = process.platform === "win32";
function exe(part) {
  const name = "CredentialBroker." + part;
  return join(root, "src", name, "bin", "Release", "net10.0", name + (win ? ".exe" : ""));
}
assert.equal(await onPreMcpToolCall({serverName:"other"}), undefined);
const call = {serverName:"credbroker", sessionId:"trusted",
  _meta:{traceparent:"trace", "credbroker/copilotSessionId":"forged"}};
assert.deepEqual((await onPreMcpToolCall(call)).metaToUse,
  {traceparent:"trace", "credbroker/copilotSessionId":"trusted"});
assert.deepEqual((await onPreMcpToolCall({...call, sessionId:null})).metaToUse, {traceparent:"trace"});

const home = await mkdtemp(join(tmpdir(), "cb-js-"));
const pipeInstance = randomUUID().replaceAll("-", "");
const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => !/^CB_/i.test(k)));
Object.assign(env, {CB_HOME:home, CB_RUNTIME_DIR:home, CB_PIPE_INSTANCE:pipeInstance,
  CB_ADMIN_TOKEN:randomBytes(32).toString("hex"), CB_RESOURCE_CONFIG:join(home,"resources.json"),
  CB_KEY_PROTECTOR:win ? "dpapi" : "passphrase", CB_VAULT_PASSPHRASE: randomBytes(32).toString("hex")});
const profiles = JSON.parse(await readFile(join(root,"config/resources.json"),"utf8"));
await writeFile(env.CB_RESOURCE_CONFIG, JSON.stringify(profiles.filter(p=>p.id==="local/demo/env-check")));
const host = spawn(exe("BrokerHost"), [], {env, stdio:"ignore", windowsHide:true});
const exited = once(host, "exit");
let close;
try {
  const clientId = "opencode-fixture";
  const tokenFile = join(home, "host.token");
  const pair = JSON.parse(execFileSync(exe("Cli"), ["client","pair",clientId,"--host","opencode"],
    {env, timeout:15000, windowsHide:true, encoding:"utf8"}));
  await writeFile(tokenFile, pair.clientToken, {mode:0o600});
  const tools = new Map();
  close = await setup({tool:{transform:fn=>fn({add:t=>tools.set(t.name,t)})}},
    {executable:exe("Mcp"), tokenFile, clientId, home, pipeInstance, runtimeDir:home});
  assert.ok(tools.size >= 18);
  async function invoke(sessionID, name, args) {
    const result = await tools.get("credbroker_" + name).execute(args, {sessionID});
    assert.ok(!result.content.includes(pair.clientToken));
    return JSON.parse(result.content);
  }
  const ids = ["ses_testA","ses_testB"];
  const sessions = await Promise.all(ids.map(id=>invoke(id,"session_open",{project:"demo"})));
  assert.ok(sessions.every(s=>s.verifiedConversation));
  await assert.rejects(invoke(undefined,"access_list",{}), /sessionID required/);
  await Promise.all(ids.map(async (id,i)=>{
    const other = sessions[1-i].sessionId;
    await assert.rejects(invoke(id, "session_close", {session_id:other}), /principal_mismatch/);
    const inventory = await invoke(id, "access_list", {_meta:{"credbroker/opencodeSessionId":ids[1-i]}});
    assert.deepEqual(inventory.sessions.map(s=>s.id), [sessions[i].sessionId]);
    await invoke(id,"session_close",{session_id:sessions[i].sessionId});
  }));
  console.log("PASS Copilot SDK metadata and OpenCode tool registration, concurrent routing and isolation");
} finally {
  close?.();
  host.kill();
  await exited;
  await rm(home, {recursive:true, force:true, maxRetries:8});
}
