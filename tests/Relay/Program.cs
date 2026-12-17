// Offline protocol smoke test. All network traffic stays on loopback.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using V380Decoder.src;

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidDataException(name);
}
using var request = RelayDirectory.Request(12345678, 1700000000);
using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
Check(json.RootElement.GetProperty("sign").GetString() == "2bf0352ec95998bdcdd81cb25d35dae489bffdde", "dispatch format");
Check(json.RootElement.EnumerateObject().Count() == 4, "unexpected dispatch fields");
var reply = """{"code":2000,"data":[{"ip":"127.0.0.1"},{"ip":"192.168.0.10"},{"ip":"::1"},{"ip":"1.2.3.4"},{"ip":"2.3.4.5"}]}"""u8.ToArray();
Check(RelayDirectory.Select(reply, 0) == "1.2.3.4" && RelayDirectory.Select(reply, 1) == "2.3.4.5", "relay rotation");
try
{
    RelayDirectory.Select("""{"code":2000,"data":[{"ip":"10.0.0.1"}]}"""u8.ToArray(), 0);
    throw new Exception("private address accepted");
}
catch (IOException) { }

using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var port = ((IPEndPoint)listener.LocalEndpoint).Port;
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var ct = timeout.Token;
static uint Get(byte[] bytes, int pos) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos));
static void Put(byte[] bytes, int pos, uint val) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(pos), val);
async Task Serve(bool cloud)
{
    using var auth = await listener.AcceptTcpClientAsync(ct);
    var login = new byte[520];
    await auth.GetStream().ReadExactlyAsync(login, ct);
    Check(Get(login, 4) == (cloud ? 1022 : 120) && Get(login, 13) == 12345678, "login mode");
    if (cloud) Check(Encoding.ASCII.GetString(login, 17, 18) == "12345678.nvdvr.net", "device routing");
    var accepted = new byte[256];
    Put(accepted, 0, 1168);
    Put(accepted, 4, 1001);
    if (cloud)
    {
        accepted[12] = 31;
        accepted[127] = 86;
    }
    Put(accepted, 13, 42);
    Put(accepted, 17, 123);
    await auth.GetStream().WriteAsync(accepted.AsMemory(0, 24), ct);
    await Task.Delay(50, ct);
    await auth.GetStream().WriteAsync(accepted.AsMemory(24), ct);

    using var live = await listener.AcceptTcpClientAsync(ct);
    var packet = new byte[256];
    await live.GetStream().ReadExactlyAsync(packet, ct);
    Check(Get(packet, 0) == 301 && Get(packet, cloud ? 66 : 14) == 42, "stream ticket");
    if (cloud) Check(Get(packet, 70) == 123, "session");
    var ack = new byte[412];
    Put(ack, 0, 401);
    await live.GetStream().WriteAsync(ack, ct);
    await live.GetStream().ReadExactlyAsync(packet, ct);
    Check(Get(packet, 0) == 303, "stream start");
    // The relay can send a 32-byte report tagged only in the fragment header.
    // Keep a padded report with the inner V20 tag for the LAN case.
    int batteryLength = cloud ? 32 : 36;
    var battery = new byte[12 + batteryLength];
    battery[0] = 0x7f;
    battery[1] = 92;
    battery[3] = 1;
    battery[7] = (byte)batteryLength;
    if (!cloud) battery[12 + 4] = 92;
    battery[12 + 16] = cloud ? (byte)173 : (byte)73;
    battery[12 + 17] = 1;
    await live.GetStream().WriteAsync(battery, ct);
    using var sd = await listener.AcceptTcpClientAsync(ct);
    await sd.GetStream().ReadExactlyAsync(packet.AsMemory(0, cloud ? 256 : 128), ct);
    if (cloud)
    {
        Check(Get(packet, 4) == 1012 && Get(packet, 58) == port && Get(packet, 62) == 12345678, "relay route");
        Check(Get(packet, 72) == (1u << 16) + 2025 && packet[98] == 23, "relay date");
    }
    Check(Get(packet, 0) == 361 && Get(packet, cloud ? 66 : 8) == 42, "SD search ticket");
    var header = new byte[32];
    Put(header, 0, 461);
    Put(header, 4, 1);
    await sd.GetStream().WriteAsync(header, ct);
    await sd.GetStream().ReadExactlyAsync(header, ct);
    var page = new byte[512];
    Put(page, 0, 462);
    Put(page, 4, 12 | (1u << 16));
    Put(page, 8, 1234);
    page[12] = 3;
    Put(page, 13, 1735689600);
    Put(page, 17, 1735689660);
    await sd.GetStream().WriteAsync(page, ct);
    using var play = await listener.AcceptTcpClientAsync(ct);
    var stream = play.GetStream();
    await stream.ReadExactlyAsync(packet.AsMemory(0, cloud ? 256 : 64), ct);
    Check(Get(packet, 0) == 363 && Get(packet, cloud ? 70 : 12) == 1234, "segment");
    if (cloud) Check(Get(packet, 66) == 42 && packet[81] == 1, "relay playback route");
    var response = new byte[64];
    Put(response, 0, 2000);
    await stream.WriteAsync(response, ct);
    Put(response, 0, 463);
    Put(response, 4, 1000);
    await stream.WriteAsync(response, ct);
    await stream.ReadExactlyAsync(header, ct);
    Check(Get(header, 0) == 364 && header[4] == (cloud ? 1 : 2), "playback mode");
    // Relay recordings can carry unencrypted video behind a transport prefix.
    int prefix = cloud ? 8 : 0;
    var media = new byte[36 + prefix];
    media[0] = 0x7f;
    media[4] = (byte)(28 + prefix);
    media[12] = cloud ? (byte)52 : (byte)50;
    media[26] = (byte)(6 + prefix);
    media.AsSpan(30, prefix).Fill(0xa5);
    media[33 + prefix] = 1;
    media[34 + prefix] = 0x26;
    media[35 + prefix] = 1;
    await stream.WriteAsync(media.AsMemory(0, 11), ct);
    await stream.WriteAsync(media.AsMemory(11), ct);
    var audio = new byte[286];
    audio[0] = 0x7f;
    Put(audio, 4, 278);
    audio[12] = 22;
    Put(audio, 26, 256);
    audio[34] = 0x21;
    await stream.WriteAsync(audio, ct);
    // One 60 ms G.711 A-law packet, plain on LAN and ticket-encrypted on relay.
    var packet26 = new byte[30 + 480];
    packet26[0] = 0x7f;
    Put(packet26, 4, 502);
    packet26[12] = 26;
    Put(packet26, 26, 480);
    packet26.AsSpan(30).Fill(0xd5);
    packet26[31] = 0x55;
    packet26[32] = 0xaa;
    if (cloud)
    {
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = Convert.FromHexString("2A0000005C79142C46238161F00D8082");
        aes.EncryptEcb(packet26.AsSpan(30), System.Security.Cryptography.PaddingMode.None).CopyTo(packet26, 30);
    }
    await stream.WriteAsync(packet26, ct);
    if (cloud)
    {
        await stream.WriteAsync(new byte[] {0x6f, 7, 0, 0, 0, 0, 0, 0}, ct);
        await stream.ReadExactlyAsync(header, ct);
        Check(header[4] == 2 && header[5] == 7 && Get(header, 8) == 3 && header[23] == 202, "relay ack");
        await stream.WriteAsync(new byte[] {0xef, 0, 0, 0, 0, 0, 0, 0}, ct);
    }
}

