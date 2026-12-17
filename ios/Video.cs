using AVFoundation;
using CoreImage;
using CoreMedia;
using CoreVideo;
using Foundation;
using UIKit;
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
        using var block = CMBlockBuffer.FromMemoryBlock(data, 0, 0, out var error)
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
    private readonly CIContext context = CIContext.Create();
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
            decoder ??= VTDecompressionSession.Create(Output, format.Description, null, null)
                ?? throw new InvalidOperationException($"Cannot decode {width}x{height}");
            using var sample = format.Sample(frame, key, Environment.TickCount64);
            var status = decoder.DecodeFrame(sample, 0, IntPtr.Zero, out _);
            if (status != 0) throw new InvalidOperationException(status.ToString());
        }
    }

    private void Output(IntPtr source, VTStatus status, VTDecodeInfoFlags flags,
        CVImageBuffer? buffer, CMTime pts, CMTime duration)
    {
        if (status != 0 || buffer == null || Environment.TickCount64 < nextFrame) return;
        nextFrame = Environment.TickCount64 + 1000 / targetFps;
        try
        {
            using var pool = new NSAutoreleasePool();
            using var image = CIImage.FromImageBuffer(buffer);
            using var cg = context.CreateCGImage(image, image.Extent);
            if (cg == null) return;
            using var ui = UIImage.FromImage(cg);
            using var jpeg = ui.AsJPEG(jpegQuality / 100f);
            if (jpeg != null) onJpeg(jpeg.ToArray());
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            decoder?.Dispose();
            format?.Dispose();
            context.Dispose();
        }
    }
}

internal sealed class ClipWriter : IDisposable
{
    private readonly VideoFormat format;
    private readonly AVAssetWriter writer;
    private readonly AVAssetWriterInput input;

    public ClipWriter(string path, byte[] keyFrame, bool hevc)
    {
        format = new VideoFormat(keyFrame, hevc);
        writer = AVAssetWriter.FromUrl(NSUrl.FromFilename(path), "public.mpeg-4", out var error)
            ?? throw new InvalidOperationException(error?.LocalizedDescription);
        input = AVAssetWriterInput.Create("vide", (AVVideoSettingsCompressed?)null, format.Description);
        if (!writer.CanAddInput(input)) throw new InvalidOperationException("Unsupported SD video format");
        writer.AddInput(input);
        if (!writer.StartWriting()) throw Failure();
        writer.StartSessionAtSourceTime(CMTime.Zero);
    }

    private InvalidOperationException Failure() => new(writer.Error?.LocalizedDescription ?? "Could not write SD video");

    public async Task AppendAsync(byte[] frame, bool key, long milliseconds, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + 10000;
        while (!input.ReadyForMoreMediaData)
        {
            if (writer.Status != AVAssetWriterStatus.Writing || Environment.TickCount64 >= deadline) throw Failure();
            await Task.Delay(10, ct);
        }
        using var sample = format.Sample(frame, key, milliseconds);
        if (!input.AppendSampleBuffer(sample)) throw Failure();
    }

    public async Task FinishAsync()
    {
        input.MarkAsFinished();
        await writer.FinishWritingAsync();
        if (writer.Status != AVAssetWriterStatus.Completed) throw Failure();
    }

    public void Dispose()
    {
        if (writer.Status == AVAssetWriterStatus.Writing) writer.CancelWriting();
        input.Dispose();
        writer.Dispose();
        format.Dispose();
    }
}
