using System.Collections.Generic;

internal sealed class Status
{
    string session, turn, generation;
    readonly HashSet<string> retiredSessions = new HashSet<string>();
    readonly HashSet<string> retiredTurns = new HashSet<string>();
    readonly HashSet<string> pending = new HashSet<string>();
    bool blocked;
    internal string Current { get; private set; }

    void EndTurn()
    {
        if (turn != null) retiredTurns.Add(turn);
        turn = generation = null;
        pending.Clear();
        blocked = false;
    }

    internal void Apply(Dictionary<string, object> data)
    {
        string name = Wire.Field(data, "event"), sid = Wire.Field(data, "session_id");
        string tid = Wire.Field(data, "turn_id"), gid = Wire.Field(data, "generation_id");
        string request = Wire.Field(data, "request_id");
        if (sid == null || retiredSessions.Contains(sid)) return;
        if (name == "session.start") {
            if (sid == session) return;
            if (session != null) retiredSessions.Add(session);
            EndTurn();
            retiredTurns.Clear();
            session = sid;
            Current = "idle";
            return;
        }
        // A trusted root turn can recover from a missed startup report.
        if (session == null && name == "turn.start" && tid != null) session = sid;
        if (sid != session) return;
        switch (name) {
        case "session.end":
            retiredSessions.Add(session);
            session = null;
            EndTurn();
            return;
        case "turn.start":
            if (tid == null || tid == turn || retiredTurns.Contains(tid)) return;
            EndTurn();
            turn = tid;
            generation = gid;
            Current = "working";
            return;
        case "turn.complete":
            if (turn == null || tid != turn) return;
            var reason = Wire.Field(data, "reason");
            if (reason == "error") Current = "error";
            else if (reason == "aborted") Current = "idle";
            else if (reason == "answer" && !blocked) Current = "done";
            else return;
            EndTurn();
            return;
        }
        if (turn == null || generation == null || gid != generation) return;
        switch (name) {
        case "classic.PermissionRequest":
            if (request != null) pending.Add(request);
            return;
        case "classic.Notification":
            if (pending.Count > 0 && Wire.Field(data, "notification_type") == "permission_prompt") {
                blocked = true;
                Current = "blocked:kind=permission";
            }
            return;
        case "tool.call.complete":
            if (request != null && pending.Remove(request) && pending.Count == 0 && blocked) {
                blocked = false;
                Current = "working";
            }
            return;
        }
    }
}
