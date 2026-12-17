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
        int duration, int offset, bool preview, bool save = false)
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

        // Loopback: LE byte count (top bit marks PCM), elapsed ms, payload.
        // A zero header ends the stream.
        async Task SendPacketAsync(byte[] payload, int ms, bool audio)
        {
            var header = new byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length | (audio ? int.MinValue : 0));
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), ms);
            await response.Output.WriteAsync(header, ct);
            await response.Output.WriteAsync(payload, ct);
        }

        bool acquired = false;
        ClipWriter? writer = null;
        string? temp = save ? Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp4") : null;
        long firstSavedMs = 0;
        int progress = -1;
        var kind = save ? "SD download" : preview ? "Preview" : "SD playback";
        try
        {
            lifetime.CancelAfter(TimeSpan.FromSeconds(save ? duration * 3 + 60 : preview ? 10 : 24));
            await sdReader.WaitAsync(ct);
            acquired = true;
            var camera = Connected();
            if (save) await response.StartStreamAsync(200, "text/plain; charset=utf-8");
            if (!preview) Diagnostics.Note($"{kind} · {offset} s of {duration} s");
            int position = offset * 1000;
            int sent = 0;
            var audioTypes = new HashSet<ushort>();
            int audioPackets = 0;
            int peak = 0;
            int retries = 0;
            // Some LAN cameras stop after 400 packets. Reopen at the last second
            // and decode the overlapping GOP without displaying duplicate frames.
            for (int chunk = 0; chunk < 100 && position < duration * 1000; chunk++)
            {
                int before = sent;
                int previousPosition = position;
                int seek = position / 1000;
                await using var reader = await SdPlaybackSession.OpenAsync(camera.Endpoint, config.Port,
                    (uint)config.DeviceId, camera.Ticket, segment, start + (uint)seek, ct,
                    config.Remote ? camera.DecodeRecording : null);
                if (!preview && chunk == 0) Diagnostics.Note($"SD playback accepted · {timer.ElapsedMilliseconds} ms");

                byte[]? jpeg = null;
                VideoDecoder? decoder = null;
                int videoCount = 0;
                var audioDecoder = new ImaAdpcm.Decoder();
                ulong? first = null;
                long origin = 0;
                try
                {
                    await foreach (var frame in reader.ReadFramesAsync(ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!preview && frame.IsAudio)
                        {
                            bool newType = audioTypes.Add(frame.Type);
                            byte[] pcm;
                            try { pcm = camera.DecodeRecordingAudio(frame, audioDecoder); }
                            catch (System.Security.Cryptography.CryptographicException) { pcm = []; }
                            if (newType)
                                Diagnostics.Note($"SD audio type {frame.Type} · {frame.Data.Length} bytes" +
                                    (pcm.Length == 0 ? " · unsupported or invalid" : ""));
                            // Decode pre-roll for ADPCM state, but only play after a new picture.
                            if (pcm.Length == 0 || sent == before) continue;
                            long audioMs = (long)frame.TimestampMs - start * 1000L;
                            if (audioMs < -30000 || audioMs > duration * 1000L + 30000)
                                audioMs = seek * 1000L + (long)frame.TimestampMs - (long)first!.Value;
                            if (audioMs < position - 1000 || audioMs > position + 1000) audioMs = position;
                            if (save) await writer!.AppendAudioAsync(pcm, audioMs - firstSavedMs, ct);
                            else await SendPacketAsync(pcm, (int)Math.Max(0, audioMs), true);
                            if (++audioPackets <= 16)
                            {
                                for (int i = 0; i < pcm.Length; i += 2)
                                    peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i))));
                                if (audioPackets == 1)
                                    Diagnostics.Note($"SD audio · {(frame.Type == SdPlaybackFrame.AudioAlaw ? "G.711 A-law → " : "")}PCM 8 kHz · {(save ? "MP4" : "player")} · firmware {camera.DeviceVersion}");
                                if (audioPackets == 16) Diagnostics.Note($"SD audio · first 16 packets peak {peak}/32768");
                            }
                            continue;
                        }
                        if (!frame.IsVideo) continue;
                        videoCount++;
                        if (first == null)
                        {
                            // Frame types differ across firmware. Use the actual
                            // parameter sets rather than a single keyframe number.
                            bool hevc = NalUnits.TrySplitParameterSets(frame.Data, true, out _, out _, out _);
                            if (!hevc && !NalUnits.TrySplitParameterSets(frame.Data, false, out _, out _, out _))
                                continue;
                            if (!preview) Diagnostics.Note($"SD parameters · {(hevc ? "H265" : "H264")} · frame {videoCount}");
                            if (save)
                                writer ??= new ClipWriter(temp!, frame.Data, hevc, withAudio: true);
                            else decoder = new VideoDecoder(frame.Width, frame.Height, hevc, 8, preview ? 55 : 76,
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
                        if (save)
                        {
                            if (sent > 0 && ms <= position) continue;
                            if (sent == 0) firstSavedMs = ms;
                            await writer!.AppendAsync(frame.Data, frame.IsKey || sent == 0, ms - firstSavedMs, ct);
                            sent++;
                            position = Math.Max(position, (int)ms);
                            int percent = position / (duration * 10);
                            if (percent > progress)
                            {
                                progress = percent;
                                await response.WriteAsync(System.Text.Encoding.UTF8.GetBytes($"{percent}\n"));
                            }
                            continue;
                        }
                        if (sent != before)
                        {
                            long wait = origin + ms - timer.ElapsedMilliseconds;
                            if (wait > 1000 || wait < -1000) origin = timer.ElapsedMilliseconds - ms;
                            else if (wait > 0) await Task.Delay((int)wait, ct);
                        }
                        jpeg = null;
                        try { decoder!.Push(frame.Data, frame.IsKey || frame.TimestampMs == first.Value); }
                        catch (InvalidOperationException) when (decoder!.LastIssue != null)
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
                        await SendPacketAsync(jpeg, position, false);
                        if (++sent == 40 && audioTypes.Count == 0) Diagnostics.Note("SD audio · no packets yet");
                    }
                    if (sent == before)
                        throw new InvalidDataException(decoder?.LastIssue ??
                            $"No decoded picture ({reader.MediaPackets} packets, {videoCount} video frames, {reader.InvalidVideoFrames} invalid).");
                }
                finally { decoder?.Dispose(); }
                if (position >= duration * 1000 - 1500) break;
                if (config.Remote)
                {
                    // A relay can close a healthy stream well before the indexed end.
                    if (position <= previousPosition || retries >= 2) break;
                    Diagnostics.Note($"SD relay ended early · retry {++retries} at {position / 1000} s");
                    await Task.Delay(300, ct);
                }
                else if (reader.MediaPackets < 400) break;
            }
            ct.ThrowIfCancellationRequested();
            if (save)
            {
                if (writer == null || position < duration * 1000 - 1500 || position - firstSavedMs < duration * 1000 - 2500)
                    throw new InvalidDataException("Download ended early. Please retry.");
                await writer.FinishAsync();
                writer.Dispose();
                writer = null;
                ct.ThrowIfCancellationRequested();
                string folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                string stamp = SdCardProtocol.WallTime(start).Replace(':', '-').Replace('T', '_');
                string name = $"V380-{stamp}.mp4";
                for (int n = 2; File.Exists(Path.Combine(folder, name)); n++)
                    name = $"V380-{stamp} ({n}).mp4";
                File.Move(temp!, Path.Combine(folder, name));
                Diagnostics.Note($"SD download complete · {sent} pictures · {audioPackets} audio packets");
                await response.WriteAsync(System.Text.Encoding.UTF8.GetBytes($"saved {name}\n"));
                return;
            }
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
            else if (save && !ct.IsCancellationRequested)
                await response.WriteAsync(System.Text.Encoding.UTF8.GetBytes($"error {reason}\n"));
        }
        finally
        {
            writer?.Dispose();
            if (temp != null)
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
            if (acquired) sdReader.Release();
            lock (sdLock)
            {
                if (reading == lifetime) { reading = null; readingId = null; }
            }
        }
    }
}
