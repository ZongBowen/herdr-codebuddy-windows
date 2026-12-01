using System;
using System.Collections.Generic;
using System.IO.Pipes;
using System.IO;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

internal static class Reporter
{
    static int Main(string[] args)
    {
        int seq;
        if (args.Length != 3 || !Regex.IsMatch(args[0], @"\A[0-9a-f]{32}\z") ||
            !int.TryParse(args[1], out seq) || seq < 1) return 2;
        try {
            var report = Send(args[0], seq, args[2]);
            return report.Wait(240) ? report.Result : 4;
        } catch (Exception) { return 3; }
    }

    static async Task<int> Send(string route, int seq, string body)
    {
        using (var pipe = new NamedPipeClientStream(".", "herdr-codebuddy-" + route,
            PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification)) {
            try { await pipe.ConnectAsync(100); } catch (TimeoutException) { return 3; }
            try {
                await Wire.Write(pipe, body, CancellationToken.None);
                var ack = Wire.Json.Deserialize<Dictionary<string, object>>(await Wire.Read(pipe, CancellationToken.None));
                if (!Equals(ack["seq"], seq) || !Equals(ack["v"], 1)) return 6;
                if (Equals(ack["ok"], true)) return 0;
                object rawError;
                var error = ack.TryGetValue("error", out rawError) ? rawError as string : null;
                return error == "output_busy" || error == "write_failed" || error == "output_full" ? 7 : 5;
            } catch (IOException) { return 6; }
            catch (ArgumentException) { return 6; }
            catch (InvalidDataException) { return 6; }
            catch (KeyNotFoundException) { return 6; }
        }
    }
}
