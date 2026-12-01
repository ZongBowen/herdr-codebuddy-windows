using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

internal static class Diagnostics
{
    const int MaxSessions = 128;
    static readonly TimeSpan SessionAge = TimeSpan.FromDays(90);
    internal static string DirectoryPath {
        get { return Path.Combine(Launcher.Env("XDG_STATE_HOME") ?? Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "herdr-codebuddy", "state"); }
    }

    internal static void Save(string file, object snapshot)
    {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(DirectoryPath, file + ".json")));
            var path = Path.Combine(DirectoryPath, file + ".json");
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                File.WriteAllText(temp, Wire.Json.Serialize(snapshot));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            } finally { File.Delete(temp); }
        } catch (Exception e) { Launcher.Debug("diagnostics " + e.GetType().Name); }
    }

    internal static List<Dictionary<string,object>> Sessions()
    {
        var records = new List<Dictionary<string,object>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string dir = Path.Combine(DirectoryPath, "sessions");
        if (Directory.Exists(dir)) foreach (var path in Directory.GetFiles(dir, "*.json").OrderByDescending(File.GetLastWriteTimeUtc)) {
            Dictionary<string,object> row = null;
            try { row = Wire.Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(path)); }
            catch (Exception) { RemoveSession(path); continue; }
            string sid = Wire.Field(row, "session_id"), cwd = Wire.Field(row, "cwd");
            var stale = DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > SessionAge;
            if (sid != null && Launcher.ResumeId(sid) && Directory.Exists(cwd)
                && !stale && Wire.Field(row, "core") == Launcher.Env("HC_TERMINAL_SOCKET") && seen.Add(sid)) {
                if (records.Count < MaxSessions) records.Add(row);
                else RemoveSession(path);
            } else if (!Directory.Exists(cwd) || stale || sid == null || !Launcher.ResumeId(sid)) {
                RemoveSession(path);
            }
        }
        return records;
    }

    static void RemoveSession(string path)
    {
        try { File.Delete(path); } catch (IOException) { Launcher.Debug("session cleanup " + path); }
        catch (UnauthorizedAccessException) { Launcher.Debug("session cleanup " + path); }
    }

    static string Version(string cli)
    {
        if (cli == null) return null;
        var info = Launcher.Command(cli, "--version");
        info.RedirectStandardOutput = info.RedirectStandardError = info.CreateNoWindow = true;
        using (var p = Process.Start(info)) {
            var output = p.StandardOutput.ReadToEndAsync();
            p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { KillTree(p); return null; }
            return p.ExitCode == 0 && output.Wait(500) ? output.Result.Trim() : null;
        }
    }

    static void KillTree(Process process)
    {
        try {
            using (var taskkill = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                "/PID " + process.Id + " /T /F") { UseShellExecute = false, CreateNoWindow = true })) {
                taskkill.WaitForExit(1000);
            }
        } catch (Exception e) { Launcher.Debug("version process cleanup " + e.GetType().Name); }
        try { if (!process.HasExited) process.Kill(); } catch (Exception) {}
    }

    internal static int Doctor(string cli, string plugin, bool files, bool json)
    {
        var version = Version(cli);
        var terminal = Launcher.Env("HC_TERMINAL_ID");
        string file = null;
        if (Directory.Exists(DirectoryPath)) {
            file = terminal != null ? Path.Combine(DirectoryPath, Launcher.Scope() + ".json")
                : Directory.EnumerateFiles(DirectoryPath, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }
        Dictionary<string,object> observed = null;
        if (file != null && File.Exists(file)) {
            observed = Wire.Json.Deserialize<Dictionary<string,object>>(File.ReadAllText(file));
            bool active = Equals(observed["route_active"], true);
            if (active) {
                try {
                    using (var p = Process.GetProcessById((int)observed["bridge_pid"]))
                        active = !p.HasExited && p.StartTime.ToUniversalTime().ToString("o") == Wire.Field(observed, "bridge_started");
                } catch (ArgumentException e) { active = false; Launcher.Debug("bridge probe " + e.GetType().Name); }
                catch (InvalidOperationException e) { active = false; Launcher.Debug("bridge probe " + e.GetType().Name); }
                catch (System.ComponentModel.Win32Exception e) { active = false; Launcher.Debug("bridge probe " + e.GetType().Name); }
                catch (UnauthorizedAccessException e) { active = false; Launcher.Debug("bridge probe " + e.GetType().Name); }
            }
            var marker = Wire.Field(observed, "marker");
            bool loaded = observed.ContainsKey("mod_loaded") && Equals(observed["mod_loaded"], true);
            if (marker != null && Path.GetFileName(marker) == marker)
                loaded |= File.Exists(Path.Combine(DirectoryPath, marker));
            bool listenerFailed = observed.ContainsKey("listener_failed") && Equals(observed["listener_failed"], true);
            observed["route_status"] = active ? "active" : Equals(observed["route_active"], true) ? "stale" :
                listenerFailed ? "listener_failed" : "closed";
            observed["route_active"] = active;
            observed["mod_status"] = Equals(observed["mod_observed"], true) ? "delivered" : loaded ? "loaded_no_delivery" : "unobserved";
            observed.Remove("marker");
        }
        var manifest = Path.Combine(plugin, ".codebuddy-plugin", "compatibility.json");
        var tested = File.Exists(manifest) ? Wire.Json.Deserialize<string[]>(File.ReadAllText(manifest)) : new string[0];
        var result = new { cli, cli_version = version, tested_version = tested.Contains(version), tested_versions = tested,
            plugin, files, process_allowed = Launcher.Env("CBC_MODS_ALLOW_PROCESS") != "0", terminal,
            core_socket = !String.IsNullOrEmpty(Launcher.Env("HC_TERMINAL_SOCKET")), observed };
        Console.WriteLine(json ? Wire.Json.Serialize(result) : String.Format("CodeBuddy {0} ({1})\nPlugin {2}\nFiles present: {3}\nMod processes allowed: {4}\nLast bridge observation: {5}",
            version ?? "(unknown)", cli ?? "missing", plugin, files, result.process_allowed, Wire.Json.Serialize(observed)));
        return files && version != null && result.process_allowed ? 0 : 1;
    }
}
