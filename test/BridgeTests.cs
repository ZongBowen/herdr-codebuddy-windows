using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Threading;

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
            Check(frames.Count == 2, "false permission status");
            send("classic.Notification", "s", null, null, null);
            send("tool.call.complete", "s", null, "unrelated", null);
            send("turn.complete", "s", "t", null, "answer");
            Check(frames.Count == 3, "unrelated result cleared permission");
            send("tool.call.complete", "s", null, "a", null);
            send("turn.complete", "s", "old", null, "answer");
            send("turn.complete", "s", "t", null, "answer");
            send("session.end", "s", null, null, null);
            send("session.start", "s", null, null, null);
            bridge.Finish();
            bridge.Finish();
        }
        Check(string.Join(",", frames) == "idle,working,blocked:kind=permission,working,done,clear", "status lifecycle");
        using (var shortFrame = new MemoryStream(new byte[] { 0xff, 0xff, 0xff, 0xff }))
            try { Wire.Read(shortFrame, CancellationToken.None).GetAwaiter().GetResult(); throw new Exception("invalid size accepted"); }
            catch (InvalidDataException) {}
        Console.WriteLine("Passed framing, pipe timeout, ACK replay, routing, permission correlation, stale turn and clear checks.");
    }
}
