// GitHub Copilot SDK hooks.handlers.onPreMcpToolCall
export async function onPreMcpToolCall(input) {
  if (input.serverName !== "credbroker") return;
  const meta = { ...input._meta };
  delete meta["credbroker/copilotSessionId"];
  if (typeof input.sessionId === "string" && input.sessionId)
    meta["credbroker/copilotSessionId"] = input.sessionId;
  return { metaToUse: meta };
}
