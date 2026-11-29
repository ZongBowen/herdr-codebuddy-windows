import type { On } from "codebuddy-code";

// Only scalar identifiers and known event discriminators cross the pipe.
function id(value: unknown): string | undefined {
  return typeof value === "string" && value.length > 0 && value.length <= 256 ? value : undefined;
}

export function register(on: On): void {
  let seq = 0;
  let startupSession: string | undefined;
  let generation: { session: string; id: string } | undefined;
  const candidates = new Set<string>();
  let tail = Promise.resolve();

  on("classic.SessionStart", async ($, e, next) => {
    startupSession = id(e.session_id);
    generation = undefined;
    candidates.clear();
    return next(e);
  });
  on("classic.UserPromptSubmit", async ($, e, next) => {
    if (e.generation_id !== generation?.id) candidates.clear();
    generation = { session: e.session_id, id: e.generation_id };
    return next(e);
  });

  const events = ["session.start", "turn.start", "turn.complete", "session.end",
    "classic.PermissionRequest", "classic.Notification", "tool.call"] as const;
  for (const event of events) {
    on(event, async ($, input, next) => {
      const e = input as Record<string, unknown>;
      const atEntry = generation;
      const request = id(e.tool_use_id);
      async function report(deadline: number) {
        const route = await $.env.get("HERDR_CODEBUDDY_ROUTE");
        if (!route || !/^[0-9a-f]{32}$/.test(route)) return;
        const terminal = await $.env.get("HC_TERMINAL_ID");
        if (!terminal) return;
        let session = id(e.session_id) || id(e.sessionId);
        if (event === "tool.call") session = atEntry?.session;
        if (event === "session.start") {
          if (e.surface !== "terminal" || e.isInteractive !== true) return;
          session = startupSession;
        } else if (event === "turn.start" || event === "turn.complete") {
          if (e.agentId) return;
          session = id(await $.session.id());
        }
        if (!session || (event === "classic.Notification" && e.notification_type !== "permission_prompt")) return;
        const message = {
          v: 1, seq: ++seq, route, terminal_id: terminal,
          event: event === "tool.call" ? "tool.call.complete" : event, session_id: session,
          turn_id: id(e.turnId),
          generation_id: (event === "turn.start" || event === "tool.call") && atEntry?.session === session
            ? id(atEntry.id) : id(e.generation_id),
          request_id: request,
          reason: event === "turn.complete"
            ? (e.isAborted === true ? "aborted" : ["answer", "error"].includes(String(e.reason)) ? e.reason : undefined)
            : undefined,
          notification_type: event === "classic.Notification" ? "permission_prompt" : undefined,
        };
        const remaining = deadline - Date.now();
        if (remaining > 0) {
          await $.process.run([$.plugin.root + "/bin/herdr-event.exe", route, String(seq), JSON.stringify(message)],
            { timeoutMs: remaining });
        }
      }
      function enqueue() {
        const deadline = Date.now() + 250;
        tail = tail.then(() => Date.now() < deadline ? report(deadline) : undefined).catch(() => {});
        return tail;
      }
      if (event === "tool.call") {
        try {
          return await next(input);
        } finally {
          // In 2.187.0 the Esc path settles this call without a classic PostToolUse.
          if (atEntry && request && candidates.delete(JSON.stringify([atEntry.session, atEntry.id, request]))) {
            await enqueue();
          }
        }
      }
      if (event === "classic.PermissionRequest" && request) {
        candidates.add(JSON.stringify([e.session_id, e.generation_id, request]));
      }
      await enqueue();
      return next(input);
    });
  }
}