foreach (var source in new[] { SourceStream.Lan, SourceStream.Cloud })
{
    var server = Serve(source == SourceStream.Cloud);
    using var camera = new V380Client("127.0.0.1", port, 12345678, "test", "test", source, OutputMode.Video, 0);
    Check(camera.GetAuthTicket() == 1 && camera.StreamLogin() && camera.StartStream(), "login");
    Check(camera.Power.Percentage == (source == SourceStream.Cloud ? 86 : null), "battery from relay login only");
    Check(camera.Power.Status == (source == SourceStream.Cloud ? "Not charging" : null), "power from relay login only");
    Check(camera.DecodeRecording([0x77, 0, 0, 1, 0x26, 1]).Length == 5, "three-byte NAL with prefix");
    Check(camera.DecodeRecording([4, 5, 6, 7]).Length == 0, "no video start code");
    var list = await camera.ListRecordingsAsync(new DateOnly(2025, 1, 1), ct);
    Check(list.Complete && list.Recordings.Count == 1, "SD search");
    var clip = list.Recordings.Single();
    await using var session = await SdPlaybackSession.OpenAsync(camera.Endpoint, port, 12345678, camera.Ticket,
        clip.Id, clip.StartRaw, ct, source == SourceStream.Cloud ? camera.DecodeRecording : null);
    Check(clip.EventType == 3, "SD alarm trigger");
    var decoder = new ImaAdpcm.Decoder();
    int count = 0;
    await foreach (var frame in session.ReadFramesAsync(ct))
    {
        if (frame.IsAudio)
        {
            var pcm = camera.DecodeRecordingAudio(frame, decoder);
            if (frame.Type == 26)
                Check(pcm.Length == 960 && pcm.Take(6).SequenceEqual(new byte[] {8,0,248,255,0,126}), "480-byte A-law audio");
            else Check(pcm.Length == 1010 && pcm.Take(6).SequenceEqual(new byte[] {0,0,1,0,4,0}), "SD block audio");
            count++;
            continue;
        }
        Check(frame.IsKey && frame.Data.Length == 6, "playback keyframe");
        count++;
    }
    Check(count == 3, "playback frame count");
    Check(camera.DecodeRecordingAudio(new(21,0,0,0,[1,2]), decoder).SequenceEqual(new byte[] {1,2}), "PCM16");
    Check(camera.DecodeRecordingAudio(new(24,0,0,0,[1,2]), decoder).Length == 0, "unsupported audio");
    await server;
    using var receiveTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    var receiver = Task.Run(() => camera.ReceiveFrames(receiveTimeout.Token));
    try
    {
        while (camera.Power.Percentage != 73)
            await Task.Delay(20, receiveTimeout.Token);
        Check(camera.Power.Status == (source == SourceStream.Cloud ? "Charging" : null), "charging from the relay battery frame");
    }
    finally
    {
        receiveTimeout.Cancel();
        camera.Dispose();
        await receiver;
    }
    Console.WriteLine($"{source} passed");
}

