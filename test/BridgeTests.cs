using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Diagnostics;

internal static class BridgeTests
{
    static void Check(bool ok, string name) { if (!ok) throw new Exception(name); }
    static NamedPipeClientStream Connect(string route)
    {
        var p = new NamedPipeClientStream(".", "herdr-codebuddy-" + route, PipeDirection.InOut, PipeOptions.Asynchronous);
        p.Connect(1000);
        return p;
    }
    static Dictionary<string, object> Send(string route, object message)
    {
        using (var client = Connect(route)) {
            Wire.Write(client, Wire.Json.Serialize(message), CancellationToken.None).Wait();
            var read = Wire.Read(client, CancellationToken.None);
            Check(read.Wait(1000), "ACK timeout");
            return Wire.Json.Deserialize<Dictionary<string, object>>(read.Result);
        }
    }
    static int Main()
    {
        try { Run(); return 0; }
        catch (Exception e) { Console.Error.WriteLine(e.GetBaseException().Message); return 1; }
    }

    static void Faults()
    {
        string route = Guid.NewGuid().ToString("N");
        var start = new { v = 1, seq = 1, route, terminal_id = "t1", session_id = "s", @event = "session.start" };
        int opened = 0, writes = 0;
        Func<NamedPipeServerStream> open = () => {
            if (Interlocked.Increment(ref opened) == 2) throw new IOException("temporary listener failure");
            return new NamedPipeServerStream("herdr-codebuddy-" + route, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        };
        using (var bridge = new Server(route, "t1", state => {
            if (++writes == 1 || state == "clear") throw new IOException("injected write failure");
        }, false, open)) {
            Check(Equals(Send(route, start)["error"], "write_failed"), "failed OSC acknowledged");
            Check(Equals(Send(route, start)["ok"], true) && writes == 2 && opened >= 3, "identical replay after reopen");
            bridge.Finish();
            Check(writes == 3, "clear failure did not reach writer");
        }
        foreach (var exit in new[] { 0, 37 }) {
            var child = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit " + exit)
                { UseShellExecute = false, CreateNoWindow = true };
            Check(Launcher.WithCleanup(() => Launcher.Start(child), () => { throw new IOException("clear failed"); }) == exit,
                "cleanup replaced CLI exit code");
        }
        route = Guid.NewGuid().ToString("N");
        var release = new ManualResetEvent(false);
        using (var bridge = new Server(route, "t1", state => release.WaitOne())) {
            try {
                var clock = Stopwatch.StartNew();
                var ack = Send(route, new { v = 1, seq = 1, route, terminal_id = "t1", session_id = "s", @event = "session.start" });
                Check(Equals(ack["error"], "output_busy") && clock.ElapsedMilliseconds < 1000, "backpressure blocked ACK");
                clock.Restart();
                bridge.Finish();
                Check(clock.ElapsedMilliseconds < 1500, "backpressure blocked Finish");
            } finally { release.Set(); }
        }
    }

    static void PromptGeneration()
    {
        var status = new Status();
        status.Apply(new Dictionary<string, object> {
            {"event", "session.start"}, {"session_id", "s"} });
        status.Apply(new Dictionary<string, object> {
            {"event", "prompt.submit"}, {"session_id", "s"}, {"generation_id", "new"} });
        status.Apply(new Dictionary<string, object> {
            {"event", "classic.Stop"}, {"session_id", "s"}, {"generation_id", "old"}, {"reason", "aborted"} });
        Check(status.Current == "working", "stale prompt stop ended current prompt");
        status.Apply(new Dictionary<string, object> {
            {"event", "classic.Stop"}, {"session_id", "s"}, {"generation_id", "new"}, {"reason", "aborted"} });
        Check(status.Current == "idle", "current prompt stop was ignored");
    }

    static void Run()
    {
        var frames = new List<string>();
        var route = Guid.NewGuid().ToString("N");
        using (var bridge = new Server(route, "t1", frames.Add)) {
            var start = new { v = 1, seq = 1, route, terminal_id = "t1", session_id = "s", @event = "session.start" };
            Check(Equals(Send(route, start)["ok"], true), "start");
            Check(Equals(Send(route, start)["ok"], true) && frames.Count == 1, "duplicate emitted twice");
            Check(Equals(Send(route, new { v = 1, seq = 100, route, terminal_id = "t2", session_id = "s", @event = "session.start" })["error"], "terminal_mismatch"), "terminal mismatch");
            Check(Equals(Send(route, new { v = 1, seq = 1, route = "bad", terminal_id = "t1", session_id = "s", @event = "session.start" })["error"], "route_mismatch"), "cached ACK disclosed");
            using (var hung = Connect(route)) {
                hung.WriteByte(4);
                Thread.Sleep(400);
                Check(Equals(Send(route, start)["ok"], true), "stalled client retained the pipe");
            }
            int seq = 1;
            Action<string,string,string,string,string> send = (name, sid, turn, request, reason) => {
                var e = new Dictionary<string, object> { {"v", 1}, {"seq", ++seq}, {"route", route},
                    {"terminal_id", "t1"}, {"session_id", sid}, {"event", name}, {"generation_id", "g"} };
                if (turn != null) e["turn_id"] = turn;
                if (request != null) e["request_id"] = request;
                if (reason != null) e["reason"] = reason;
                if (name == "classic.Notification") e["notification_type"] = "permission_prompt";
                Check(Equals(Send(route, e)["ok"], true), name);
            };
            send("turn.start", "s", "t", null, null);
            send("classic.Notification", "s", null, null, null);
            send("classic.PermissionRequest", "s", null, "a", null);
            Check(frames.Count == 3, "out-of-order permission status");
            send("tool.call.complete", "s", null, "unrelated", null);
            send("turn.complete", "s", "t", null, "answer");
            Check(frames.Count == 4 && frames[3] == "done" && bridge.Unresolved == 1, "blocked turn did not recover");
            send("turn.start", "s", "t2", null, null);
            send("classic.PermissionRequest", "s", null, "b", null);
            send("classic.Notification", "s", null, null, null);
            send("tool.call.complete", "s", null, "b", null);
            Check(frames.Count == 7 && frames[6] == "working", "permission completion");
            send("turn.complete", "s", "t2", null, "answer");
            send("tool.call.complete", "s", null, "a", null);
            send("turn.complete", "s", "old", null, "answer");
            send("turn.start", "s", "t3", null, null);
            send("classic.Elicitation", "s", "t3", "q", null);
            send("classic.PermissionRequest", "s", null, "p1", null);
            send("classic.PermissionRequest", "s", null, "p2", null);
            send("classic.Notification", "s", null, null, null);
            send("classic.Notification", "s", null, null, null);
            send("tool.call.complete", "s", null, "p1", null);
            send("classic.ElicitationResult", "s", "t3", "q", null);
            Check(frames[frames.Count - 1] == "blocked:kind=permission", "question released unrelated permission");
            send("tool.call.complete", "s", null, "p2", null);
            send("turn.complete", "s", "t3", null, "answer");
            send("turn.start", "s", "t4", null, null);
            send("turn.complete", "s", "t4", null, "unexpected");
            send("turn.complete", "s", "t4", null, "answer");
            send("session.end", "s", null, null, null);
            send("session.start", "s", null, null, null);
            bridge.Finish();
            bridge.Finish();
        }
        Check(string.Join(",", frames) == "idle,working,blocked:kind=permission,done,working,blocked:kind=permission,working,done,working,blocked:kind=question,blocked:kind=permission,working,done,working,done,clear", "status lifecycle");
        Faults();
        PromptGeneration();
        using (var shortFrame = new MemoryStream(new byte[] { 0xff, 0xff, 0xff, 0xff }))
            try { Wire.Read(shortFrame, CancellationToken.None).GetAwaiter().GetResult(); throw new Exception("invalid size accepted"); }
            catch (InvalidDataException) {}
        Console.WriteLine("Passed framing, pipe timeout, ACK replay, routing, out-of-order permission, blocked recovery, stale turn and clear checks.");
    }
}
