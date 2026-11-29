using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

internal sealed class Server : IDisposable
{
    static readonly HashSet<string> Fields = new HashSet<string> {
        "event", "session_id", "turn_id", "request_id", "generation_id", "notification_type", "reason", "route", "terminal_id"
    };
    static readonly HashSet<string> Events = new HashSet<string> {
        "session.start", "turn.start", "turn.complete", "session.end", "classic.PermissionRequest",
        "classic.Notification", "tool.call.complete"
    };
    readonly string route, terminal;
    NamedPipeServerStream pipe;
    readonly PipeSecurity acl;
    readonly Status status = new Status();
    readonly object gate = new object();
    readonly Action<string> emit;
    volatile bool closed;
    int maxSeq, received, applied, written;
    string published, lastBody;

    internal Server(string route, string terminal, Action<string> emit)
    {
        this.route = route;
        this.terminal = terminal;
        this.emit = emit;
        acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        using (var user = WindowsIdentity.GetCurrent())
            acl.AddAccessRule(new PipeAccessRule(user.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        pipe = Open();
        new Thread(Serve) { IsBackground = true }.Start();
    }

    NamedPipeServerStream Open()
    {
        return new NamedPipeServerStream("herdr-codebuddy-" + route, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, acl);
    }

    void Serve()
    {
        while (!closed) {
            var connection = pipe;
            try {
                connection.WaitForConnection();
                using (var budget = new CancellationTokenSource(250))
                using (budget.Token.Register(connection.Dispose)) {
                    var body = Wire.Read(connection, budget.Token).GetAwaiter().GetResult();
                    budget.Token.ThrowIfCancellationRequested();
                    var ack = Handle(body);
                    Wire.Write(connection, ack, budget.Token).GetAwaiter().GetResult();
                    // DisconnectNamedPipe discards unread ACK bytes. The client closes after reading.
                    connection.ReadAsync(new byte[1], 0, 1, budget.Token).GetAwaiter().GetResult();
                }
            } catch (Exception e) {
                if (!closed) Launcher.Debug("pipe " + e.GetType().Name);
            }
            lock (gate) {
                connection.Dispose();
                if (closed) return;
                try { pipe = Open(); }
                catch (IOException) { Launcher.Debug("pipe reopen failed"); return; }
            }
        }
    }

    internal static string Validate(Dictionary<string, object> obj, string route, string terminal)
    {
        if (obj == null || !obj.ContainsKey("v") || !Equals(obj["v"], 1)) return "unsupported_version";
        if (!obj.ContainsKey("seq") || !(obj["seq"] is int) || (int)obj["seq"] < 1) return "invalid_sequence";
        foreach (var pair in obj) {
            if (pair.Key == "v" || pair.Key == "seq") continue;
            if (!Fields.Contains(pair.Key)) return "unknown_field";
            var value = pair.Value as string;
            if (String.IsNullOrEmpty(value) || value.Length > 256) return "invalid_field";
        }
        if (Wire.Field(obj, "route") != route) return "route_mismatch";
        if (Wire.Field(obj, "terminal_id") != terminal) return "terminal_mismatch";
        if (!Events.Contains(Wire.Field(obj, "event"))) return "unknown_event";
        if (Wire.Field(obj, "session_id") == null) return "missing_session";
        return null;
    }

    string Handle(string body)
    {
        var obj = Wire.Json.Deserialize<Dictionary<string, object>>(body);
        var error = Validate(obj, route, terminal);
        object rawSeq;
        int seq = obj != null && obj.TryGetValue("seq", out rawSeq) && rawSeq is int ? (int)rawSeq : 0;
        lock (gate) {
            received++;
            if (closed) error = "closed";
            if (error == null && (seq < maxSeq || (seq == maxSeq && body != lastBody))) error = "sequence_out_of_order";
            if (error != null) return Wire.Json.Serialize(new { v = 1, seq, ok = false, error });
            if (seq != maxSeq) {
                status.Apply(obj);
                maxSeq = seq;
                lastBody = body;
                applied++;
            }
            if (published != status.Current) {
                emit(status.Current);
                published = status.Current;
                written++;
            }
            Launcher.Debug(String.Format("seq={0} event={1} state={2}", seq, Wire.Field(obj, "event"), published));
            return Wire.Json.Serialize(new { v = 1, seq, ok = true });
        }
    }

    internal void Finish()
    {
        lock (gate) {
            if (closed) return;
            closed = true;
            if (published != null) { emit("clear"); written++; }
            Launcher.Debug(String.Format("received={0} applied={1} osc_written={2}", received, applied, written));
        }
    }

    public void Dispose() { lock (gate) { closed = true; pipe.Dispose(); } }
}
