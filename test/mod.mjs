import assert from "node:assert/strict";
import { setTimeout as delay } from "node:timers/promises";
import { register } from "../plugin/hooks/register.ts";

const handlers = new Map();
register((name, fn) => handlers.set(name, fn));
const frames = [];
let unblock;
const gate = new Promise(resolve => { unblock = resolve; });
const codes = [3, 4, 0, 5, 7, 6, 0];
const host = {
  env: { get: async key => ({ HERDR_CODEBUDDY_ROUTE: "a".repeat(32), HC_TERMINAL_ID: "t1" })[key] },
  plugin: { root: "test" },
  process: { run: async (argv, { timeoutMs }) => {
    assert.equal(timeoutMs, 250);
    frames.push(JSON.parse(argv[3]));
    await gate;
    return { exitCode: codes.shift() ?? 0 };
  } },
};
const emit = (name, fields, next = () => "continued") => handlers.get(name)(host, fields, next);
await emit("classic.SessionStart", { session_id: "s", source: "startup" });
await emit("session.start", { surface: "terminal", isInteractive: true });
await emit("classic.UserPromptSubmit", { session_id: "s", generation_id: "g" });
await emit("turn.start", { turnId: "t" });
for (let i = 0; i < 100; ++i) await emit("session.compact", { sessionId: "s" });
await emit("classic.UserPromptSubmit", { session_id: "child", generation_id: "other", agent_id: "agent" });
await emit("turn.complete", { turnId: "child", agentId: "agent", reason: "answer" });
for (const call of ["one", "two"]) {
  await emit("tool.call", { tool_use_id: call }, async () => {
    await emit("classic.PermissionRequest", { tool_use_id: call, session_id: "s", generation_id: "request-context" });
  });
}
await emit("turn.complete", { turnId: "t", reason: "answer" });
await delay(300);
assert.equal(frames.length, 1, "reporter held the hook chain");
unblock();
for (let i = 0; i < 100 && frames.at(-1)?.event !== "turn.complete"; ++i) await delay(10);
const first = frames[0];
assert.ok(frames.filter(frame => frame.seq === first.seq).every(frame => JSON.stringify(frame) === JSON.stringify(first)),
          "retry changed event identity");
assert.equal(frames.at(-1).event, "turn.complete");
assert.equal(frames.at(-1).session_id, "s");
assert.ok(frames.some(frame => frame.failures === "1,1,0,0"));
assert.ok(frames.some(frame => frame.failures === "1,1,1,0"));
assert.ok(Number(frames.at(-1).drops) > 0);
assert.ok(!frames.some(frame => frame.turn_id === "child"));
const completed = frames.filter(frame => frame.event === "tool.call.complete");
assert.deepEqual(completed.map(frame => frame.request_id), ["one", "two"]);
assert.ok(completed.every(frame => frame.generation_id === "request-context"));
console.log("Passed Mod burst, retry identity, request correlation and child-agent checks.");
