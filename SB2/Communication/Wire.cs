using static System.Buffers.Binary.BinaryPrimitives;

namespace SB2;

internal sealed record Frame(byte Type, uint Sequence, uint Stamp, byte[] Body, ushort Argument = 0);
internal sealed record Reply(uint Revision, byte[] Body);

// UART7 is a byte stream. Notification boundaries need not line up with frame boundaries.
internal sealed class Wire
{
    private const int MaxPayload = 280;
    private byte[] _partial = [];
    public int CrcErrors { get; private set; }

    private static ushort Crc(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0xffff;
        foreach (byte value in bytes)
        {
            crc ^= (ushort)(value << 8);
            for (int i = 0; i < 8; ++i)
                crc = (ushort)((crc << 1) ^ ((crc & 0x8000) != 0 ? 0x1021 : 0));
        }
        return crc;
    }

    public static byte[] Encode(byte type, uint sequence, uint stamp, ReadOnlySpan<byte> body, ushort? argument = null)
    {
        if (body.Length > MaxPayload || (argument.HasValue && body.Length != 4))
            throw new ArgumentException("帧载荷长度错误");
        var frame = new byte[body.Length + 16];
        frame[0] = 0xa5;
        frame[1] = 0x5a;
        frame[2] = argument.HasValue ? (byte)2 : (byte)1;
        frame[3] = type;
        WriteUInt16LittleEndian(frame.AsSpan(4), argument ?? (ushort)body.Length);
        WriteUInt32LittleEndian(frame.AsSpan(6), sequence);
        WriteUInt32LittleEndian(frame.AsSpan(10), stamp);
        body.CopyTo(frame.AsSpan(14));
        WriteUInt16LittleEndian(frame.AsSpan(frame.Length - 2), Crc(frame.AsSpan(2, body.Length + 12)));
        return frame;
    }

    public static byte[] Request(byte type, uint sequence, uint stamp, uint nonce, ReadOnlySpan<byte> extra = default)
    {
        if (nonce == 0) throw new InvalidOperationException("会话尚未建立");
        if (type == 24)
        {
            uint run = extra.Length == 4 ? ReadUInt32LittleEndian(extra) : 0;
            if (run is 0 or > ushort.MaxValue) throw new ArgumentException("运行号越界，请重新连接");
            return Encode(type, sequence, stamp, BitConverter.GetBytes(nonce), (ushort)run);
        }
        var body = new byte[4 + extra.Length];
        WriteUInt32LittleEndian(body, nonce);
        extra.CopyTo(body.AsSpan(4));
        return Encode(type, sequence, stamp, body);
    }

    private static bool Valid(ReadOnlySpan<byte> frame) =>
        ReadUInt16LittleEndian(frame[^2..]) == Crc(frame[2..^2]);

    // A missing 20-byte fragment must not hold up an intact status or ACK behind it.
    private static int FindShortFrame(ReadOnlySpan<byte> bytes)
    {
        for (int i = 6; i + 20 <= bytes.Length; ++i)
        {
            var frame = bytes.Slice(i, 20);
            if (frame is [0xa5, 0x5a, 2, 3 or 4, ..] && Valid(frame)) return i;
        }
        return -1;
    }

    public void Feed(ReadOnlySpan<byte> chunk, Action<Frame> emit)
    {
        ReadOnlySpan<byte> bytes = chunk;
        if (_partial.Length != 0)
        {
            byte[] joined = [.. _partial, .. chunk];
            bytes = joined;
        }
        while (bytes.Length >= 2)
        {
            if (bytes[0] != 0xa5 || bytes[1] != 0x5a)
            {
                bytes = bytes[1..];
                continue;
            }
            if (bytes.Length < 6) break;
            byte type = bytes[3];
            bool compact = bytes[2] == 2;
            ushort argument = ReadUInt16LittleEndian(bytes[4..]);
            int size = compact ? 4 : argument;
            if ((!compact && bytes[2] != 1) || size > MaxPayload)
            {
                bytes = bytes[1..];
                continue;
            }
            int length = size + 16;
            if (bytes.Length < length)
            {
                int next = !compact && type is >= 1 and <= 9 ? FindShortFrame(bytes) : -1;
                if (next < 0) break;
                bytes = bytes[next..];
                continue;
            }
            if (!Valid(bytes[..length]))
            {
                ++CrcErrors;
                bytes = bytes[1..];
                continue;
            }
            uint sequence = ReadUInt32LittleEndian(bytes[6..]);
            uint stamp = ReadUInt32LittleEndian(bytes[10..]);
            var data = bytes.Slice(14, size);
            bytes = bytes[length..];

            if (compact && type == 3)
            {
                var reply = new byte[10];
                data.CopyTo(reply);
                WriteUInt16LittleEndian(reply.AsSpan(4), argument);
                emit(new Frame(3, sequence, stamp, reply));
            }
            else if (compact && type == 4)
                emit(new Frame(4, sequence, stamp, data.ToArray(), argument));
            else if (!compact && type == 5 && size == 82)
            {
                var full = new byte[114];
                for (int i = 0; i < 16; ++i)
                {
                    short raw = ReadInt16LittleEndian(data[(i * 2)..]);
                    WriteSingleLittleEndian(full.AsSpan(i * 4), raw / (i % 4 < 2 ? 100f : 1000f));
                }
                data[32..].CopyTo(full.AsSpan(64));
                emit(new Frame(1, sequence, stamp, full));
            }
            else if (!compact && type is not (4 or 5))
                emit(new Frame(type, sequence, stamp, data.ToArray()));
        }
        _partial = bytes.ToArray();
    }
}
