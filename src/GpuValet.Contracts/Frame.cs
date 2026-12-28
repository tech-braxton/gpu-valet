using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GpuValet.Contracts;

/// <summary>One message on the pipe: its length as 4 bytes, little-endian, then that many bytes of UTF-8 JSON.</summary>
public static class Frame
{
    public const int MaxBytes = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static async Task WriteAsync(Stream stream, Fields message, CancellationToken cancel = default)
    {
        var body = Utf8.GetBytes(message.ToJson());
        if (body.Length > MaxBytes) throw new ProtocolException("message is too large to send");
        // In one write, so that two messages cannot get mixed up half-way.
        var all = new byte[4 + body.Length];
        for (var i = 0; i < 4; i++) all[i] = (byte)(body.Length >> (8 * i));
        Buffer.BlockCopy(body, 0, all, 4, body.Length);
        await stream.WriteAsync(all, 0, all.Length, cancel).ConfigureAwait(false);
        await stream.FlushAsync(cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Null if the other side closed the pipe between two messages. After a ProtocolException from here the position in
    /// the stream is lost, so close the connection.
    /// </summary>
    public static async Task<Fields?> ReadAsync(Stream stream, CancellationToken cancel = default)
    {
        var head = new byte[4];
        var got = await FillAsync(stream, head, cancel).ConfigureAwait(false);
        if (got == 0) return null;
        if (got < 4) throw new ProtocolException("message was cut off");
        var length = head[0] | head[1] << 8 | head[2] << 16 | head[3] << 24;
        // Checked before anything is allocated.
        if (length <= 0 || length > MaxBytes) throw new ProtocolException("message length is not allowed");
        var body = new byte[length];
        if (await FillAsync(stream, body, cancel).ConfigureAwait(false) < length) throw new ProtocolException("message was cut off");
        string json;
        try { json = Utf8.GetString(body); }
        catch (DecoderFallbackException) { throw new ProtocolException("message is not UTF-8"); }
        return Fields.Parse(json);
    }

    private static async Task<int> FillAsync(Stream stream, byte[] buffer, CancellationToken cancel)
    {
        var done = 0;
        while (done < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer, done, buffer.Length - done, cancel).ConfigureAwait(false);
            if (n == 0) break;
            done += n;
        }
        return done;
    }
}
