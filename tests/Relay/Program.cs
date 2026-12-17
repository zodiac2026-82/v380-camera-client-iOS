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
    using var sd = await listener.AcceptTcpClientAsync(ct);
    await sd.GetStream().ReadExactlyAsync(packet.AsMemory(0, 128), ct);
    Check(Get(packet, 0) == 361 && Get(packet, 8) == 42, "SD search ticket");
    var header = new byte[32];
    Put(header, 0, 461);
    Put(header, 4, 1);
    await sd.GetStream().WriteAsync(header, ct);
    await sd.GetStream().ReadExactlyAsync(header, ct);
    var page = new byte[512];
    Put(page, 0, 462);
    Put(page, 4, 12);
    await sd.GetStream().WriteAsync(page, ct);
}

foreach (var source in new[] { SourceStream.Lan, SourceStream.Cloud })
{
    var server = Serve(source == SourceStream.Cloud);
    using var camera = new V380Client("127.0.0.1", port, 12345678, "test", "test", source, OutputMode.Video, 0);
    Check(camera.GetAuthTicket() == 1 && camera.StreamLogin() && camera.StartStream(), "login");
    Check((await camera.ListRecordingsAsync(new DateOnly(2025, 1, 1), ct)).Complete, "SD search");
    await server;
    Console.WriteLine($"{source} passed");
}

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
