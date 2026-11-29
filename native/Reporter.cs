using System;
using System.Collections.Generic;
using System.IO.Pipes;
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
            return report.Wait(250) && report.Result ? 0 : 1;
        } catch (Exception) { return 1; }
    }

    static async Task<bool> Send(string route, int seq, string body)
    {
        using (var pipe = new NamedPipeClientStream(".", "herdr-codebuddy-" + route,
            PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification)) {
            await pipe.ConnectAsync(250);
            await Wire.Write(pipe, body, CancellationToken.None);
            var ack = Wire.Json.Deserialize<Dictionary<string, object>>(await Wire.Read(pipe, CancellationToken.None));
            return Equals(ack["ok"], true) && Equals(ack["seq"], seq) && Equals(ack["v"], 1);
        }
    }
}
