using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static class Wire
{
    internal const int MaxPayload = 4092;
    internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    internal static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = MaxPayload, RecursionLimit = 4 };

    internal static async Task<string> Read(Stream stream, CancellationToken stop)
    {
        var header = new byte[4];
        await ReadAll(stream, header, stop);
        int length = BitConverter.ToInt32(header, 0);
        if (length <= 0 || length > MaxPayload) throw new InvalidDataException("frame_size");
        var body = new byte[length];
        await ReadAll(stream, body, stop);
        return Utf8.GetString(body);
    }

    static async Task ReadAll(Stream stream, byte[] bytes, CancellationToken stop)
    {
        int offset = 0;
        while (offset < bytes.Length) {
            int count = await stream.ReadAsync(bytes, offset, bytes.Length - offset, stop);
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
    }

    internal static Task Write(Stream stream, string text, CancellationToken stop)
    {
        var bytes = Utf8.GetBytes(text);
        if (bytes.Length > MaxPayload) throw new InvalidDataException("frame_size");
        var frame = new byte[4 + bytes.Length];
        BitConverter.GetBytes(bytes.Length).CopyTo(frame, 0);
        bytes.CopyTo(frame, 4);
        return stream.WriteAsync(frame, 0, frame.Length, stop);
    }

    internal static string Field(Dictionary<string, object> obj, string key)
    {
        object value;
        return obj.TryGetValue(key, out value) ? value as string : null;
    }
}
