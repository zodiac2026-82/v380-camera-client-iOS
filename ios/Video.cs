using AVFoundation;
using ImageIO;
using CoreMedia;
using CoreVideo;
using Foundation;
using V380Decoder.src;
using VideoToolbox;

namespace V380Cameras.Media;

// Both VideoToolbox and AVAssetWriter consume length-prefixed samples with
// parameter sets supplied separately in the format description.
internal sealed class VideoFormat : IDisposable
{
    public CMVideoFormatDescription Description { get; }
    private readonly bool hevc;

    public VideoFormat(byte[] keyFrame, bool hevc)
    {
        this.hevc = hevc;
        if (!NalUnits.TrySplitParameterSets(keyFrame, hevc, out var sps, out var pps, out var vps))
            throw new InvalidDataException("Missing video parameter sets");
        using var extensions = new NSDictionary();
        CMFormatDescriptionError error;
        Description = (hevc
            ? CMVideoFormatDescription.FromHevcParameterSets([vps![4..], sps![4..], pps![4..]], 4, extensions, out error)
            : CMVideoFormatDescription.FromH264ParameterSets([sps![4..], pps![4..]], 4, out error))
            ?? throw new InvalidDataException($"Video format: {error}");
    }

    public CMSampleBuffer Sample(byte[] frame, bool key, long milliseconds)
    {
        var data = VideoPackets.ToSample(frame, hevc);
        using var block = CMBlockBuffer.FromMemoryBlock(data, 0, CMBlockBufferFlags.AssureMemoryNow, out var error)
            ?? throw new InvalidOperationException($"Video buffer: {error}");
        var timing = new CMSampleTimingInfo
        {
            PresentationTimeStamp = new CMTime(milliseconds, 1000),
            DecodeTimeStamp = CMTime.Invalid,
            Duration = CMTime.Invalid
        };
        var sample = CMSampleBuffer.CreateReady(block, Description, 1, [timing], [(nuint)data.Length], out var status)
            ?? throw new InvalidOperationException($"Video sample: {status}");
        if (!key) sample.GetSampleAttachments(true)![0]!.NotSync = true;
        return sample;
    }

    public void Dispose() => Description.Dispose();
}

internal sealed class VideoDecoder(int width, int height, bool hevc, int targetFps,
    int jpegQuality, Action<byte[]> onJpeg) : IDisposable
{
    public required ConnectionTrace Trace { get; init; }
    public int? MaxPixelSize { init { options.ImageMaxPixelSize = value; } }
    public string? LastIssue => lastIssue;
    private bool receivedBuffer;
    private int submissions;
    private string? lastIssue;
    private readonly CGImageDestinationOptions options = new() { LossyCompressionQuality = jpegQuality / 100f };
    private readonly object gate = new();
    private VideoFormat? format;
    private VTDecompressionSession? decoder;
    private long nextFrame;
    private bool disposed;

    public void Push(byte[] frame, bool key)
    {
        lock (gate)
        {
            if (disposed) return;
            using var pool = new NSAutoreleasePool();
            format ??= new VideoFormat(frame, hevc);
            if (decoder == null)
            {
                // Ask for an interleaved surface that Core Graphics can read directly.
                var attributes = new CVPixelBufferAttributes
                {
                    PixelFormatType = CVPixelFormatType.CV32BGRA,
                    CGImageCompatibility = true,
                    CGBitmapContextCompatibility = true
                };
                decoder = VTDecompressionSession.Create(Output, format.Description, null, attributes)
                    ?? VTDecompressionSession.Create(Output, format.Description, null, null)
                    ?? throw new InvalidOperationException($"Cannot decode {width}x{height}");
                var size = format.Description.Dimensions;
                Trace.Step($"VideoToolbox ready · {size.Width}×{size.Height}");
            }
            using var sample = format.Sample(frame, key, Environment.TickCount64);
            var status = decoder.DecodeFrame(sample, 0, IntPtr.Zero, out var flags);
            if (status != 0)
            {
                Problem($"VideoToolbox input {status} ({(int)status})");
                throw new InvalidOperationException(status.ToString());
            }
            if (++submissions == 60 && !receivedBuffer)
                Problem($"No pixel buffer after 60 frames · {flags}");
        }
    }

    private void Problem(string issue)
    {
        if (issue == lastIssue) return;
        lastIssue = issue;
        Trace.Fail(issue);
    }

    private void Output(IntPtr source, VTStatus status, VTDecodeInfoFlags flags,
        CVImageBuffer? buffer, CMTime pts, CMTime duration)
    {
        try
        {
            if (status != 0 || buffer is not CVPixelBuffer pixels)
            {
                Problem($"VideoToolbox output {status} ({(int)status}) · {flags} · no usable pixels");
                return;
            }
            if (!receivedBuffer)
            {
                receivedBuffer = true;
                Trace.Step($"Decoded pixels · {pixels.Width}×{pixels.Height}");
            }
            long now = Environment.TickCount64;
            if (now < nextFrame) return;
            nextFrame = now + 1000 / targetFps;
            using var pool = new NSAutoreleasePool();
            var result = VTUtilities.ToCGImage(pixels, out var image);
            using var cg = image;
            if (result != 0 || cg == null)
            {
                Problem($"Pixel conversion failed · {result} ({(int)result})");
                return;
            }
            using var bytes = new NSMutableData();
            using var writer = CGImageDestination.Create(bytes, "public.jpeg", 1, null);
            if (writer == null) { Problem("JPEG writer unavailable"); return; }
            writer.AddImage(cg, options);
            if (!writer.Close() || bytes.Length == 0) { Problem("JPEG encoding failed"); return; }
            onJpeg(bytes.ToArray());
            lastIssue = null;
        }
        catch (Exception ex)
        {
            // Exceptions must not escape the native VideoToolbox callback.
            Problem("Video output · " + ConnectionTrace.Describe(ex));
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            decoder?.Dispose();
            format?.Dispose();
            options.Dictionary.Dispose();
        }
    }
}

