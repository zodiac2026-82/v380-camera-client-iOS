#if IOS
using CameraLog = V380Cameras.CameraLog;
#else
using CameraLog = Android.Util.Log;
#endif
using V380Cameras.Media;
using V380Decoder.src;

namespace V380Cameras.App;

/// <summary>
/// One running camera: authenticates, keeps a live stream open, decodes the
/// newest frame to JPEG for the UI's snapshot poller, and exposes the SD-card
/// and alarm channels.
///
/// The connection is supervised rather than trusted: the phone changes Wi-Fi
/// networks, the camera reboots, and domestic routers drop idle NAT entries.
/// A stall watchdog cancels a silent stream after 20 s and the worker retries
/// with a capped backoff, which mirrors what the desktop worker does.
/// </summary>
public sealed partial class CameraSession : IAsyncDisposable
{
    private const int StallSeconds = 20;
    private const int JpegFreshSeconds = 10;
    private const int TargetFps = 5;
    private const int JpegQuality = 70;

    private readonly CameraConfig config;
    private readonly AudioFanout audio = new();
    private readonly object gate = new();

    private CancellationTokenSource? cts;
    private Task? worker;
    private Task? watchdog;
    private volatile V380Client? client;
    private volatile VideoDecoder? decoder;
    private volatile CancellationTokenSource? attemptCts;
    private volatile int activeQuality = -1;

    private volatile byte[]? latestJpeg;
    private long latestJpegTicks;
    private long lastFrameTicks;
    private long frames;
    private int restarts;
    private int sawVideo, sawJpeg;
    private long streamStarted;
    internal ConnectionTrace Diagnostics { get; } = new();
    private int decoderFailures;
    private volatile bool decoderBlocked;
    private volatile string state = "starting";
    private volatile string? lastError;

    public CameraSession(CameraConfig config)
    {
        this.config = config.Clone();
    }

    public CameraConfig Config => config;
    public AudioFanout Audio => audio;
    public string State => state;
    public string? LastError => lastError;
    public long Frames => Interlocked.Read(ref frames);
    public bool UsingHd => activeQuality == 1;
    public int Restarts => Volatile.Read(ref restarts);

    public double? FrameAgeSeconds
    {
        get
        {
            long ticks = Interlocked.Read(ref lastFrameTicks);
            if (ticks == 0) return null;
            return Math.Round((Environment.TickCount64 - ticks) / 1000.0, 1);
        }
    }

    public bool VideoFresh => latestJpeg != null && (Environment.TickCount64 - Interlocked.Read(ref latestJpegTicks)) < JpegFreshSeconds * 1000;

    /// <summary>
    /// Records the session state and mirrors it to logcat. The page and the
    /// manager already see these values through /health; the log copy is what
    /// makes an on-device failure diagnosable without a debug build
    /// (<c>adb logcat -s V380</c>).
    /// </summary>
    private void SetState(string next, string? error = null)
    {
        bool changed = !string.Equals(state, next, StringComparison.Ordinal);
        state = next;
        if (error != null) lastError = error;

        if (changed || error != null)
            CameraLog.Info("V380", $"{config.Name}: {next}" + (error == null ? "" : " - " + error));
    }

    private bool resumePending;

    public void Start()
    {
        lock (gate)
        {
            if (worker is { IsCompleted: false })
            {
                // The app may foreground before the old socket has unwound.
                if (cts?.IsCancellationRequested == true && !resumePending)
                {
                    resumePending = true;
                    _ = worker.ContinueWith(previous =>
                    {
                        lock (gate)
                        {
                            if (resumePending && worker == previous) Start();
                        }
                    }, TaskScheduler.Default);
                }
                return;
            }
            resumePending = false;

            cts?.Dispose();
            cts = new CancellationTokenSource();
            var token = cts.Token;

            Interlocked.Exchange(ref frames, 0);
            Volatile.Write(ref restarts, 0);
            Interlocked.Exchange(ref lastFrameTicks, 0);
            SetState("starting");
            lastError = null;
            activeQuality = config.IsHd ? 1 : 0;

            worker = Task.Run(() => RunAsync(token));
            watchdog = Task.Run(() => WatchdogAsync(token));
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            resumePending = false;
            try { cts?.Cancel(); } catch (Exception) { }
        }

        // A blocked socket read only unblocks when the socket closes.
        try { client?.Dispose(); } catch (Exception) { }

        VideoDecoder? d;
        lock (gate) { d = decoder; decoder = null; }
        try { d?.Dispose(); } catch (Exception) { }

        SetState("stopped");
    }

