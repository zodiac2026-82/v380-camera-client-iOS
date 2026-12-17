#nullable disable

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace V380Decoder.src;

/// <summary>
/// One media frame from the camera's TFV2 SD-card playback stream.
/// Type 50 is a video key frame, 51 a video delta frame, 22 an IMA-ADPCM
/// audio block. TimestampMs is the camera's millisecond wall clock and is
/// shared by the video and audio streams.
/// </summary>
public sealed record SdPlaybackFrame(ushort Type, ushort Width, ushort Height, ulong TimestampMs, byte[] Data)
{
    public const ushort VideoKeyFrame = 50;
    public const ushort VideoDeltaFrame = 51;
    public const ushort AudioPcm = 21;
    public const ushort AudioAdpcm = 22;
    public const ushort AudioAlaw = 26;

    public bool IsKey => Type is 0 or 40 or 50 or 52;
    public bool IsVideo => IsKey || Type is 1 or 41 or 51 or 53;
    public bool IsAudio => Type is AudioPcm or AudioAdpcm or 24 or 25 or AudioAlaw;
}

/// <summary>
/// TFV2 (protocolType 0) SD-card playback. Reverse engineered from
/// libhsMediaLibrary.so: HSReplayDataTFV2Transmitter.
///
/// Sequence: login once (command 1167) to obtain the login handle, then for
/// each playback open a *new* TCP connection, send 363 (64 bytes), read the
/// 64-byte 463 reply, send 364 (32 bytes) and read 8-byte framed media
/// packets. The login socket may be closed while a playback is running; only
/// the numeric handle is needed.
/// </summary>
public sealed class SdPlaybackSession : IAsyncDisposable
{
    private readonly TcpClient client;
    private readonly uint relaySegment;
    private readonly Func<byte[], byte[]> decode;
    private readonly NetworkStream stream;

    public ushort Width { get; }
    public ushort Height { get; }

    /// <summary>
    /// Number of 0x7f media packets received so far. This firmware serves at
    /// most 400 per playback session, after which it simply stops sending, so
    /// callers use this to finish a chunk without waiting for an idle timeout.
    /// </summary>
    public int MediaPackets { get; private set; }
    public int InvalidVideoFrames { get; private set; }

    internal SdPlaybackSession(TcpClient client, NetworkStream stream, ushort width, ushort height, uint relaySegment, Func<byte[], byte[]> decode)
    {
        this.relaySegment = relaySegment;
        this.decode = decode;
        this.client = client;
        this.stream = stream;
        Width = width;
        Height = height;
    }

    public static async Task<SdPlaybackSession> OpenAsync(
        string host, int port, uint deviceId, uint ticket,
        uint segmentId, uint startRaw, CancellationToken cancellationToken = default, Func<byte[], byte[]> relayDecoder = null)
    {
        if (ticket == 0) throw new InvalidOperationException("Camera is not authenticated");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;

        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, ct);
            var stream = client.GetStream();

            bool relay = relayDecoder != null;
            var request = relay ? RelayMedia.Request(363, deviceId, port, ticket) : new byte[64];
            if (!relay)
            {
                Put32(request, 0, 363);
                Put32(request, 4, deviceId);
                Put32(request, 8, ticket);
            }
            Put32(request, relay ? 70 : 12, segmentId);
            ClockFields(request, relay ? 74 : 16, startRaw);
            if (relay) request[81] = 1;

            await stream.WriteAsync(request, ct);

            var reply = new byte[64];
            for (int i = 0; i < 20; i++)
            {
                await stream.ReadExactlyAsync(reply, ct);
                if (Get32(reply, 0) != 2000) break;
            }
            uint command = Get32(reply, 0);
            int result = Get32Signed(reply, 4);
            if (command != 463)
                throw new InvalidDataException($"Unsupported playback response {command}");
            if (result != 1000)
                throw new InvalidDataException($"Playback rejected ({result})");

            ushort width = Get16(reply, relay ? 16 : 14);
            ushort height = Get16(reply, relay ? 14 : 16);

            var play = new byte[32];
            Put32(play, 0, 364);
            // This 2016 firmware only starts streaming when the play-mode byte
            // is 2. The Android SDK writes 1, which the camera answers by
            // closing the connection. Verified against the hardware.
            play[4] = relay ? (byte)1 : (byte)2;
            Put16(play, 6, 200);
            Put32(play, 12, segmentId);
            ClockFields(play, 16, startRaw);

