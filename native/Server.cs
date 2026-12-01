using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

internal sealed class Server : IDisposable
{
    static readonly HashSet<string> Fields = new HashSet<string> {
        "event", "session_id", "turn_id", "request_id", "generation_id", "notification_type",
        "reason", "route", "terminal_id", "source", "decision", "kind", "drops", "failures"
    };
    static readonly HashSet<string> Events = new HashSet<string> {
        "session.start", "prompt.submit", "turn.start", "turn.complete", "session.compact", "session.end",
        "classic.PermissionRequest", "classic.Notification", "classic.Elicitation",
        "classic.ElicitationResult", "classic.Stop", "tool.call.complete"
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
    int reopenFailures, writeFailures;

    sealed class Publication
    {
        internal string State;
        internal readonly TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>();
    }
    readonly BlockingCollection<Publication> output = new BlockingCollection<Publication>(64);
    Publication latest;
    readonly Thread writer;
    readonly bool diagnostics;
    readonly FirstMessage first;
    readonly Func<NamedPipeServerStream> open;
    readonly string marker = Launcher.Env("HERDR_CODEBUDDY_MOD_MARKER");
    readonly string started = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().ToString("o");
    int rejected, framesFailed, drops;
    int[] failures = new int[4];
    string lastEvent, sessionId, lastTime;
    bool listening = true;
    internal int Unresolved { get { lock (gate) return status.Unresolved; } }
    readonly BlockingCollection<Action> diagnosticsQueue;
    readonly Thread diagnosticsWriter;

    internal Server(string route, string terminal, Action<string> emit, bool diagnostics = false,
        Func<NamedPipeServerStream> open = null, FirstMessage first = null)
    {
        this.route = route;
        this.terminal = terminal;
        this.emit = emit;
        this.diagnostics = diagnostics;
        this.first = first;
        this.open = open ?? Open;
        if (diagnostics) {
            diagnosticsQueue = new BlockingCollection<Action>(256);
            diagnosticsWriter = new Thread(DiagnosticsLoop) { IsBackground = true };
            diagnosticsWriter.Start();
        }
        acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        using (var user = WindowsIdentity.GetCurrent())
            acl.AddAccessRule(new PipeAccessRule(user.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        pipe = this.open();
        writer = new Thread(WriteLoop) { IsBackground = true };
        writer.Start();
        if (first != null) first.Changed = Snapshot;
        Snapshot();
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
                if (!closed) { Interlocked.Increment(ref framesFailed); Launcher.Debug("pipe " + e.GetType().Name); }
            }
            lock (gate) {
                connection.Dispose();
                if (closed) return;
                if (!Reopen()) break;
            }
        }
        Snapshot();
    }

    bool Reopen()
    {
        for (var attempt = 1; attempt <= 5 && !closed; attempt++) {
            try {
                pipe = this.open();
                return true;
            } catch (IOException) {
                reopenFailures++;
                Launcher.Debug(String.Format("pipe reopen failed attempt={0}", attempt));
                Thread.Sleep(25 * attempt);
            }
        }
        listening = false; Launcher.Debug("pipe reopen exhausted");
        return false;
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
        var kind = Wire.Field(obj, "kind");
        if (kind != null && kind != "permission" && kind != "question") return "invalid_kind";
        var counters = Wire.Field(obj, "failures");
        if (counters != null && !System.Text.RegularExpressions.Regex.IsMatch(counters, @"\A\d{1,9}(,\d{1,9}){3}\z")) return "invalid_counters";
        return null;
    }

    string Handle(string body)
    {
        var obj = Wire.Json.Deserialize<Dictionary<string, object>>(body);
        var error = Validate(obj, route, terminal);
        object rawSeq;
        int seq = obj != null && obj.TryGetValue("seq", out rawSeq) && rawSeq is int ? (int)rawSeq : 0;
        Publication wait = null;
        lock (gate) {
            received++;
            if (closed) error = "closed";
            if (error == null && (seq < maxSeq || (seq == maxSeq && body != lastBody))) error = "sequence_out_of_order";
            if (error == null) {
                if (seq != maxSeq) {
                    status.Apply(obj);
                    maxSeq = seq;
                    lastBody = body;
                    lastEvent = Wire.Field(obj, "event");
                    lastTime = DateTime.UtcNow.ToString("o");
                    if (status.Session != null && sessionId != status.Session) {
                        sessionId = status.Session;
                        Guid sessionGuid;
                        if (diagnostics && Guid.TryParse(sessionId, out sessionGuid)) {
                            var sessionFile = Path.Combine("sessions", Launcher.Scope() + "-" + sessionGuid.ToString("N"));
                            var sessionRecord = new { session_id = sessionId, cwd = Environment.CurrentDirectory,
                                core = Launcher.Env("HC_TERMINAL_SOCKET") };
                            QueueDiagnostic(() => Diagnostics.Save(sessionFile, sessionRecord));
                        }
                    }
                    int.TryParse(Wire.Field(obj, "drops"), out drops);
                    var counters = Wire.Field(obj, "failures");
                    if (counters != null) failures = Array.ConvertAll(counters.Split(','), int.Parse);
                    applied++;
                }
                if (status.Current != null) {
                    if (latest == null || latest.State != status.Current ||
                        (latest.Done.Task.IsCompleted && !latest.Done.Task.Result)) {
                        var item = new Publication { State = status.Current };
                        if (output.TryAdd(item)) latest = item;
                        else error = "output_full";
                    }
                    wait = latest;
                }
            }
        }
        if (error == null && wait != null) {
            if (!wait.Done.Task.Wait(100)) error = "output_busy";
            else if (!wait.Done.Task.Result) error = "write_failed";
        }
        if (error != null) Interlocked.Increment(ref rejected);
        else if (first != null && Wire.Field(obj, "event") == "session.start" &&
            status.Session == Wire.Field(obj, "session_id") && status.Current == "idle") first.Ready();
        Snapshot();
        return error == null ? Wire.Json.Serialize(new { v = 1, seq, ok = true })
            : Wire.Json.Serialize(new { v = 1, seq, ok = false, error });
    }

    void WriteLoop()
    {
        foreach (var item in output.GetConsumingEnumerable()) {
            try {
                if (item.State != published && (item.State != "clear" || published != null)) {
                    emit(item.State);
                    published = item.State;
                    Interlocked.Increment(ref written);
                }
                item.Done.SetResult(true);
            } catch {
                Interlocked.Increment(ref writeFailures);
                item.Done.SetResult(false);
            }
        }
    }

    void Snapshot()
    {
        if (!diagnostics) return;
        object snapshot;
        lock (gate) snapshot = new { terminal, bridge_pid = System.Diagnostics.Process.GetCurrentProcess().Id,
            first_message = first == null ? null : first.Result, session_id = sessionId, cwd = Environment.CurrentDirectory,
            core = Launcher.Env("HC_TERMINAL_SOCKET"), route_active = !closed && listening, listener_failed = !listening,
            bridge_started = started, marker = closed ? null : Path.GetFileName(marker),
            mod_loaded = applied > 0 || File.Exists(marker), mod_observed = applied > 0,
            last_event = lastEvent, last_event_utc = lastTime,
            received, applied, ignored = status.Ignored, unresolved = status.Unresolved, osc_written = written,
            rejected, frame_failures = framesFailed, write_failures = writeFailures, reopen_failures = reopenFailures,
            queue_drops = drops, reporter_connect = failures[0], reporter_timeout = failures[1],
            reporter_rejected = failures[2], reporter_frame = failures[3] };
        QueueDiagnostic(() => Diagnostics.Save(Launcher.Scope(), snapshot));
    }

    void QueueDiagnostic(Action action)
    {
        if (!diagnostics) return;
        try {
            if (!diagnosticsQueue.TryAdd(action)) Launcher.Debug("diagnostic queue full");
        } catch (InvalidOperationException) { }
    }

    void DiagnosticsLoop()
    {
        foreach (var action in diagnosticsQueue.GetConsumingEnumerable()) {
            try { action(); } catch (Exception e) { Launcher.Debug("diagnostics " + e.GetType().Name); }
        }
    }

    internal void Finish()
    {
        lock (gate) {
            if (closed) return;
            closed = true;
            // Retire queued writes before the final clear. A blocked WriteFile cannot hold gate.
            Publication old;
            while (output.TryTake(out old)) old.Done.TrySetResult(false);
            output.Add(new Publication { State = "clear" });
            output.CompleteAdding();
            pipe.Dispose();
        }
        writer.Join(500);
        Snapshot();
        if (diagnostics) {
            diagnosticsQueue.CompleteAdding();
            diagnosticsWriter.Join(500);
        }
        if (diagnostics && marker != null) {
            try { File.Delete(marker); } catch (IOException) {}
        }
    }
    public void Dispose() { Finish(); }
}
