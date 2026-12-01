using System.Collections.Generic;

internal sealed class Status
{
    const int Limit = 64;
    internal string Session { get; private set; }
    internal int Ignored { get; private set; }
    internal int Unresolved { get; private set; }
    internal string Current { get; private set; }
    string turn, generation;
    bool prompted, permissionSignal;
    string promptedGeneration;
    readonly Queue<string> retiredSessions = new Queue<string>(), retiredTurns = new Queue<string>();
    readonly HashSet<string> permissions = new HashSet<string>(), questions = new HashSet<string>();

    static void Retire(Queue<string> retired, string value)
    {
        if (value == null) return;
        if (retired.Count == Limit) retired.Dequeue();
        retired.Enqueue(value);
    }

    void EndTurn()
    {
        Retire(retiredTurns, turn);
        turn = generation = null;
        permissions.Clear();
        questions.Clear();
        prompted = permissionSignal = false;
        promptedGeneration = null;
    }

    void Working()
    {
        if (questions.Count > 0) Current = "blocked:kind=question";
        else if (permissionSignal && permissions.Count > 0) Current = "blocked:kind=permission";
        else Current = turn != null || prompted ? "working" : "idle";
    }

    internal void Apply(Dictionary<string, object> data)
    {
        var name = Wire.Field(data, "event");
        var sid = Wire.Field(data, "session_id");
        var tid = Wire.Field(data, "turn_id");
        var gid = Wire.Field(data, "generation_id");
        var request = Wire.Field(data, "request_id");
        if (sid == null || retiredSessions.Contains(sid)) { Ignored++; return; }
        if (name == "session.start") {
            if (sid == Session) return;
            Retire(retiredSessions, Session);
            EndTurn();
            retiredTurns.Clear();
            Session = sid;
            Current = "idle";
            return;
        }
        if (Session == null && name == "turn.start" && tid != null) Session = sid;
        if (sid != Session) { Ignored++; return; }
        switch (name) {
        case "session.end":
            Current = Wire.Field(data, "reason") == "error" ? "error" : "clear";
            Retire(retiredSessions, Session);
            Session = null;
            EndTurn();
            return;
        case "prompt.submit":
            if (turn == null) {
                prompted = true;
                promptedGeneration = gid;
                Working();
            }
            return;
        case "turn.start":
            if (tid == null || tid == turn || retiredTurns.Contains(tid)) { Ignored++; return; }
            EndTurn();
            turn = tid;
            generation = gid;
            Working();
            return;
        case "session.compact": return;
        }
        if ((turn == null && !prompted) || (turn != null && tid != null && turn != tid)
            || (gid != null && generation != null && gid != generation)
            || (tid != null && retiredTurns.Contains(tid))) { Ignored++; return; }
        switch (name) {
        case "classic.Stop":
            if (gid == null || Wire.Field(data, "reason") != "aborted"
                || (turn == null && promptedGeneration != null && gid != promptedGeneration)
                || (turn != null && generation != null && gid != generation)) { Ignored++; return; }
            EndTurn();
            Current = "idle";
            return;
        case "turn.complete":
            if (tid == null) { Ignored++; return; }
            var reason = Wire.Field(data, "reason");
            int left = permissions.Count + questions.Count;
            Unresolved += left;
            bool failed = reason == "error" || reason == "failed" || reason == "failure"
                || reason == "api_error" || reason == "tool_error";
            Current = reason == "aborted" ? "idle" : failed ? "error" : "done";
            if (turn == null) turn = tid;
            EndTurn();
            return;
        case "classic.PermissionRequest":
        case "classic.Elicitation":
            var set = name == "classic.PermissionRequest" ? permissions : questions;
            if (request == null || set.Count >= Limit) { Ignored++; return; }
            set.Add(request);
            break;
        case "classic.Notification":
            switch (Wire.Field(data, "notification_type")) {
            case "permission_prompt": permissionSignal = true; break;
            default: Ignored++; return;
            }
            break;
        case "classic.ElicitationResult":
            if (request == null || !questions.Remove(request)) { Ignored++; return; }
            break;
        case "tool.call.complete":
            if (request == null || !permissions.Remove(request)) { Ignored++; return; }
            if (permissions.Count == 0) permissionSignal = false;
            break;
        default: Ignored++; return;
        }
        Working();
    }
}