            await stream.WriteAsync(play, ct);
            LogUtils.debug($"[PLAYBACK] stream opened segment={segmentId} at={SdCardProtocol.WallTime(startRaw)} {width}x{height}");
            return new SdPlaybackSession(client, stream, width, height, relay ? segmentId : 0, relayDecoder);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads media frames until the camera closes the connection or the
    /// cancellation token fires. An idle period longer than
    /// <paramref name="idleTimeout"/> aborts the read with an IOException; the
    /// export loop treats that as the end of a 400-packet chunk.
    /// </summary>
    public async IAsyncEnumerable<SdPlaybackFrame> ReadFramesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        TimeSpan? idleTimeout = null)
    {
        bool relay = relaySegment != 0;
        bool finished = false;
        var packets = new ByteQueue();
        var frames = new ByteQueue();
        var read = new byte[64 * 1024];
        var idleLimit = idleTimeout ?? TimeSpan.FromSeconds(15);

        while (!finished && !cancellationToken.IsCancellationRequested)
        {
            int n;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                idle.CancelAfter(idleLimit);
                try
                {
                    n = await stream.ReadAsync(read, idle.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException("Playback stream stalled");
                }
                catch (IOException)
                {
                    yield break;
                }
                catch (ObjectDisposedException)
                {
                    yield break;
                }
            }

            if (n <= 0) yield break;
            packets.Append(read.AsSpan(0, n));

            while (true)
            {
                var span = packets.Span;
                if (span.Length < 8) break;
                byte type = span[0];
                uint length = relay ? BinaryPrimitives.ReadUInt16LittleEndian(span[4..]) : BinaryPrimitives.ReadUInt32LittleEndian(span[4..]);
                if (length > 4 * 1024 * 1024)
                    throw new InvalidDataException($"Unexpected playback packet length {length}");
                if (span.Length < 8L + length) break;

                if (type == 0x7f)
                {
                    MediaPackets++;
                    frames.Append(span.Slice(8, (int)length));
                }
                else if (relay && type == 0x6f)
                {
                    var ack = new byte[32];
                    Put32(ack, 0, 364);
                    ack[4] = 2;
                    ack[5] = span[1];
                    Put16(ack, 6, 200);
                    Put32(ack, 8, (uint)MediaPackets);
                    Put32(ack, 12, relaySegment);
                    Put16(ack, 23, (ushort)(MediaPackets + 199));
                    await stream.WriteAsync(ack, cancellationToken);
                }
                else if (relay && type == 0xef)
                {
                    finished = true;
                    break;
                }
                else if (type != 0x6f)
                    LogUtils.debug($"[PLAYBACK] packet type 0x{type:x2} length {length}");

                packets.Consume(8 + (int)length);
            }

            while (true)
            {
                var span = frames.Span;
                if (span.Length < 22) break;
                ushort type = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(4, 2));
                ulong timestamp = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(10, 8));
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(18, 4));
                if (length > 16 * 1024 * 1024)
                    throw new InvalidDataException($"Unexpected playback frame length {length}");
                if (span.Length < 22L + length) break;

                var data = span.Slice(22, (int)length).ToArray();
                ushort width = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(6, 2));
                ushort height = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(8, 2));
                frames.Consume(22 + (int)length);
                var frame = new SdPlaybackFrame(type, width, height, timestamp, data);
                if (frame.IsVideo && decode != null)
                {
                    var video = decode(data);
                    if (video.Length == 0) { InvalidVideoFrames++; continue; }
                    frame = frame with { Data = video };
                }
                yield return frame;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        try { stream?.Dispose(); } catch { }
        try { client?.Dispose(); } catch { }
        return ValueTask.CompletedTask;
    }

    static void ClockFields(byte[] b, int offset, uint raw)
    {
        var t = DateTime.UnixEpoch.AddSeconds(raw);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(offset), (ushort)t.Year);
        b[offset + 2] = (byte)t.Month;
        b[offset + 3] = (byte)t.Day;
        b[offset + 4] = (byte)t.Hour;
        b[offset + 5] = (byte)t.Minute;
        b[offset + 6] = (byte)t.Second;
    }

    static void Put32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    static void Put16(byte[] b, int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), v);
    static uint Get32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    static int Get32Signed(byte[] b, int o) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o));
    static ushort Get16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o));
}

/// <summary>
/// IMA ADPCM (4-bit, WAV block layout) used by the camera's audio frames.
/// Each 256-byte block carries a 4-byte header (16-bit predictor, 8-bit step
/// index, 1 reserved byte) followed by 504 nibbles, and decodes to 505
/// samples at 8 kHz mono. Verified sample-for-sample against ffmpeg.
/// </summary>
public static class ImaAdpcm
{
    public const int SampleRate = 8000;
    public const int BlockBytes = 256;
    public const int BlockSamples = 505;

