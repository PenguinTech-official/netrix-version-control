using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Netrix.Devices.Tuya;

/// <summary>
/// Tuya LAN framing and crypto. 3.1–3.4 use 55AA frames (CRC32, or HMAC-SHA256 on 3.4);
/// 3.5 uses 6699 frames with AES-GCM. 3.3 encrypts with AES-ECB and the device's local key;
/// 3.4 and 3.5 negotiate a session key first.
/// </summary>
internal static class TuyaProtocol
{
    public const uint Prefix55 = 0x000055AA, Suffix55 = 0x0000AA55, Prefix66 = 0x00006699, Suffix66 = 0x00009966;

    public static class Cmd
    {
        public const uint SessStart = 0x03, SessResp = 0x04, SessFinish = 0x05, Control = 0x07, Status = 0x08, HeartBeat = 0x09,
            DpQuery = 0x0A, ControlNew = 0x0D, DpQueryNew = 0x10, UpdateDps = 0x12, ReqDevInfo = 0x25;
    }

    /// <summary>Commands sent without the "3.x" + 12-byte version header.</summary>
    public static bool NoHeader(uint cmd) => cmd is Cmd.DpQuery or Cmd.DpQueryNew or Cmd.UpdateDps or Cmd.HeartBeat
        or Cmd.SessStart or Cmd.SessResp or Cmd.SessFinish or 0x40;

    /// <summary>Key Tuya devices use to encrypt their UDP broadcasts.</summary>
    public static readonly byte[] UdpKey = MD5.HashData("yGAdlopoPVldABfn"u8);

    public sealed record Message(uint Seq, uint Cmd, int? RetCode, byte[] Payload);

    // ---- 55AA ----------------------------------------------------------------------------

