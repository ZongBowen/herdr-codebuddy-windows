using System;
using System.ComponentModel;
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

    static string FindCli()
    {
        string path = Env("HERDR_CODEBUDDY_CLI");
        if (!String.IsNullOrEmpty(path)) {
            if (!Path.IsPathRooted(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("HERDR_CODEBUDDY_CLI must be an absolute path to codebuddy.exe");
            return File.Exists(path) ? path : null;
        }
        foreach (var dir in (Env("PATH") ?? "").Split(Path.PathSeparator)) {
            var entry = dir.Trim().Trim('"');
            if (!Path.IsPathRooted(entry)) continue;
            var file = Path.Combine(entry, "codebuddy.exe");
            if (File.Exists(file)) return file;
        }
        return null;
    }

    // Quote one argv element according to the Windows C runtime rules.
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

    static void Emit(string state)
    {
        var frame = Encoding.ASCII.GetBytes("\x1b]7501;state=" + state + ":app=codebuddy\x1b\\");
        int count;
        if (!WriteFile(Output, frame, frame.Length, out count, IntPtr.Zero) || count != frame.Length)
            throw new IOException("OSC write failed");
    }

    static int Start(ProcessStartInfo info, Server server)
    {
        ConsoleCancelEventHandler cancel = (sender, e) => { e.Cancel = true; };
        Console.CancelKeyPress += cancel;
        try {
            using (var child = Process.Start(info)) {
                child.WaitForExit();
                if (server != null) server.Finish();
                return child.ExitCode;
            }
        } finally { Console.CancelKeyPress -= cancel; }
    }

    static int Run(ProcessStartInfo info)
    {
        string term = Env("HC_TERMINAL_ID"), socket = Env("HC_TERMINAL_SOCKET");
        info.EnvironmentVariables.Remove("HERDR_CODEBUDDY_ROUTE");
        uint mode;
        if (String.IsNullOrEmpty(term) || String.IsNullOrEmpty(socket) || !GetConsoleMode(Output, out mode)
            || ((mode & 4) == 0 && !SetConsoleMode(Output, mode | 4))) return Start(info, null);
        // Hold ownership through the final WriteFile. The OS releases an abandoned mutex.
        string scope;
        using (var sha = SHA256.Create()) scope = BitConverter.ToString(sha.ComputeHash(
            Encoding.UTF8.GetBytes(socket.ToUpperInvariant() + "\n" + term))).Replace("-", "");
        using (var owner = new Mutex(false, @"Local\herdr-codebuddy-" + scope)) {
            bool acquired;
            try { acquired = owner.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new InvalidOperationException("A CodeBuddy launcher already owns this Core terminal");
            try {
                var bytes = new byte[16];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
                var route = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
                using (var server = new Server(route, term, Emit)) {
                    info.EnvironmentVariables["HERDR_CODEBUDDY_ROUTE"] = route;
                    return Start(info, server);
                }
            } finally { owner.ReleaseMutex(); }
        }
    }

    static int Main(string[] args)
    {
        try {
            bool doctor = args.Length > 0 && args[0] == "doctor";
            bool json = doctor && args.Length == 2 && args[1] == "--json";
            bool resume = args.Length == 3 && args[1] == "--resume" && args[2].Length > 0 && !args[2].StartsWith("-");
            if (!(doctor && (json || args.Length == 1)) &&
                !(args.Length > 0 && args[0] == "run" && (args.Length == 1 || resume))) {
                Console.Error.WriteLine("Usage: herdr-codebuddy run [--resume <id>] | doctor [--json]");
                return 2;
            }
            string cli = FindCli();
            string plugin = Path.GetFullPath(Env("HERDR_CODEBUDDY_PLUGIN_DIR") ??
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "plugin"));
            bool files = new[] { ".codebuddy-plugin/plugin.json", "hooks/hooks.json", "hooks/register.ts", "bin/herdr-event.exe" }
                .All(relative => File.Exists(Path.Combine(plugin, relative)));
            if (doctor) {
                var result = new { cli, plugin, files, process_allowed = Env("CBC_MODS_ALLOW_PROCESS") != "0",
                    terminal = Env("HC_TERMINAL_ID"), core_socket = !String.IsNullOrEmpty(Env("HC_TERMINAL_SOCKET")) };
                Console.WriteLine(json ? Wire.Json.Serialize(result) : String.Format("CodeBuddy: {0}\nMod: {1}\nFiles present: {2}\nMod processes allowed: {3}",
                    cli ?? "(missing)", plugin, files, result.process_allowed));
                return files && cli != null && result.process_allowed ? 0 : 1;
            }
            if (cli == null || !files) throw new FileNotFoundException("Missing codebuddy.exe or Mod files. Run herdr-codebuddy doctor.");
            string argv = (resume ? "--resume " + Quote(args[2]) + " " : "") + "--plugin-dir " + Quote(plugin);
            return Run(new ProcessStartInfo(cli, argv) { UseShellExecute = false });
        } catch (Exception e) {
            Console.Error.WriteLine("[herdr-codebuddy] " + e.Message);
            return 1;
        }
    }
}
