import type { On } from "codebuddy-code";

type Fields = Record<string, string | undefined>;
type Context = { session?: string; generation?: string };
const LIMIT = 64;
function id(value: unknown): string | undefined {
  return typeof value === "string" && value.length > 0 && value.length <= 256 ? value : undefined;
}

export function register(on: On): void {
  let seq = 0;
  let startup: Context = {};
  let source: string | undefined;
  let interactive = false;
  let current: Context = {};
  let candidates = new Map<string, Context>();
  const queue: { send: () => Promise<void>; priority: number }[] = [];
  let running = false;
  let marked = false;
  let drops = 0;
  const failures = [0, 0, 0, 0]; // connect, timeout/host abort, rejected ACK, frame

  async function drain() {
    if (running) return;
    running = true;
    try {
      while (queue.length) {
        try { await queue.shift()!.send(); } catch { /* Keep CodeBuddy interactive. */ }
      }
    } finally { running = false; }
  }
  on("classic.UserPromptSubmit", ($, e, next) => {
    const event = e as Record<string, unknown>;
    if (event.agent_id || event.agentId) return next(e);
    if (e.session_id !== current.session) candidates = new Map();
    current = { session: id(e.session_id), generation: id(e.generation_id) };
    return next(e);
  });

  for (const event of ["classic.SessionStart", "session.start", "prompt.submit", "session.compact", "turn.start", "turn.complete",
    "session.end", "classic.PermissionRequest", "classic.Notification", "classic.Elicitation",
    "classic.ElicitationResult", "classic.Stop", "tool.call"] as const) {
    on(event, async ($, input, next) => {
      const e = input as Record<string, unknown>;
      if (e.agentId || e.agent_id) return next(input);
      const context = current;
      const pending = candidates;
      const request = id(e.tool_use_id) || id(e.elicitation_id) || id(e.request_id);
      const notification = id(e.notification_type);
      let session = id(e.session_id) || id(e.sessionId);
      const gid = id(e.generation_id) || (session === context.session ? context.generation : undefined);
      const fields: Fields = { event, session_id: session, turn_id: id(e.turnId), generation_id: gid, request_id: request };
      if (event === "classic.SessionStart" || event === "session.start") {
        if (!marked) {
          marked = true;
          void (async () => {
            const marker = await $.env.get("HERDR_CODEBUDDY_MOD_MARKER");
            if (marker) await $.fs.write(marker, "loaded");
          })().catch(() => {});
        }
        if (event === "classic.SessionStart") {
          startup = { session: id(e.session_id) };
          source = id(e.source);
          if (source !== "compact") { current = {}; candidates = new Map(); }
        } else interactive = e.surface === "terminal" && e.isInteractive === true;
        if (!interactive || !startup.session) return next(input);
        fields.event = "session.start";
        fields.session_id = startup.session;
        fields.source = source;
      }
      if (event === "turn.start" || event === "turn.complete") {
        if (event === "turn.start") candidates = new Map();
        fields.session_id = context.session || startup.session;
        fields.generation_id = context.generation;
      }
      if (event === "classic.Notification") {
        if (notification !== "permission_prompt") return next(input);
        fields.notification_type = notification;
        fields.kind = "permission";
      }
      if (event === "classic.PermissionRequest" && request) {
        if (pending.size < LIMIT || pending.has(request)) pending.set(request, { session, generation: gid });
        else drops++;
      }
      if (event === "turn.complete" || event === "session.end")
        fields.reason = e.isAborted === true ? "aborted" : id(e.reason) || "unknown";
      if (event === "classic.Stop") {
        if (e.stop_reason !== "cancelled" || e.generation_id !== context.generation || session !== context.session)
          return next(input);
        fields.reason = "aborted";
      }

      function enqueue(message: Fields, priority: number) {
        if (!message.session_id) return;
        if (queue.length >= LIMIT) {
          const index = queue.findIndex(item => item.priority < priority);
          drops++;
          if (index < 0) return;
          queue.splice(index, 1);
        }
        queue.push({ priority, send: async () => {
          const route = await $.env.get("HERDR_CODEBUDDY_ROUTE");
          if (!route || !/^[0-9a-f]{32}$/.test(route)) return;
          const terminal = await $.env.get("HC_TERMINAL_ID");
          if (!terminal) return;
          const body = { v: 1, seq: ++seq, route, terminal_id: terminal, ...message,
            drops: String(drops), failures: failures.join(",") };
          const argv = [$.plugin.root + "/bin/herdr-event.exe", route, String(seq), JSON.stringify(body)];
          for (let attempt = 0; attempt < 3; attempt++) {
            try {
              const code = (await $.process.run(argv, { timeoutMs: 250 })).exitCode;
              if (code === 0) return;
              if (code === 5) { failures[2]++; break; }
              if (code === 7) failures[1]++;
              else failures[code >= 3 && code <= 6 ? code - 3 : 3]++;
            } catch { failures[1]++; }
          }
        } });
        void Promise.resolve().then(drain);
      }

      if (event === "tool.call") {
        const question = e.tool === "AskUserQuestion" && !!request;
        const tool = { ...fields, session_id: context.session, generation_id: context.generation };
        if (question) enqueue({ ...tool, event: "classic.Elicitation", kind: "question" }, 2);
        try { return await next(input); }
        finally {
          // PermissionRequest arrives inside next(). Its IDs identify the wait.
          const match = request && pending.get(request);
          if (request && match && pending === candidates) {
            pending.delete(request);
            enqueue({ ...tool, event: "tool.call.complete", session_id: match.session, generation_id: match.generation }, 2);
          }
          if (question) enqueue({ ...tool, event: "classic.ElicitationResult" }, 2);
        }
      }
      const lifecycle = fields.event === "session.start" || event === "turn.start" || event === "turn.complete" || event === "session.end";
      enqueue(fields, event === "session.compact" ? 0 : lifecycle ? 3 : 2);
      return next(input);
    });
  }
}