    public static byte[] Pack55(uint seq, uint cmd, ReadOnlySpan<byte> payload, byte[]? hmacKey)
    {
        var trailer = hmacKey is null ? 4 : 32;
        var frame = new byte[16 + payload.Length + trailer + 4];
        var s = frame.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(s, Prefix55);
        BinaryPrimitives.WriteUInt32BigEndian(s[4..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(s[8..], cmd);
        BinaryPrimitives.WriteUInt32BigEndian(s[12..], (uint)(payload.Length + trailer + 4));
        payload.CopyTo(s[16..]);
        var signed = s[..(16 + payload.Length)];
        if (hmacKey is null) BinaryPrimitives.WriteUInt32BigEndian(s[(16 + payload.Length)..], Crc32(signed));
        else HMACSHA256.HashData(hmacKey, signed, s[(16 + payload.Length)..]);
        BinaryPrimitives.WriteUInt32BigEndian(s[^4..], Suffix55);
        return frame;
    }

    /// <summary>Parses a whole 55AA frame from a device and checks its CRC or HMAC.</summary>
    public static Message Unpack55(ReadOnlySpan<byte> f, byte[]? hmacKey)
    {
        if (f.Length < 28 || BinaryPrimitives.ReadUInt32BigEndian(f) != Prefix55) throw new TuyaException("Not a Tuya frame.");
        var seq = BinaryPrimitives.ReadUInt32BigEndian(f[4..]);
        var cmd = BinaryPrimitives.ReadUInt32BigEndian(f[8..]);
        var len = (int)BinaryPrimitives.ReadUInt32BigEndian(f[12..]);
        if (16 + len > f.Length) throw new TuyaException("Truncated Tuya frame.");
        var trailer = hmacKey is null ? 4 : 32;
        var bodyEnd = 16 + len - trailer - 4;
        if (bodyEnd < 16) throw new TuyaException("Truncated Tuya frame.");
        var signed = f[..bodyEnd];
        var mac = f[bodyEnd..(bodyEnd + trailer)];
        var ok = hmacKey is null
            ? BinaryPrimitives.ReadUInt32BigEndian(mac) == Crc32(signed)
            : CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(hmacKey, signed), mac);
        if (!ok) throw new TuyaException(hmacKey is null ? "Tuya frame failed its checksum." : "Wrong local key (the device's reply didn't verify).");
        var body = f[16..bodyEnd];
        int? ret = null;
        if (LooksLikeRetCode(body))
        {
            ret = (int)BinaryPrimitives.ReadUInt32BigEndian(body);
            body = body[4..];
        }
        return new Message(seq, cmd, ret, body.ToArray());
    }

    private static bool LooksLikeRetCode(ReadOnlySpan<byte> b) => b.Length >= 4 && b[0] == 0 && b[1] == 0 && b[2] == 0 && b[3] < 0x10;

    // ---- 6699 (3.5) ----------------------------------------------------------------------

    public static byte[] Pack66(uint seq, uint cmd, ReadOnlySpan<byte> plaintext, byte[] key, byte[]? iv = null)
    {
        var frame = new byte[18 + 12 + plaintext.Length + 16 + 4];
        var s = frame.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(s, Prefix66);
        BinaryPrimitives.WriteUInt32BigEndian(s[6..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(s[10..], cmd);
        BinaryPrimitives.WriteUInt32BigEndian(s[14..], (uint)(12 + plaintext.Length + 16));
        var nonce = s.Slice(18, 12);
        if (iv is null) RandomNumberGenerator.Fill(nonce); else iv.CopyTo(nonce);
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, plaintext, s.Slice(30, plaintext.Length), s.Slice(30 + plaintext.Length, 16), s[4..18]);
        BinaryPrimitives.WriteUInt32BigEndian(s[^4..], Suffix66);
        return frame;
    }

    public static Message Unpack66(ReadOnlySpan<byte> f, byte[] key)
    {
        if (f.Length < 50 || BinaryPrimitives.ReadUInt32BigEndian(f) != Prefix66) throw new TuyaException("Not a Tuya 3.5 frame.");
        var seq = BinaryPrimitives.ReadUInt32BigEndian(f[6..]);
        var cmd = BinaryPrimitives.ReadUInt32BigEndian(f[10..]);
        var len = (int)BinaryPrimitives.ReadUInt32BigEndian(f[14..]);
        if (18 + len > f.Length || len < 28) throw new TuyaException("Truncated Tuya frame.");
        var cipher = f.Slice(30, len - 28);
        var plain = new byte[cipher.Length];
        try
        {
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(f.Slice(18, 12), cipher, f.Slice(30 + cipher.Length, 16), plain, f[4..18]);
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new TuyaException("Wrong local key (the device's reply didn't decrypt).");
        }
        int? ret = null;
        ReadOnlySpan<byte> body = plain;
        if (LooksLikeRetCode(body))
        {
            ret = (int)BinaryPrimitives.ReadUInt32BigEndian(body);
            body = body[4..];
        }
        return new Message(seq, cmd, ret, body.ToArray());
    }

    /// <summary>Length of the whole frame that starts with this header (16 bytes for 55AA, 18 for 6699).</summary>
    public static int FrameLength(ReadOnlySpan<byte> header) =>
        BinaryPrimitives.ReadUInt32BigEndian(header) == Prefix66
            ? 18 + (int)BinaryPrimitives.ReadUInt32BigEndian(header[14..]) + 4
            : 16 + (int)BinaryPrimitives.ReadUInt32BigEndian(header[12..]);

    // ---- Crypto --------------------------------------------------------------------------

    public static byte[] EcbEncrypt(byte[] key, ReadOnlySpan<byte> data, bool pad = true)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptEcb(data, pad ? PaddingMode.PKCS7 : PaddingMode.None);
    }

    public static byte[] EcbDecrypt(byte[] key, ReadOnlySpan<byte> data, bool pad = true)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        try { return aes.DecryptEcb(data, pad ? PaddingMode.PKCS7 : PaddingMode.None); }
        catch (CryptographicException ex) { throw new TuyaException("Wrong local key (couldn't decrypt the device's reply).", ex); }
    }

    /// <summary>Removes a leading "3.x" version header (3 + 12 bytes) if present.</summary>
    public static ReadOnlySpan<byte> StripVersionHeader(ReadOnlySpan<byte> p) =>
        p.Length >= 15 && p[0] == (byte)'3' && p[1] == (byte)'.' && char.IsAsciiDigit((char)p[2]) ? p[15..] : p;

    public static byte[] VersionHeader(string version) => [.. Encoding.ASCII.GetBytes(version), .. new byte[12]];

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}

public sealed class TuyaException(string message, Exception? inner = null) : Exception(message, inner);