var raw = new ImaAdpcm.Decoder();
Check(raw.DecodePacket([0x21], false).SequenceEqual(new byte[] {3,0,4,0}), "raw nibble order");
Check(raw.DecodePacket([0x11], false).SequenceEqual(new byte[] {5,0,6,0}), "raw continuity");
Check(raw.DecodePacket([0,0,89,0], true).Length == 0, "invalid step");
Check(raw.DecodePacket(new byte[512], true).Length == 2020, "two ADPCM blocks");

var trace = new ConnectionTrace();
trace.Begin(true, true);
trace.Step("Relay directory");
trace.FailUnlessRecorded(new HttpRequestException("sensitive content", null, HttpStatusCode.Forbidden));
trace.FailUnlessRecorded(new IOException("more details"));
trace.Retry(TimeSpan.FromSeconds(30));
var failed = JsonSerializer.SerializeToElement(trace.Snapshot());
Check(failed.GetProperty("lastFailure").GetString()!.Contains("Relay directory — HTTP 403"), "first failure retained");
Check(failed.GetProperty("retrySeconds").GetInt32() > 0, "retry countdown");
trace.Begin(true, false);
for (int i = 0; i < 60; i++) trace.Step("Test event");
var next = JsonSerializer.SerializeToElement(trace.Snapshot());
Check(next.GetProperty("attempt").GetInt32() == 2 && next.GetProperty("retrySeconds").GetInt32() == 0, "next attempt");
Check(next.GetProperty("events").GetArrayLength() == 48, "bounded history");
Check(!next.ToString().Contains("sensitive") && next.ToString().Contains("HTTP 403"), "sanitized failure across retries");
Console.WriteLine("Diagnostics passed");

// The V20 clock has a dedicated signed minutes field. Read the stored offset
// back from the camera so a successful status alone cannot hide truncation.
async Task ServeClock(bool truncate)
{
    byte[]? update = null;
    foreach (int command in new[] { 315, 316, 315 })
    {
        using var peer = await listener.AcceptTcpClientAsync(ct);
        var stream = peer.GetStream();
        var packet = new byte[256];
        await stream.ReadExactlyAsync(packet, ct);
        Check(Get(packet, 0) == (uint)command && Get(packet, 4) == 12345678
            && packet[8] == 20 && Get(packet, 9) == 42, "clock request header");
        var result = new byte[command == 315 ? 256 : 32];
        Put(result, 0, (uint)command + 100);
        Put(result, 4, 1001);
        if (command == 316)
        {
            Check(Get(packet, 13) == 3 && Get(packet, 49) == 10
                && packet[53] == 1 && packet[54] == 30 && packet[55] == 24, "clock half-hour write");
            update = packet;
        }
        else
        {
            Put(result, 9, 3);
            Put(result, 45, update == null ? 9u : 10u);
            result[49] = 1;
            result[50] = truncate && update != null ? (byte)0 : (byte)30;
            result[51] = 24;
            if (update == null) "2026-12-17 15:00:00"u8.CopyTo(result.AsSpan(13));
            else update.AsSpan(17, 32).CopyTo(result.AsSpan(13));
        }
        await stream.WriteAsync(result, ct);
    }
}

