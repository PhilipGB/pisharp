// Host shim for @earendil-works/pi-agent-core imports from extensions.
export class Agent {
  constructor(options = {}) { this.state = options.initialState ?? { messages: [], tools: [], model: options.model }; this.options = options; }
  subscribe() { return () => {}; }
  async prompt() { throw new Error("Agent execution is handled by the PiSharp core"); }
  abort() {}
  reset() {}
}
export function agentLoop() { throw new Error("Agent execution is handled by the PiSharp core"); }
export function agentLoopContinue() { throw new Error("Agent execution is handled by the PiSharp core"); }
export function setDefaultStreamFn() {}
export const DEFAULT_MAX_RETRIES = 3;
