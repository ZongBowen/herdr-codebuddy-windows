using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

internal static class Launcher
{
    internal static string Env(string key) { return Environment.GetEnvironmentVariable(key); }
    internal static void Debug(string message)
    {
        if (Env("HERDR_CODEBUDDY_DEBUG") == "1") Console.Error.WriteLine("[herdr-codebuddy] " + message);
    }
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int number);
    [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr handle, out uint mode);
    [DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr handle, uint mode);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool WriteFile(IntPtr handle, byte[] data, int length, out int count, IntPtr overlapped);
    static readonly IntPtr Output = GetStdHandle(-11);
    internal static string Scope()
    {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(
            (Env("HC_TERMINAL_SOCKET") ?? "").ToUpperInvariant() + "\n" + Env("HC_TERMINAL_ID")))).Replace("-", "");
    }

    internal static string Find(params string[] names)
    {
        foreach (var dir in (Env("PATH") ?? "").Split(Path.PathSeparator)) {
            var entry = dir.Trim().Trim('"');
            if (!Path.IsPathRooted(entry)) continue;
            foreach (var name in names) {
                var file = Path.Combine(entry, name);
                if (File.Exists(file)) return file;
            }
        }
        return null;
    }

    static string FindCli()
    {
        string path = Env("HERDR_CODEBUDDY_CLI");
        if (String.IsNullOrEmpty(path)) return Find("codebuddy.exe", "codebuddy.cmd");
        if (!(Path.IsPathRooted(path) && (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("HERDR_CODEBUDDY_CLI requires an absolute exe or cmd path");
        return File.Exists(path) ? Path.GetFullPath(path) : null;
    }

    internal static string Quote(string arg)
    {
        var text = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in arg) {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') text.Append('\\', slashes + 1);
            text.Append('\\', slashes).Append(c);
            slashes = 0;
        }
        return text.Append('\\', slashes * 2).Append('"').ToString();
    }

    internal static ProcessStartInfo Command(string file, params string[] args)
    {
        if (!file.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            return new ProcessStartInfo(file, String.Join(" ", args.Select(Quote))) { UseShellExecute = false };
        // npm's cmd-shim expands its own directory in an unquoted SET. Resolve the
        // standard, argument-free Node wrapper when that directory has cmd syntax.
        if (Path.GetDirectoryName(file).IndexOfAny("&()!^%".ToCharArray()) >= 0) {
            var npm = NpmNodeCommand(file, args);
            if (npm != null) return npm;
        }
        // Expand private variables exactly once inside double quotes. All permitted
        // values are paths, switches or a validated resume ID, never shell fragments.
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false };
        var words = new List<string>();
        foreach (var value in new[] { file }.Concat(args)) {
            if (value.IndexOfAny(new[] {'"', '\r', '\n', '\0'}) >= 0) throw new ArgumentException("Invalid cmd argument");
            var key = "HERDR_ARG_" + words.Count;
            info.EnvironmentVariables[key] = value;
            words.Add("\"%" + key + "%\"");
        }
        info.Arguments = "/d /v:off /s /c \"" + String.Join(" ", words) + "\"";
        return info;
    }

    static ProcessStartInfo NpmNodeCommand(string file, string[] args)
    {
        if (new FileInfo(file).Length > 8192) return null;
        var lines = File.ReadAllLines(file).Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
        var prologue = new[] {
            "@ECHO off", "GOTO start", ":find_dp0", "SET dp0=%~dp0", "EXIT /b", ":start", "SETLOCAL", "CALL :find_dp0",
            "IF EXIST \"%dp0%\\node.exe\" (", "SET \"_prog=%dp0%\\node.exe\"", ") ELSE (", "SET \"_prog=node\"",
            "SET PATHEXT=%PATHEXT:;.JS;=;%", ")"
        };
        if (lines.Length != prologue.Length + 1 || !lines.Take(prologue.Length).SequenceEqual(prologue, StringComparer.OrdinalIgnoreCase))
            return null;
        const string invoke = "endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & \"%_prog%\"";
        var last = lines[lines.Length - 1];
        if (!last.StartsWith(invoke, StringComparison.OrdinalIgnoreCase)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(last.Substring(invoke.Length), @"^\s+""%dp0%\\([^""%]+)"" %\*$");
        if (!match.Success) return null;
        var dir = Path.GetDirectoryName(file);
        var node = Path.Combine(dir, "node.exe");
        if (!File.Exists(node)) node = Find("node.exe");
        if (node == null) throw new FileNotFoundException("npm CodeBuddy shim requires node.exe");
        var script = Path.GetFullPath(Path.Combine(dir, match.Groups[1].Value));
        return Command(node, new[] { script }.Concat(args).ToArray());
    }

    internal static void Emit(string state)
    {
        var frame = Encoding.ASCII.GetBytes("\x1b]7501;state=" + state + ":app=codebuddy\x1b\\");
        int count;
        if (!WriteFile(Output, frame, frame.Length, out count, IntPtr.Zero) || count != frame.Length)
            throw new IOException("OSC write failed");
    }

    internal static int Start(ProcessStartInfo info)
    {
        ConsoleCancelEventHandler cancel = (sender, e) => { e.Cancel = true; };
        Console.CancelKeyPress += cancel;
        try {
            using (var child = Process.Start(info)) { child.WaitForExit(); return child.ExitCode; }
        } finally { Console.CancelKeyPress -= cancel; }
    }

    internal static bool Acquire(Mutex mutex, int ms)
    {
        try { return mutex.WaitOne(ms); } catch (AbandonedMutexException) { return true; }
    }

    internal static int WithCleanup(Func<int> run, Action finish)
    {
        try { return run(); }
        finally {
            try { finish(); } catch (Exception e) { Debug("bridge cleanup " + e.GetType().Name); }
        }
    }

    static int Run(ProcessStartInfo info)
    {
        string term = Env("HC_TERMINAL_ID"), socket = Env("HC_TERMINAL_SOCKET");
        info.EnvironmentVariables.Remove("HERDR_CODEBUDDY_ROUTE");
        info.EnvironmentVariables.Remove("HERDR_CODEBUDDY_FIRST_TASK");
        info.EnvironmentVariables.Remove("HERDR_CODEBUDDY_MOD_MARKER");
        uint mode;
        if (String.IsNullOrEmpty(term) || String.IsNullOrEmpty(socket) || !GetConsoleMode(Output, out mode)
            || ((mode & 4) == 0 && !SetConsoleMode(Output, mode | 4))) return Start(info);
        using (var owner = new Mutex(false, @"Local\herdr-codebuddy-" + Scope())) {
            if (!Acquire(owner, 0)) throw new InvalidOperationException("A launcher already owns this Core terminal");
            try {
                var bytes = new byte[16];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
                string route = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
                var host = Command(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "herdr-bridge.exe"));
                var marker = Path.Combine(Diagnostics.DirectoryPath, Guid.NewGuid().ToString("N") + ".loaded");
                host.EnvironmentVariables["HERDR_CODEBUDDY_MOD_MARKER"] = marker;
                info.EnvironmentVariables["HERDR_CODEBUDDY_MOD_MARKER"] = marker;
                host.EnvironmentVariables["HERDR_CODEBUDDY_ROUTE"] = route;
                host.EnvironmentVariables["HERDR_CODEBUDDY_PARENT"] = Process.GetCurrentProcess().Id.ToString();
                using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\herdr-ready-" + route))
                using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\herdr-stop-" + route))
                using (var worker = Process.Start(host)) {
                    return WithCleanup(() => {
                        if (!ready.WaitOne(5000) || worker.HasExited) throw new IOException("Bridge unavailable");
                        info.EnvironmentVariables["HERDR_CODEBUDDY_ROUTE"] = route;
                        return Start(info);
                    }, () => {
                        stop.Set();
                        if (!worker.WaitForExit(2000)) { worker.Kill(); worker.WaitForExit(500); }
                    });
                }
            } finally { owner.ReleaseMutex(); }
        }
    }

    internal static bool ResumeId(string value)
    {
        return System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9._:-]{0,255}\z");
    }

    static int Main(string[] args)
    {
        try {
            bool doctor = args.SequenceEqual(new[] {"doctor"}) || args.SequenceEqual(new[] {"doctor", "--json"});
            bool resume = args.Length == 3 && args[1] == "--resume" && ResumeId(args[2]);
            if (!doctor && !(args.Length > 0 && args[0] == "run" && (args.Length == 1 || resume))) {
                Console.Error.WriteLine("Usage: herdr-codebuddy run [--resume <id>] | doctor [--json]");
                return 2;
            }
            string cli = FindCli();
            string plugin = Path.GetFullPath(Env("HERDR_CODEBUDDY_PLUGIN_DIR") ??
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "plugin"));
            bool files = new[] { ".codebuddy-plugin/plugin.json", "hooks/hooks.json", "hooks/register.ts", "bin/herdr-event.exe" }
                .All(relative => File.Exists(Path.Combine(plugin, relative)))
                && File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "herdr-bridge.exe"));
            if (doctor) return Diagnostics.Doctor(cli, plugin, files, args.Length == 2);
            if (cli == null || !files) throw new FileNotFoundException("Missing CLI or adapter files. Run herdr-codebuddy doctor.");
            var argv = new List<string>();
            if (resume) argv.AddRange(new[] {"--resume", args[2]});
            argv.AddRange(new[] {"--plugin-dir", plugin});
            return Run(Command(cli, argv.ToArray()));
        } catch (Exception e) { Console.Error.WriteLine("[herdr-codebuddy] " + e.Message); return 1; }
    }
}
