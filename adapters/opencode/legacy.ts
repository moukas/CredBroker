// OpenCode V1. Install this entry point instead of index.ts.
import { tool, type Plugin } from "@opencode-ai/plugin"
import { connect } from "./bridge.mjs"

export const CredBroker: Plugin = async () => {
  const broker = await connect()
  return {
    tool: {
      credbroker: tool({
        description: "Call a CredBroker tool. Start with broker_help and {}. Never pass secrets or a conversation ID.",
        args: {
          name: tool.schema.string(),
          arguments_json: tool.schema.string().describe("Tool arguments as a JSON object")
        },
        async execute(args, context) {
          return broker.invoke(args.name, JSON.parse(args.arguments_json), context)
        }
      })
    },
    event: async ({event}) => {
      if (event.type === "server.instance.disposed") broker.close()
    }
  }
}
