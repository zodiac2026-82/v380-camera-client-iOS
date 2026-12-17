using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace V380Decoder.src;

// Device-ID dispatch as used by PyanSofyan/V380Decoder. This legacy service
// uses HTTP. The protocol checksum does not authenticate the response.
internal static class RelayDirectory
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 32768 };

    public static async Task<string> ResolveAsync(int deviceId, int attempt, CancellationToken ct, ConnectionTrace trace)
    {
        trace.Step("V380 relay directory · HTTP port 8001");
        using var request = Request(deviceId, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        trace.Step($"Read relay list · HTTP {(int)response.StatusCode}");
        return Select(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false), attempt, trace);
    }

    internal static HttpRequestMessage Request(int deviceId, long timestamp)
    {
        const int platform = 10001;
        var input = FormattableString.Invariant($"dev_id={deviceId}&platform={platform}&timestamp={timestamp}hsdata2022");
        var sign = Convert.ToHexStringLower(SHA1.HashData(Encoding.ASCII.GetBytes(input)));
        using var body = new MemoryStream();
        using (var json = new Utf8JsonWriter(body))
        {
            json.WriteStartObject();
            json.WriteNumber("dev_id", deviceId);
            json.WriteNumber("platform", platform);
            json.WriteNumber("timestamp", timestamp);
            json.WriteString("sign", sign);
            json.WriteEndObject();
        }
        return new HttpRequestMessage(HttpMethod.Post, "http://dispa1.av380.net:8001/api/v1/get_stream_server")
        {
            Content = new StringContent(Encoding.UTF8.GetString(body.ToArray()), Encoding.UTF8, "application/json")
        };
    }

    internal static string Select(byte[] body, int attempt, ConnectionTrace? trace = null)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var code = root.GetProperty("code").GetInt32();
        if (code != 2000)
        {
            trace?.Fail($"Directory rejected request (code {code})");
            throw new IOException("V380 declined the relay request. Check the device ID and phone clock.");
        }
        var hosts = new List<string>();
        foreach (var item in root.GetProperty("data").EnumerateArray())
        {
            if (!item.TryGetProperty("ip", out var field) || field.ValueKind != JsonValueKind.String ||
                !IPAddress.TryParse(field.GetString(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                continue;
            // Never let the remote directory direct a login to a local or reserved address.
            var b = ip.GetAddressBytes();
            if (b[0] is 0 or 10 or 127 or >= 224 ||
                b[0] == 100 && b[1] is >= 64 and <= 127 ||
                b[0] == 169 && b[1] == 254 ||
                b[0] == 172 && b[1] is >= 16 and <= 31 ||
                b[0] == 192 && b[1] is 0 or 168 ||
                b[0] == 198 && b[1] is 18 or 19 or 51 ||
                b[0] == 203 && b[1] == 0 && b[2] == 113) continue;
            if (!hosts.Contains(ip.ToString())) hosts.Add(ip.ToString());
        }
        if (hosts.Count == 0)
        {
            trace?.Fail("No usable relay addresses");
            throw new IOException("V380 returned no usable remote server.");
        }
        trace?.Step($"Selected relay {attempt % hosts.Count + 1} of {hosts.Count}");
        return hosts[attempt % hosts.Count];
    }
}
