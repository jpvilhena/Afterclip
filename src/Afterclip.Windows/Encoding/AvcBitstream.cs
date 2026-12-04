using System.Buffers.Binary;
using Afterclip.Core;

namespace Afterclip.Windows.Encoding;

internal sealed class AvcBitstream
{
    private byte[]? sps;
    private byte[]? pps;
    private byte[] conversion = new byte[4096];

    public ReadOnlyMemory<byte> Configuration { get; private set; }

    public EncodedSample? Convert(ReadOnlySpan<byte> annexB, long timestamp, long duration)
    {
        int end = FindStart(annexB, 0, out int prefix);
        int output = 0;
        bool idr = false;
        bool picture = false;
        while (prefix != 0)
        {
            int start = end + prefix;
            end = FindStart(annexB, start, out prefix);
            var nal = annexB[start..end];
            if (nal.IsEmpty)
                continue;

            int kind = nal[0] & 31;
            switch (kind)
            {
                case 7:
                    if (sps == null || !nal.SequenceEqual(sps))
                    {
                        sps = nal.ToArray();
                        UpdateConfiguration();
                    }
                    continue;
                case 8:
                    if (pps == null || !nal.SequenceEqual(pps))
                    {
                        pps = nal.ToArray();
                        UpdateConfiguration();
                    }
                    continue;
                case 9:
                    continue;
            }

            idr |= kind == 5;
            picture |= kind is 1 or 5;
            int length = checked(output + 4 + nal.Length);
            if (conversion.Length < length)
                Array.Resize(ref conversion, Math.Max(length, conversion.Length * 2));
            BinaryPrimitives.WriteInt32BigEndian(conversion.AsSpan(output, 4), nal.Length);
            nal.CopyTo(conversion.AsSpan(output + 4));
            output = length;
        }
        return picture && !Configuration.IsEmpty
            ? new EncodedSample(timestamp, duration, idr, conversion.AsSpan(0, output))
            : null;
    }

    private void UpdateConfiguration()
    {
        if (sps is not { Length: >= 4 } || pps == null)
            return;

        byte[] config = new byte[11 + sps.Length + pps.Length];
        config[0] = 1;
        sps.AsSpan(1, 3).CopyTo(config.AsSpan(1, 3));
        config[4] = 0xff;
        config[5] = 0xe1;
        BinaryPrimitives.WriteUInt16BigEndian(config.AsSpan(6), checked((ushort)sps.Length));
        sps.CopyTo(config.AsSpan(8));
        int offset = 8 + sps.Length;
        config[offset] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(config.AsSpan(offset + 1), checked((ushort)pps.Length));
        pps.CopyTo(config.AsSpan(offset + 3));
        Configuration = config;
    }

    private static int FindStart(ReadOnlySpan<byte> input, int from, out int length)
    {
        int index = input[from..].IndexOf("\0\0\u0001"u8);
        if (index < 0)
        {
            length = 0;
            return input.Length;
        }
        index += from;
        if (index > from && input[index - 1] == 0)
        {
            length = 4;
            return index - 1;
        }
        length = 3;
        return index;
    }
}
