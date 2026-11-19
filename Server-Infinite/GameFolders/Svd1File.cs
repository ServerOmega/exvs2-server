using System.Security.Cryptography;

namespace ServerInfinite.GameFolders;

/// <summary>
/// [exvs2-lobbies 2026-11-19] The game's "svd1" save container (29\testmode_pcb.json): magic "svd1", u32 version,
/// u64 body length (little-endian), SHA-1 of the 16 header bytes + body, the body, then trailing bytes that are not
/// hashed and are kept as they are. Only version 1 is rewritten, and only when the stored hash is right.
/// </summary>
public sealed class Svd1File
{
    public const int HeaderLength = 16, HashLength = 20, PrefixLength = HeaderLength + HashLength;
    public int Version { get; private init; }
    public byte[] Body { get; private init; } = Array.Empty<byte>();
    public byte[] Trailing { get; private init; } = Array.Empty<byte>();
    public bool HashOk { get; private init; }

    public static Svd1File? TryParse(byte[] data, out string? error)
    {
        error = null;
        if (data.Length < PrefixLength || data[0] != (byte)'s' || data[1] != (byte)'v' || data[2] != (byte)'d' || data[3] != (byte)'1')
        {
            error = "not an svd1 file";
            return null;
        }
        var version = BitConverter.ToInt32(data, 4);
        var length = BitConverter.ToUInt64(data, 8);
        if (length > (ulong)(data.Length - PrefixLength)) { error = "svd1 length is past the end of the file"; return null; }
        var len = (int)length;
        var body = data.AsSpan(PrefixLength, len).ToArray();
        var hash = Hash(data.AsSpan(0, HeaderLength), body);
        return new Svd1File
        {
            Version = version,
            Body = body,
            Trailing = data.AsSpan(PrefixLength + len).ToArray(),
            HashOk = hash.AsSpan().SequenceEqual(data.AsSpan(HeaderLength, HashLength)),
        };
    }

    public static byte[] Pack(int version, byte[] body, byte[] trailing)
    {
        if (version != 1) throw new InvalidOperationException("only svd1 version 1 is written");
        var header = new byte[HeaderLength];
        "svd1"u8.CopyTo(header);
        BitConverter.TryWriteBytes(header.AsSpan(4), version);
        BitConverter.TryWriteBytes(header.AsSpan(8), (ulong)body.Length);
        var r = new byte[PrefixLength + body.Length + trailing.Length];
        header.CopyTo(r, 0);
        Hash(header, body).CopyTo(r, HeaderLength);
        body.CopyTo(r, PrefixLength);
        trailing.CopyTo(r, PrefixLength + body.Length);
        return r;
    }

    private static byte[] Hash(ReadOnlySpan<byte> header, ReadOnlySpan<byte> body)
    {
        var buf = new byte[header.Length + body.Length];
        header.CopyTo(buf);
        body.CopyTo(buf.AsSpan(header.Length));
        return SHA1.HashData(buf);
    }
}
