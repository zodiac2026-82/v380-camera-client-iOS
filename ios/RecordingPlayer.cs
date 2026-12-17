using System.Buffers.Binary;
using System.Diagnostics;
using V380Cameras.Http;
using V380Cameras.Media;
using V380Decoder.src;

namespace V380Cameras.App;

public sealed partial class CameraSession
{
    // One SD reader per camera. A tap or seek preempts an outstanding preview.
    private readonly SemaphoreSlim sdReader = new(1, 1);
    private readonly object sdLock = new();
    private CancellationTokenSource? reading;
    private string? readingId;
    private bool readingPreview;

    internal void StopRecording(string? id)
    {
        lock (sdLock)
            if (readingId == id) reading?.Cancel();
    }

    internal async Task PlayRecordingAsync(HttpResponse response, string id, uint segment, uint start,
        int duration, int offset, bool preview)
    {
        var timer = Stopwatch.StartNew();
        CancellationToken stop;
        lock (gate) stop = cts?.Token ?? new CancellationToken(true);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ct = lifetime.Token;
        lock (sdLock)
        {
            if (preview && reading != null && !readingPreview) lifetime.Cancel();
            else
            {
                reading?.Cancel();
                reading = lifetime;
                readingId = id;
                readingPreview = preview;
            }
        }

        bool acquired = false;
        var kind = preview ? "Preview" : "SD playback";
        try
        {
            lifetime.CancelAfter(TimeSpan.FromSeconds(preview ? 10 : 24));
            await sdReader.WaitAsync(ct);
            acquired = true;
            var camera = Connected();
            if (!preview) Diagnostics.Note($"SD playback · {offset} s of {duration} s");
            int position = offset * 1000;
            int sent = 0;
            // Some LAN cameras stop after 400 packets. Reopen at the last second
            // and decode the overlapping GOP without displaying duplicate frames.
            for (int chunk = 0; chunk < 100 && position < duration * 1000; chunk++)
            {
                int before = sent;
                int seek = position / 1000;
                await using var reader = await SdPlaybackSession.OpenAsync(camera.Endpoint, config.Port,
                    (uint)config.DeviceId, camera.Ticket, segment, start + (uint)seek, ct,
                    config.Remote ? camera.DecodeRecording : null);
                if (!preview && chunk == 0) Diagnostics.Note($"SD playback accepted · {timer.ElapsedMilliseconds} ms");

                byte[]? jpeg = null;
                VideoDecoder? decoder = null;
                int videoCount = 0;
                ulong? first = null;
                long origin = 0;
                try
                {
                    await foreach (var frame in reader.ReadFramesAsync(ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!frame.IsVideo) continue;
                        videoCount++;
                        if (decoder == null)
                        {
                            // Frame types differ across firmware. Use the actual
                            // parameter sets rather than a single keyframe number.
                            bool hevc = NalUnits.TrySplitParameterSets(frame.Data, true, out _, out _, out _);
                            if (!hevc && !NalUnits.TrySplitParameterSets(frame.Data, false, out _, out _, out _))
                                continue;
                            if (!preview) Diagnostics.Note($"SD parameters · {(hevc ? "H265" : "H264")} · frame {videoCount}");
                            decoder = new VideoDecoder(frame.Width, frame.Height, hevc, 8, preview ? 55 : 76,
                                bytes => jpeg = bytes)
                            {
                                Trace = new ConnectionTrace(),
                                MaxPixelSize = preview ? 320 : 1280
                            };
                        }

                        first ??= frame.TimestampMs;
                        long absolute = (long)frame.TimestampMs - start * 1000L;
                        long relative = (long)frame.TimestampMs - (long)first.Value;
                        long ms = absolute >= -30000 && absolute <= duration * 1000L + 30000
                            ? absolute : seek * 1000L + relative;
                        if (ms >= duration * 1000L && sent > 0) break;
                        if (ms > duration * 1000L || ms < -30000) continue;
                        if (sent != before)
                        {
                            long wait = origin + ms - timer.ElapsedMilliseconds;
                            if (wait > 1000 || wait < -1000) origin = timer.ElapsedMilliseconds - ms;
                            else if (wait > 0) await Task.Delay((int)wait, ct);
                        }
                        jpeg = null;
                        try { decoder.Push(frame.Data, frame.IsKey || frame.TimestampMs == first.Value); }
                        catch (InvalidOperationException) when (decoder.LastIssue != null)
                        {
                            // A damaged sample need not invalidate the next keyframe.
                            if (sent == 0 && videoCount > 60) throw;
                            continue;
                        }
                        if (jpeg == null || ms < position - (sent == 0 ? 1000 : 0) || (sent > 0 && ms <= position))
                            continue;
                        position = Math.Max(position, (int)ms);
                        if (preview)
                        {
                            await response.SendBytesAsync(jpeg, "image/jpeg");
                            return;
                        }
                        if (sent == 0)
                        {
                            lifetime.CancelAfter(TimeSpan.FromSeconds(duration - offset + 90));
                            Diagnostics.Note($"SD first picture · {timer.ElapsedMilliseconds} ms");
                            await response.StartStreamAsync(200, "application/octet-stream");
                        }
                        if (sent == before) origin = timer.ElapsedMilliseconds - position;
                        // Loopback stream: uint32 LE JPEG byte count, uint32 LE
                        // elapsed milliseconds, then the JPEG. Zero count ends it.
                        var header = new byte[8];
                        BinaryPrimitives.WriteInt32LittleEndian(header, jpeg.Length);
                        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), position);
                        await response.Output.WriteAsync(header, ct);
                        await response.Output.WriteAsync(jpeg, ct);
                        sent++;
                    }
                    if (sent == before)
                        throw new InvalidDataException(decoder?.LastIssue ??
                            $"No decoded picture ({reader.MediaPackets} packets, {videoCount} video frames, {reader.InvalidVideoFrames} invalid).");
                }
                finally { decoder?.Dispose(); }
                if (position >= duration * 1000 - 1500 || config.Remote || reader.MediaPackets < 400) break;
            }
            ct.ThrowIfCancellationRequested();
            Diagnostics.Note($"SD playback ended · {sent} pictures · {position / 1000} s");
            await response.Output.WriteAsync(new byte[8], ct);
        }
        catch (Exception ex)
        {
            var reason = ex switch
            {
                OperationCanceledException => "Playback stopped or timed out.",
                EndOfStreamException => "The camera closed the recording request.",
                InvalidDataException => ex.Message,
                _ => ConnectionTrace.Describe(ex)
            };
            if (!preview || ex is not OperationCanceledException) Diagnostics.Note($"{kind} · {reason}");
            if (!response.Started) await response.SendErrorAsync(503, reason);
        }
        finally
        {
            if (acquired) sdReader.Release();
            lock (sdLock)
            {
                if (reading == lifetime) { reading = null; readingId = null; }
            }
        }
    }
}
