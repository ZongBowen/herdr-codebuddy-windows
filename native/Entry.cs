using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

internal static class Entry
{
    static int Main(string[] args)
    {
        try {
            string bin = AppDomain.CurrentDomain.BaseDirectory;
            var pointer = Path.Combine(bin, "current.txt");
            bool app = AppDomain.CurrentDomain.FriendlyName.StartsWith("herdr-codebuddy-app", StringComparison.OrdinalIgnoreCase);
            if (!File.Exists(pointer) && (!app || File.Exists(Path.Combine(bin, "install.lock"))))
                throw new IOException("Missing installed version pointer");
            if (File.Exists(pointer)) {
                using (File.Open(Path.Combine(bin, "install.lock"), FileMode.Open, FileAccess.Read, FileShare.Read)) {
                    var version = File.ReadAllText(pointer).Trim();
                    if (!Regex.IsMatch(version, @"\A[0-9a-f]{64}\z")) throw new IOException("Invalid installed version");
                    var target = Path.Combine(bin, "..", "versions", version, "bin",
                        app ? "herdr-codebuddy-app.exe" : "herdr-codebuddy.exe");
                    return Launcher.Start(Launcher.Command(target, args));
                }
            }
            string exe = Path.Combine(bin, "herdr-codebuddy.exe");
            string task = null, cwd = Environment.CurrentDirectory;
            if (app && args.SequenceEqual(new[] { "resume" })) {
                var records = Diagnostics.Sessions();
                if (records.Count == 0) { Console.Error.WriteLine("No observed CodeBuddy sessions."); return 1; }
                for (int i = 0; i < records.Count; i++)
                    Console.WriteLine("{0}  {1}  {2}", i + 1, records[i]["session_id"], records[i]["cwd"]);
                Console.Write("Resume session number: ");
                int n;
                if (!int.TryParse(Console.ReadLine(), out n) || n < 1 || n > records.Count) return 2;
                var record = records[n - 1];
                cwd = (string)record["cwd"];
                args = new[] { "run", "--resume", (string)record["session_id"] };
            } else if (app) {
                if (args.Length < 1 || args.Length > 2 || args[0] != "run") return 2;
                if (args.Length == 2) task = args[1];
                args = new[] {"run"};
            }
            var info = Launcher.Command(exe, args);
            info.WorkingDirectory = cwd;
            info.EnvironmentVariables.Remove("HERDR_CODEBUDDY_FIRST_TASK");
            if (!String.IsNullOrWhiteSpace(task)) info.EnvironmentVariables["HERDR_CODEBUDDY_FIRST_TASK"] = task;
            return Launcher.Start(info);
        } catch (Exception e) { Console.Error.WriteLine("[herdr-codebuddy] " + e.Message); return 1; }
    }
}