    private static readonly int[] StepTable =
    {
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31,
        34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
        157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544,
        598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707,
        1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871,
        5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635,
        13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    };

    private static readonly int[] IndexTable =
    {
        -1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8
    };

    public static bool HasHeader(ReadOnlySpan<byte> block) =>
        block.Length >= 4 && block[2] <= 88 && block[3] == 0;

    public static byte[] DecodeBlock(ReadOnlySpan<byte> block)
    {
        if (!HasHeader(block)) return Array.Empty<byte>();
        var decoder = new Decoder();
        var samples = new byte[2 + 4 * (block.Length - 4)];
        decoder.Decode(block, samples, true);
        return samples;
    }

    // Older SD streams carry state between packets (high nibble first).
    // WAV blocks restart from the predictor in each header (low nibble first).
    public sealed class Decoder
    {
        private int predictor, index;

        public byte[] DecodePacket(byte[] data, bool blocks)
        {
            if (!blocks)
            {
                var samples = new byte[data.Length * 4];
                Decode(data, samples, false);
                return samples;
            }
            int count = (data.Length + BlockBytes - 1) / BlockBytes;
            if (data.Length % BlockBytes is > 0 and < 4) return Array.Empty<byte>();
            // One predictor plus two samples per byte after each header.
            int samplesPerPacket = count + (data.Length - count * 4) * 2;
            var pcm = new byte[2 * samplesPerPacket];
            for (int i = 0; i < count; i++)
            {
                var block = data.AsSpan(i * BlockBytes, Math.Min(BlockBytes, data.Length - i * BlockBytes));
                if (!HasHeader(block)) return Array.Empty<byte>();
                Decode(block, pcm.AsSpan(i * BlockSamples * 2), true);
            }
            return pcm;
        }

        internal void Decode(ReadOnlySpan<byte> data, Span<byte> pcm, bool block)
        {
            if (block)
            {
                predictor = BinaryPrimitives.ReadInt16LittleEndian(data);
                index = data[2];
                data[..2].CopyTo(pcm);
                data = data[4..];
                pcm = pcm[2..];
            }
            foreach (byte value in data)
            {
                BinaryPrimitives.WriteInt16LittleEndian(pcm, Sample(block ? value & 15 : value >> 4));
                BinaryPrimitives.WriteInt16LittleEndian(pcm[2..], Sample(block ? value >> 4 : value & 15));
                pcm = pcm[4..];
            }
        }

        private short Sample(int nibble)
        {
            int step = StepTable[index];
            int diff = step >> 3;
            if ((nibble & 1) != 0) diff += step >> 2;
            if ((nibble & 2) != 0) diff += step >> 1;
            if ((nibble & 4) != 0) diff += step;
            predictor = Math.Clamp(predictor + ((nibble & 8) != 0 ? -diff : diff), short.MinValue, short.MaxValue);
            index = Math.Clamp(index + IndexTable[nibble], 0, 88);
            return (short)predictor;
        }
    }
}

/// <summary>Growable byte buffer with cheap FIFO consumption and periodic compaction.</summary>
internal sealed class ByteQueue
{
    private byte[] data = new byte[8192];
    private int start;
    private int end;

    public int Length => end - start;

    public ReadOnlySpan<byte> Span => data.AsSpan(start, end - start);

    public void Append(ReadOnlySpan<byte> source)
    {
        EnsureWritable(source.Length);
        source.CopyTo(data.AsSpan(end));
        end += source.Length;
    }

    public void Consume(int count)
    {
        start += count;
        if (start >= end)
        {
            start = 0;
            end = 0;
        }
        else if (start > 64 * 1024 && start > data.Length / 2)
        {
            Buffer.BlockCopy(data, start, data, 0, end - start);
            end -= start;
            start = 0;
        }
    }

    private void EnsureWritable(int needed)
    {
        if (data.Length - end >= needed) return;

        int live = end - start;
        if (start > 0 && live + needed <= data.Length)
        {
            Buffer.BlockCopy(data, start, data, 0, live);
            start = 0;
            end = live;
            return;
        }

        int required = live + needed;
        int size = data.Length;
        while (size < required) size *= 2;
        var grown = new byte[size];
        Buffer.BlockCopy(data, start, grown, 0, live);
        data = grown;
        start = 0;
        end = live;
    }
}

