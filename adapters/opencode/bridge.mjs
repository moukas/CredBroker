import { spawn } from "node:child_process";
import { readFile } from "node:fs/promises";
import { homedir } from "node:os";
import { isAbsolute, join } from "node:path";
import { createInterface } from "node:readline";

export async function connect(config) {
  config ??= JSON.parse(await readFile(join(homedir(), ".config", "credbroker", "opencode.json"), "utf8"));
  if (!isAbsolute(config.executable) || !isAbsolute(config.tokenFile) || !config.clientId)
    throw new Error("CredBroker requires absolute MCP and token paths and a client ID.");
  const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => !/^CB_/i.test(k)));
  env.CB_CLIENT_ID = config.clientId;
  env.CB_CLIENT_TOKEN_FILE = config.tokenFile;
  if (config.home) env.CB_HOME = config.home;
  if (config.pipeInstance) env.CB_PIPE_INSTANCE = config.pipeInstance;
  if (config.runtimeDir) env.CB_RUNTIME_DIR = config.runtimeDir;
  const child = spawn(config.executable, ["--host", "opencode"], {
    env, stdio: ["pipe", "pipe", "ignore"], windowsHide: true
  });
  const pending = new Map();
  let sequence = 0, closed = false;
  function close() {
    if (closed) return;
    closed = true;
    child.stdin.end();
    child.kill();
    for (const p of pending.values()) p.reject(new Error("CredBroker MCP disconnected"));
    pending.clear();
  }
  child.once("error", close);
  child.once("exit", close);
  child.stdin.on("error", close);
  createInterface({input: child.stdout}).on("line", line => {
    let reply;
    try { reply = JSON.parse(line); } catch { close(); return; }
    const p = pending.get(reply.id);
    if (!p) return;
    pending.delete(reply.id);
    if (reply.error) p.reject(new Error(reply.error.message));
    else p.resolve(reply.result);
  });
  function rpc(method, params) {
    if (closed) throw new Error("CredBroker MCP disconnected");
    const id = ++sequence;
    const line = JSON.stringify({ jsonrpc: "2.0", id, method, params });
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        pending.delete(id);
        reject(new Error("CredBroker timeout. Check status before retrying."));
      }, 120000);
      pending.set(id, {
        resolve(value) { clearTimeout(timer); resolve(value); },
        reject(error) { clearTimeout(timer); reject(error); }
      });
      child.stdin.write(line + "\n");
    });
  }
  try {
    await rpc("initialize", {protocolVersion: "2025-11-25", capabilities: {},
      clientInfo: {name: "credbroker-opencode", version: "1.0"}});
    child.stdin.write('{"jsonrpc":"2.0","method":"notifications/initialized"}\n');
    const {tools} = await rpc("tools/list", {});
    return {
      close, tools,
      async invoke(name, args, context) {
        const id = context.sessionID;
        if (typeof id !== "string" || !id) throw new Error("OpenCode sessionID required");
        if (!tools.some(t => t.name === name)) throw new Error("Unknown CredBroker tool");
        context.signal?.throwIfAborted();
        const result = await rpc("tools/call", {
          name, arguments: args, _meta: {"credbroker/opencodeSessionId": id}
        });
        if (result.isError) throw new Error(result.content[0].text);
        return result.content[0].text;
      }
    };
  } catch (e) { close(); throw e; }
}

export async function setup(ctx, config) {
  const broker = await connect(config);
  try {
    await ctx.tool.transform(editor => {
      for (const tool of broker.tools) editor.add({
        name: "credbroker_" + tool.name,
        description: tool.description,
        input: tool.inputSchema,
        execute: async (args, context) => ({content: await broker.invoke(tool.name, args, context)})
      });
    });
    return broker.close;
  } catch (e) { broker.close(); throw e; }
}