    private async Task RunAsync(CancellationToken stop)
    {
        int failures = 0;
        int relayAttempt = 0;

        while (!stop.IsCancellationRequested)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
            attemptCts = attempt;

            V380Client? connection = null;
            try
            {
                Diagnostics.Begin(config.Remote, activeQuality == 1);
                Interlocked.Exchange(ref sawVideo, 0);
                Interlocked.Exchange(ref sawJpeg, 0);
                var host = config.Host;
                if (config.Remote)
                {
                    SetState("finding relay");
                    host = await RelayDirectory.ResolveAsync(config.DeviceId, relayAttempt++, attempt.Token, Diagnostics);
                }
                stop.ThrowIfCancellationRequested();
                SetState(config.Remote ? "connecting via V380" : "connecting");
                int q = activeQuality >= 0 ? activeQuality : (config.IsHd ? 1 : 0);
                connection = new V380Client(
                    host, config.Port, (uint)config.DeviceId,
                    config.Username, config.Password,
                    config.Remote ? SourceStream.Cloud : SourceStream.Lan, OutputMode.Video,
                    q) { Trace = Diagnostics };

                connection.VideoReceived += OnVideo;
                connection.AudioReceived += OnAudio;
                client = connection;

                SetState("authenticating");
                int auth = await Task.Run(connection.GetAuthTicket, stop);
                if (stop.IsCancellationRequested) break;

                if (auth < 0)
                {
                    // A rejected password will not fix itself by retrying fast.
                    SetState("error", config.Remote ? "V380 rejected the login. Check the device ID and camera credentials." : "The camera rejected this username or password.");
                    Diagnostics.Retry(TimeSpan.FromSeconds(30));
                    await Task.Delay(TimeSpan.FromSeconds(30), stop);
                    continue;
                }
                if (auth == 0) throw new IOException("The camera did not answer the login request");

                if (!connection.StreamLogin()) throw new IOException("The camera refused the stream login");
                if (!connection.StartStream()) throw new IOException("The camera refused to start the stream");
                if (stop.IsCancellationRequested) break;

                Interlocked.Exchange(ref streamStarted, Environment.TickCount64);
                SetState("live");
                lastError = null;
                failures = 0;
                decoderFailures = 0;
                decoderBlocked = false;
                Interlocked.Exchange(ref lastFrameTicks, Environment.TickCount64);

                // ReceiveFrames blocks until the socket closes or the attempt
                // token fires; it is the connection's whole lifetime.
                await Task.Run(() => connection.ReceiveFrames(attempt.Token), attempt.Token);
                if (stop.IsCancellationRequested) break;

                if (activeQuality == 1 && Volatile.Read(ref sawVideo) == 0)
                {
                    CameraLog.Warn("V380", $"{config.Name}: HD stream closed with 0 frames; falling back to SD mode");
                    Diagnostics.Fail("No HD frames received, switching to SD");
                    activeQuality = 0;
                }

                throw new IOException("The camera closed the stream");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (stop.IsCancellationRequested) break;
                Diagnostics.FailUnlessRecorded(ex);
                SetState("reconnecting", ex.Message);
                Interlocked.Increment(ref restarts);
                failures++;
            }
            finally
            {
                try { connection?.Dispose(); } catch (Exception) { }
                if (ReferenceEquals(client, connection)) client = null;
                attemptCts = null;
                // A reconnect can change resolution, codec and parameter sets.
                VideoDecoder? previous;
                lock (gate) { previous = decoder; decoder = null; }
                previous?.Dispose();
                latestJpeg = null;
            }

            if (stop.IsCancellationRequested) break;

            var backoff = TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures, 5)));
            Diagnostics.Retry(backoff);
            try { await Task.Delay(backoff, stop); }
            catch (OperationCanceledException) { break; }
        }

        SetState("stopped");
    }

    /// <summary>Cancels a stream that has gone silent, so RunAsync reconnects.</summary>
    private async Task WatchdogAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(2000, stop); }
            catch (OperationCanceledException) { return; }

            if (state != "live") continue;

            long last = Interlocked.Read(ref lastFrameTicks);
            if (last == 0) continue;

            long elapsed = Environment.TickCount64 - Interlocked.Read(ref streamStarted);
            bool receiving = Volatile.Read(ref sawVideo) != 0;
            // Compressed frames alone do not mean the user has a picture.
            if (activeQuality == 1 && Volatile.Read(ref sawJpeg) == 0 && elapsed > (receiving ? 15000 : 6000))
            {
                CameraLog.Warn("V380", $"{config.Name}: HD stream produced no picture; falling back to SD mode");
                activeQuality = 0;
                Diagnostics.Fail(receiving ? "No decoded HD image in 15 s, switching to SD" : "No HD frames in 6 s, switching to SD");
                SetState("reconnecting", "HD stream unsupported; falling back to SD");
                try { attemptCts?.Cancel(); } catch (Exception) { }
                try { client?.Dispose(); } catch (Exception) { }
                continue;
            }

            if (Environment.TickCount64 - last <= StallSeconds * 1000) continue;

            Diagnostics.Fail($"No video for {StallSeconds} s");
            SetState("reconnecting", "No video for " + StallSeconds + " s");
            try { attemptCts?.Cancel(); } catch (Exception) { }
            try { client?.Dispose(); } catch (Exception) { }
        }
    }

    private void OnVideo(byte[] accessUnit, bool keyFrame, VideoCodec codec)
    {
        Interlocked.Exchange(ref lastFrameTicks, Environment.TickCount64);
        Interlocked.Increment(ref frames);
        if (Interlocked.Exchange(ref sawVideo, 1) == 0)
            Diagnostics.Step($"Video received · {codec}");

        var active = decoder;
        if (active == null)
        {
            if (!keyFrame || decoderBlocked) return;

            // Both the codec and the frame size are only trustworthy once the
            // first key frame has arrived, so the decoder is built lazily.
            try
            {
                int width = Math.Max(2, client?.Width ?? 1280);
                int height = Math.Max(2, client?.Height ?? 720);
                Diagnostics.Step($"Starting {codec} decoder");
                active = new VideoDecoder(
                    width,
                    height,
                    codec == VideoCodec.H265,
                    TargetFps, JpegQuality,
                    jpeg =>
                    {
                        if (Interlocked.Exchange(ref sawJpeg, 1) == 0)
                            Diagnostics.Step("Live video decoded");
                        if (latestJpeg == null)
                            CameraLog.Info("V380", $"{config.Name}: first JPEG, {jpeg.Length} bytes");
                        latestJpeg = jpeg;
                        Interlocked.Exchange(ref latestJpegTicks, Environment.TickCount64);
                    })
#if IOS
                    { Trace = Diagnostics }
#endif
                    ;
                lock (gate) decoder = active;
                decoderFailures = 0;
                CameraLog.Info("V380",
                    $"{config.Name}: decoder started, {width}x{height}, " +
                    (codec == VideoCodec.H265 ? "H.265" : "H.264"));
            }
            catch (Exception ex)
            {
                // An unsupported codec would otherwise throw on every key frame
                // for the life of the connection.
                Diagnostics.Fail("Decoder unavailable · " + ConnectionTrace.Describe(ex));
                SetState(state, "Video decoder unavailable: " + ex.Message);
                if (++decoderFailures >= 3) decoderBlocked = true;
                return;
            }
        }

        try
        {
            active.Push(accessUnit, keyFrame);
        }
        catch (Exception ex)
        {
            // A wedged decoder must not take the camera socket down with it.
            Diagnostics.Fail("Decode failed · " + ConnectionTrace.Describe(ex));
            SetState(state, "Video decode failed: " + ex.Message);
            if (++decoderFailures >= 3) decoderBlocked = true;
            lock (gate)
            {
                if (ReferenceEquals(decoder, active)) decoder = null;
            }
            try { active.Dispose(); } catch (Exception) { }
        }
    }

    private void OnAudio(byte[] alaw)
    {
        if (alaw.Length == 0) return;
        try { audio.Publish(AlawCodec.Decode(alaw)); }
        catch (Exception) { }
    }

    public bool TryGetSnapshot(out byte[] jpeg)
    {
        var current = latestJpeg;
        long ticks = Interlocked.Read(ref latestJpegTicks);
        if (current == null || Environment.TickCount64 - ticks >= JpegFreshSeconds * 1000)
        {
            jpeg = Array.Empty<byte>();
            return false;
        }
        jpeg = current;
        return true;
    }

    private V380Client Connected()
    {
        var current = client;
        if (current == null || current.Ticket == 0)
            throw new InvalidOperationException("Camera is not connected");
        return current;
    }

