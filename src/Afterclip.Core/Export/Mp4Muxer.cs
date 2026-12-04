using System.Buffers.Binary;
using System.Text;

namespace Afterclip.Core.Export;

// Writes an ISO BMFF file with one contiguous chunk per track. H.264 samples must
// contain length-prefixed NAL units in presentation order, without frame reordering.
public static class Mp4Muxer
{
    private const uint MovieScale = 10_000_000;

    public static void Write(Stream file, ReplaySnapshot replay, StreamFormat format, CancellationToken cancellationToken = default)
    {
        var video = new Track(1, replay.Video, MovieScale);
        var audio = new Track(2, replay.Audio, checked((uint)format.SampleRate));
        long origin = video.Samples[0].Timestamp;

        var writer = new BoxWriter(file);
        writer.Box("ftyp", () =>
        {
            writer.FourCc("isom");
            writer.U32(512);
            writer.FourCc("isom");
            writer.FourCc("iso2");
            writer.FourCc("avc1");
            writer.FourCc("mp41");
        });
        writer.Box("mdat", () =>
        {
            foreach (var track in new[] { video, audio })
            {
                track.ChunkOffset = checked((ulong)file.Position);
                foreach (var sample in track.Samples)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    file.Write(sample.Data.Span);
                }
            }
        });
        writer.Box("moov", () =>
        {
            writer.FullBox("mvhd", 1, 0, () =>
            {
                writer.Zeros(16);
                writer.U32(MovieScale);
                writer.U64(checked((ulong)(video.Samples[^1].End - origin)));
                writer.U32(0x10000);
                writer.U16(0x100);
                writer.Zeros(10);
                writer.Matrix();
                writer.Zeros(24);
                writer.U32(3);
            });
            WriteTrack(writer, video, format, origin);
            if (audio.Samples.Count > 0)
                WriteTrack(writer, audio, format, origin);
        });
    }

    private static void WriteTrack(BoxWriter writer, Track track, StreamFormat format, long origin)
    {
        bool video = track.Id == 1;
        uint width = video ? checked((uint)format.Width) : 0;
        uint height = video ? checked((uint)format.Height) : 0;
        ulong offset = checked((ulong)(track.Samples[0].Timestamp - origin));
        ulong duration = checked((ulong)(track.Samples[^1].End - track.Samples[0].Timestamp));

        writer.Box("trak", () =>
        {
            writer.FullBox("tkhd", 1, 7, () =>
            {
                writer.Zeros(16);
                writer.U32(track.Id);
                writer.U32(0);
                writer.U64(duration + offset);
                writer.Zeros(12);
                writer.U16(video ? (ushort)0 : (ushort)0x100);
                writer.U16(0);
                writer.Matrix();
                writer.U32(width << 16);
                writer.U32(height << 16);
            });
            if (offset != 0)
            {
                writer.Box("edts", () => writer.FullBox("elst", 1, 0, () =>
                {
                    writer.U32(2);
                    writer.U64(offset);
                    writer.U64(ulong.MaxValue);
                    writer.U32(0x10000);
                    writer.U64(duration);
                    writer.U64(0);
                    writer.U32(0x10000);
                }));
            }

            writer.Box("mdia", () =>
            {
                writer.FullBox("mdhd", 1, 0, () =>
                {
                    writer.Zeros(16);
                    writer.U32(track.Scale);
                    writer.U64(track.ScaleTicks((long)duration));
                    writer.U16(0x55c4); // und
                    writer.U16(0);
                });
                writer.FullBox("hdlr", 0, 0, () =>
                {
                    writer.U32(0);
                    writer.FourCc(video ? "vide" : "soun");
                    writer.Zeros(13);
                });
                writer.Box("minf", () =>
                {
                    writer.FullBox(video ? "vmhd" : "smhd", 0, video ? 1u : 0u,
                        () => writer.Zeros(video ? 8 : 4));
                    writer.Box("dinf", () => writer.FullBox("dref", 0, 0, () =>
                    {
                        writer.U32(1);
                        writer.FullBox("url ", 0, 1, () => { });
                    }));
                    WriteSampleTable(writer, track, format);
                });
            });
        });
    }

    private static void WriteSampleTable(BoxWriter writer, Track track, StreamFormat format)
    {
        bool video = track.Id == 1;
        var samples = track.Samples;
        writer.Box("stbl", () =>
        {
            writer.FullBox("stsd", 0, 0, () =>
            {
                writer.U32(1);
                writer.Box(video ? "avc1" : "mp4a", () =>
                {
                    writer.Zeros(6);
                    writer.U16(1);
                    if (video)
                    {
                        writer.Zeros(16);
                        writer.U16(checked((ushort)format.Width));
                        writer.U16(checked((ushort)format.Height));
                        writer.U32(0x480000);
                        writer.U32(0x480000);
                        writer.U32(0);
                        writer.U16(1);
                        writer.Zeros(32);
                        writer.U16(24);
                        writer.U16(ushort.MaxValue);
                        writer.Box("avcC", () => writer.Bytes(format.AvcConfiguration.Span));
                    }
                    else
                    {
                        writer.Zeros(8);
                        writer.U16(checked((ushort)format.Channels));
                        writer.U16(16);
                        writer.U32(0);
                        writer.U32(checked((ushort)format.SampleRate) * 65536u);
                        WriteAacDescriptor(writer, format.AacConfiguration.Span);
                    }
                });
            });
            var runs = new List<(uint Count, uint Delta)>();
            long start = samples[0].Timestamp;
            for (int index = 0; index < samples.Count; index++)
            {
                long next = index + 1 < samples.Count ? samples[index + 1].Timestamp : samples[index].End;
                uint delta = checked((uint)(track.ScaleTicks(next - start) - track.ScaleTicks(samples[index].Timestamp - start)));
                if (runs.Count > 0 && runs[^1].Delta == delta)
                    runs[^1] = (runs[^1].Count + 1, delta);
                else
                    runs.Add((1, delta));
            }
            writer.FullBox("stts", 0, 0, () =>
            {
                writer.U32((uint)runs.Count);
                foreach (var (count, delta) in runs)
                {
                    writer.U32(count);
                    writer.U32(delta);
                }
            });
            if (video)
            {
                writer.FullBox("stss", 0, 0, () =>
                {
                    writer.U32((uint)samples.Count(sample => sample.KeyFrame));
                    for (int index = 0; index < samples.Count; index++)
                        if (samples[index].KeyFrame)
                            writer.U32((uint)index + 1);
                });
            }
            writer.FullBox("stsc", 0, 0, () =>
            {
                writer.U32(1);
                writer.U32(1);
                writer.U32((uint)samples.Count);
                writer.U32(1);
            });
            writer.FullBox("stsz", 0, 0, () =>
            {
                writer.U32(0);
                writer.U32((uint)samples.Count);
                foreach (var sample in samples)
                    writer.U32((uint)sample.Data.Length);
            });
            writer.FullBox("co64", 0, 0, () =>
            {
                writer.U32(1);
                writer.U64(track.ChunkOffset);
            });
        });
    }

    private static void WriteAacDescriptor(BoxWriter writer, ReadOnlySpan<byte> configuration)
    {
        if (configuration.Length is < 2 or > 64)
            throw new InvalidDataException("Expected an AAC AudioSpecificConfig.");

        byte[] data = configuration.ToArray();
        writer.FullBox("esds", 0, 0, () =>
        {
            writer.Bytes([3, (byte)(23 + data.Length), 0, 2, 0, 4, (byte)(15 + data.Length), 0x40, 0x15]);
            writer.Zeros(11);
            writer.Bytes([5, (byte)data.Length]);
            writer.Bytes(data);
            writer.Bytes([6, 1, 2]);
        });
    }

    private sealed record Track(uint Id, IReadOnlyList<EncodedSample> Samples, uint Scale)
    {
        public ulong ChunkOffset { get; set; }
        public ulong ScaleTicks(long ticks) => checked((ulong)Math.Round(ticks * (double)Scale / MovieScale));
    }

    private sealed class BoxWriter(Stream stream)
    {
        public void Box(string type, Action body)
        {
            long start = stream.Position;
            U32(0);
            FourCc(type);
            body();
            long end = stream.Position;
            stream.Position = start;
            U32(checked((uint)(end - start)));
            stream.Position = end;
        }

        public void FullBox(string type, uint version, uint flags, Action body) =>
            Box(type, () =>
            {
                U32(version << 24 | flags);
                body();
            });

        public void FourCc(string type)
        {
            Span<byte> bytes = stackalloc byte[4];
            Encoding.ASCII.GetBytes(type, bytes);
            Bytes(bytes);
        }

        public void U16(ushort value)
        {
            Span<byte> bytes = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
            Bytes(bytes);
        }

        public void U32(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            Bytes(bytes);
        }

        public void U64(ulong value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
            Bytes(bytes);
        }

        public void Zeros(int count)
        {
            Span<byte> bytes = stackalloc byte[count];
            bytes.Clear();
            Bytes(bytes);
        }

        public void Matrix()
        {
            U32(0x10000);
            Zeros(12);
            U32(0x10000);
            Zeros(12);
            U32(0x40000000);
        }

        public void Bytes(ReadOnlySpan<byte> bytes) => stream.Write(bytes);
    }
}
