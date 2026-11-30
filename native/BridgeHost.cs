using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

internal static class BridgeHost
{
    static int Main()
    {
        try {
            string route = Launcher.Env("HERDR_CODEBUDDY_ROUTE"), terminal = Launcher.Env("HC_TERMINAL_ID");
            int pid;
            if (route == null || terminal == null || !Int32.TryParse(Launcher.Env("HERDR_CODEBUDDY_PARENT"), out pid)) return 2;
            Console.CancelKeyPress += (s, e) => e.Cancel = true;
            using (var parent = Process.GetProcessById(pid))
            using (var exited = new ManualResetEvent(false))
            using (var stop = EventWaitHandle.OpenExisting(@"Local\herdr-stop-" + route))
            using (var ready = EventWaitHandle.OpenExisting(@"Local\herdr-ready-" + route))
            using (var writer = new Mutex(false, @"Local\herdr-writer-" + Launcher.Scope())) {
                if (!Launcher.Acquire(writer, 3000)) return 1;
                exited.SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(parent.Handle, false);
                var first = new FirstMessage(terminal, Launcher.Env("HERDR_CODEBUDDY_FIRST_TASK"));
                Environment.SetEnvironmentVariable("HERDR_CODEBUDDY_FIRST_TASK", null);
                using (var server = new Server(route, terminal, Launcher.Emit, true, null, first)) {
                    ready.Set();
                    WaitHandle.WaitAny(new WaitHandle[] { exited, stop });
                    first.Close();
                    server.Finish();
                    // End any blocked console write before Windows releases writer to a successor.
                    Environment.Exit(0);
                }
            }
            return 0;
        } catch (Exception e) { Launcher.Debug("bridge " + e.GetType().Name); return 1; }
    }
}

internal sealed class FirstMessage
{
    readonly string terminal;
    readonly object gate = new object();
    string message;
    Process sender;
    internal volatile string Result;
    internal Action Changed;

    internal FirstMessage(string terminal, string message)
    {
        this.terminal = terminal;
        this.message = message;
        Result = message == null ? null : "waiting_for_idle";
    }

    internal void Ready()
    {
        lock (gate) {
            if (message == null) return;
            string text = message;
            message = null;
            try {
                var hc = Launcher.Find("hc.exe");
                if (hc == null) throw new FileNotFoundException("hc.exe");
                var info = Launcher.Command(hc, "send", "--if", "idle", "--", terminal, text);
                info.RedirectStandardOutput = info.RedirectStandardError = true;
                sender = Process.Start(info);
                sender.StandardOutput.ReadToEndAsync();
                sender.StandardError.ReadToEndAsync();
                Result = "sending";
                ThreadPool.QueueUserWorkItem(_ => Observe(sender));
            } catch (Exception e) { Result = e.GetType().Name; }
        }
    }

    void Observe(Process process)
    {
        try {
            if (!process.WaitForExit(8000)) { process.Kill(); Result = "timeout"; }
            else Result = process.ExitCode == 0 ? "sent" : "send_failed";
        } catch (Exception e) { Result = e.GetType().Name; }
        finally {
            lock (gate) { sender = null; process.Dispose(); }
        }
        if (Result != "sent") Launcher.Debug("first message " + Result);
        if (Changed != null) Changed();
    }

    internal void Close()
    {
        lock (gate) {
            if (message != null) { Result = "no_trusted_idle"; message = null; }
            if (sender != null && !sender.HasExited) {
                try { sender.Kill(); } catch (InvalidOperationException) {}
            }
        }
    }
}