#if IOS
    internal CameraPower? Power => client?.Power;

    internal Task<CameraClock> ReadClockAsync(CancellationToken ct)
    {
        var connection = Connected();
        return CameraClockProtocol.ReadAsync(connection.Endpoint, config.Port, (uint)config.DeviceId,
            connection.Ticket, ct, ClockRelayLogin);
    }

    private CameraClockProtocol.RelayLogin? ClockRelayLogin => config.Remote
        ? new(config.Username, config.Password) : null;

    private readonly SemaphoreSlim clockWrite = new(1, 1);

    internal async Task<CameraClock> SetClockAsync(TimeSpan offset, CancellationToken ct)
    {
        await clockWrite.WaitAsync(ct);
        try
        {
            var connection = Connected();
            return await CameraClockProtocol.SetAsync(connection.Endpoint, config.Port,
                (uint)config.DeviceId, connection.Ticket, offset, ct, ClockRelayLogin);
        }
        finally { clockWrite.Release(); }
    }

    internal async Task<CameraPower> RefreshPowerAsync(CancellationToken ct)
    {
        var connection = LanSettingsConnection();
        var power = await CameraPowerProtocol.ReadAsync(connection.Endpoint, config.Password, ct);
        connection.UpdatePower(power);
        return connection.Power;
    }

    private V380Client LanSettingsConnection()
    {
        if (config.Remote) throw new InvalidOperationException("Open the camera’s local Wi-Fi entry to use this setting.");
        return Connected();
    }
