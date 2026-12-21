import { Plugin } from "@opencode/plugin"
import { setup } from "./bridge.mjs"

export default Plugin.define({
  id: "credbroker",
  async setup(ctx) { return setup(ctx) }
})