var save = ServeClock(false);
var stored = await CameraClockProtocol.SetAsync("127.0.0.1", port, 12345678, 42, TimeSpan.FromMinutes(630), ct);
await save;
Check(stored.ZoneEnabled && stored.OffsetMinutes == 630, "clock read-back");
var rejected = ServeClock(true);
try
{
    await CameraClockProtocol.SetAsync("127.0.0.1", port, 12345678, 42, TimeSpan.FromMinutes(630), ct);
    throw new Exception("clock falsely accepted truncated offset");
}
catch (InvalidDataException ex) when (ex.Message.Contains("did not report the requested UTC offset")) { }
await rejected;
Console.WriteLine("Camera clock half-hour verification passed");

// The relay's legacy clock envelope has different command IDs, password
// placement and reply offsets from the ticketed local commands.
var relayLogin = new CameraClockProtocol.RelayLogin("fixture-user", "fixture-key");
async Task ServeRelayClock()
{
    byte[]? update = null;
    foreach (int command in new[] { 115, 116, 115 })
    {
        using var peer = await listener.AcceptTcpClientAsync(ct);
        var stream = peer.GetStream();
        var packet = new byte[256];
        await stream.ReadExactlyAsync(packet, ct);
        Check(Get(packet, 0) == (uint)command && Get(packet, 4) == 1011 && Get(packet, 58) == (uint)port
            && Encoding.ASCII.GetString(packet, 8, 18) == "12345678.nvdvr.net"
            && Encoding.ASCII.GetString(packet, 62, 12) == "fixture-user", "relay clock route");
        Check(packet.AsSpan(94, 4).SequenceEqual(new byte[] {0x7f, 0x6f, 0x5f, 0x64}), "relay clock authentication marker");
        Check(Get(packet, command == 115 ? 126 : 162) == 12345678, "relay clock device field");
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = packet[98..114];
        int tail = command == 115 ? 130 : 170;
        var ciphertext = packet[114..126].Concat(packet[tail..(tail + 20)]).ToArray();
        var wrapped = aes.DecryptEcb(ciphertext, System.Security.Cryptography.PaddingMode.PKCS7);
        aes.Key = "macrovideo+*#!^@"u8.ToArray();
        Check(aes.DecryptEcb(wrapped, System.Security.Cryptography.PaddingMode.PKCS7)
            .AsSpan().SequenceEqual("fixture-key"u8), "relay clock encrypted password");

        var result = new byte[command == 115 ? 51 : 12];
        Put(result, 0, (uint)command + 100);
        Put(result, 4, 1001);
        if (command == 116)
        {
            Check(Get(packet, 126) == 3 && Get(packet, 166) == 10
                && packet[250] == 30 && packet[251] == 24, "relay clock half-hour write");
            update = packet;
        }
        else
        {
            Put(result, 8, 3);
            Put(result, 44, update == null ? 9u : 10u);
            result[48] = 1;
            result[49] = 30;
            result[50] = 24;
            if (update == null) "2026-12-17 15:00:00"u8.CopyTo(result.AsSpan(12));
            else update.AsSpan(130, 32).CopyTo(result.AsSpan(12));
        }
        await stream.WriteAsync(result.AsMemory(0, 7), ct);
        await stream.WriteAsync(result.AsMemory(7), ct);
    }
}

var relayServer = ServeRelayClock();
var relayClock = await CameraClockProtocol.SetAsync("127.0.0.1", port, 12345678, 42, TimeSpan.FromMinutes(630), ct, relayLogin);
await relayServer;
Check(relayClock.ZoneEnabled && relayClock.OffsetMinutes == 630, "relay clock read-back");
Console.WriteLine("Relay clock half-hour verification passed");