#endif

    public Task<SdRecordingList> ListRecordingsAsync(DateOnly date, CancellationToken ct)
        => Connected().ListRecordingsAsync(date, ct);

    public Task WriteAlarmConfigAsync(AlarmConfig updated, CancellationToken ct)
        => Connected().WriteAlarmConfigAsync(updated, ct);

    public async Task<AlarmConfig> ReadAlarmConfigAsync(CancellationToken ct)
        => await Connected().ReadAlarmConfigAsync(ct);

    public Task ExportClipAsync(uint segmentId, uint startRaw, int durationSeconds, string outputPath, CancellationToken ct)
    {
        var connection = Connected();
        return ClipExporter.ExportAsync(
            connection.Endpoint, config.Port, (uint)config.DeviceId, connection.Ticket,
            segmentId, startRaw, durationSeconds, outputPath, ct, config.Remote ? connection.DecodeRecording : null);
    }

    public bool Ptz(string direction)
    {
        var current = client;
        if (current == null) return false;
        return direction switch
        {
            "right" => current.PtzRight(),
            "left" => current.PtzLeft(),
            "up" => current.PtzUp(),
            "down" => current.PtzDown(),
            "stop" => current.PtzStop(),
            _ => false
        };
    }

    public bool Light(string mode)
    {
        var current = client;
        if (current == null) return false;
        return mode switch
        {
            "on" => current.LightOn(),
            "off" => current.LightOff(),
            "auto" => current.LightAuto(),
            _ => false
        };
    }

    public bool Image(string mode)
    {
        var current = client;
        if (current == null) return false;
        return mode switch
        {
            "color" => current.ImageColor(),
            "bw" => current.ImageBW(),
            "auto" => current.ImageAuto(),
            "flip" => current.ImageFlip(),
            _ => false
        };
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        var w = worker;
        var d = watchdog;
        if (w != null)
        {
            try { await w.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
        }
        if (d != null)
        {
            try { await d.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
        }
        try { cts?.Dispose(); } catch (Exception) { }
    }
}