internal sealed class ClipWriter : IDisposable
{
    private readonly VideoFormat format;
    private readonly AVAssetWriter writer;
    private readonly AVAssetWriterInput input;

    private readonly AVAssetWriterInput? audio;
    private readonly AVAudioFormat? pcm;
    private long nextSample;
    private bool audioFinished;

    public ClipWriter(string path, byte[] keyFrame, bool hevc, bool withAudio = false)
    {
        format = new VideoFormat(keyFrame, hevc);
        writer = AVAssetWriter.FromUrl(NSUrl.FromFilename(path), "public.mpeg-4", out var error)
            ?? throw new InvalidOperationException(error?.LocalizedDescription);
        input = AVAssetWriterInput.Create("vide", (AVVideoSettingsCompressed?)null, format.Description);
        if (!writer.CanAddInput(input)) throw new InvalidOperationException("Unsupported SD video format");
        writer.AddInput(input);
        if (withAudio)
        {
            pcm = new AVAudioFormat(AVAudioCommonFormat.PCMInt16, ImaAdpcm.SampleRate, 1, true);
            audio = AVAssetWriterInput.Create("soun", new AudioSettings {
                Format = AudioToolbox.AudioFormatType.MPEG4AAC,
                SampleRate = ImaAdpcm.SampleRate, NumberChannels = 1, EncoderBitRate = 24000
            }, pcm.FormatDescription);
            if (!writer.CanAddInput(audio)) throw new InvalidOperationException("AAC export unavailable");
            writer.AddInput(audio);
        }
        if (!writer.StartWriting()) throw Failure();
        writer.StartSessionAtSourceTime(CMTime.Zero);
    }

    private InvalidOperationException Failure() => new(writer.Error?.LocalizedDescription ?? "Could not write SD video");

    public async Task AppendAsync(byte[] frame, bool key, long milliseconds, CancellationToken ct)
    {
        if (milliseconds > 1500 && nextSample == 0) EndAudio();
        await ReadyAsync(input, ct);
        using var sample = format.Sample(frame, key, milliseconds);
        if (!input.AppendSampleBuffer(sample)) throw Failure();
    }

    private async Task ReadyAsync(AVAssetWriterInput track, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + 10000;
        while (!track.ReadyForMoreMediaData)
        {
            if (writer.Status != AVAssetWriterStatus.Writing || Environment.TickCount64 >= deadline) throw Failure();
            await Task.Delay(10, ct);
        }
    }

    public async Task AppendAudioAsync(byte[] bytes, long ms, CancellationToken ct)
    {
        if (audio == null || pcm is null || audioFinished) return;
        await ReadyAsync(audio, ct);
        const int rate = ImaAdpcm.SampleRate;
        long at = Math.Max(0, ms * rate / 1000);
        if (nextSample == 0 || Math.Abs(at - nextSample) > rate / 4)
            nextSample = Math.Max(nextSample, at);
        using var block = CMBlockBuffer.FromMemoryBlock(bytes, 0, CMBlockBufferFlags.AssureMemoryNow, out var error)
            ?? throw new InvalidOperationException($"PCM buffer: {error}");
        var timing = new CMSampleTimingInfo {
            PresentationTimeStamp = new CMTime(nextSample, rate),
            DecodeTimeStamp = CMTime.Invalid, Duration = new CMTime(1, rate)
        };
        using var sample = CMSampleBuffer.CreateReady(block, pcm.FormatDescription, bytes.Length / 2,
            [timing], [2], out var status) ?? throw new InvalidOperationException($"PCM sample: {status}");
        if (!audio.AppendSampleBuffer(sample)) throw Failure();
        nextSample += bytes.Length / 2;
    }

    private void EndAudio()
    {
        if (!audioFinished) audio?.MarkAsFinished();
        audioFinished = true;
    }

    public async Task FinishAsync()
    {
        EndAudio();
        input.MarkAsFinished();
        await writer.FinishWritingAsync();
        if (writer.Status != AVAssetWriterStatus.Completed) throw Failure();
    }

    public void Dispose()
    {
        if (writer.Status == AVAssetWriterStatus.Writing) writer.CancelWriting();
        audio?.Dispose();
        pcm?.Dispose();
        input.Dispose();
        writer.Dispose();
        format.Dispose();
    }
}
