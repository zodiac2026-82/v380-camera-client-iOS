using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace V380Decoder.src;

// Read-only LAN property query for cameras with the V380 encrypted IoT channel.
internal static class CameraPowerProtocol
{
    private const int Command = 0x38040018;
    private const int State = 721152;
    private const int Percentage = 721153;
    private static readonly byte[] HandshakeKey = [
        54, 58, 229, 35, 61, 56, 207, 132, 150, 154, 99, 78, 159, 150, 106, 152,
        181, 115, 209, 255, 233, 55, 178, 119, 209, 241, 214, 43, 56, 116, 138, 229
    ];

    internal static async Task<CameraPower> ReadAsync(string host, string password, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(9));
        var privateKey = new X25519PrivateKeyParameters(new SecureRandom());
        var clientKey = privateKey.GeneratePublicKey().GetEncoded();
        byte magic = (byte)RandomNumberGenerator.GetInt32(1, 128);
        for (int i = 0; i < clientKey.Length; i++) clientKey[i] ^= magic;
        var auth = new byte[clientKey.Length + Encoding.UTF8.GetByteCount(password)];
        clientKey.CopyTo(auth, 0);
        Encoding.UTF8.GetBytes(password, auth.AsSpan(clientKey.Length));
        string proof;
        try { proof = Convert.ToBase64String(SHA256.HashData(auth)); }
        finally { CryptographicOperations.ZeroMemory(auth); }
        var now = DateTimeOffset.Now;
        int offset = (int)now.Offset.TotalMinutes;
        int zone = offset / 60 * 100 + offset % 60;
        var hello = await ExchangeAsync(host, 196870, new
        {
            act = 1, verify = new { cKM = Convert.ToBase64String(clientKey), cS = proof, tz = zone, ts = now.ToUnixTimeSeconds() }
        }, HandshakeKey, 0, magic, deadline.Token);
        var verify = Get(Get(hello, "data"), "verify");
        if (Get(verify, "dK").ValueKind != JsonValueKind.String || !Number(Get(verify, "sid"), out int session) || session is < 1 or > 255)
            throw new InvalidDataException("The camera did not return a usable power-query session.");
        byte[] serverKey = Convert.FromBase64String(Get(verify, "dK").GetString()!);
        if (serverKey.Length != 32) throw new InvalidDataException("The camera returned an invalid public key.");
        var key = new byte[32];
        try
        {
            privateKey.GenerateSecret(new X25519PublicKeyParameters(serverKey), key);
            var response = await ExchangeAsync(host, 197376, new { dplist = new[] { State, Percentage } },
                key, (byte)session, 0, deadline.Token);
            return Parse(response);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static CameraPower Parse(JsonElement response)
    {
        var data = Get(response, "data");
        int? percent = ReadProperty(data, Percentage);
        int? power = ReadProperty(data, State);
        if (percent is < 0 or > 100) percent = null;
        // V380 bitmap: 1 external power, 2 battery, 4 battery charging.
        string? status = power switch
        {
            >= 1 and <= 7 when (power.Value & 4) != 0 => "Charging",
            >= 1 and <= 3 when (power.Value & 1) != 0 => "External power",
            2 => "On battery",
            _ => null
        };
        if (percent == null && status == null)
            throw new InvalidDataException("The camera returned no recognized battery or charging data.");
        var now = DateTimeOffset.UtcNow;
        return new(percent, status, now, status == null ? null : now);
    }

    private static int? ReadProperty(JsonElement data, int id)
    {
        var results = Get(data, "dplist_result");
        if (results.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in results.EnumerateArray())
            if (Number(Get(item, "dpid"), out int code) && code == id
                && Number(Get(item, "code"), out int result) && result == 1000
                && Number(Get(item, "value"), out int value))
                return value;
        return null;
    }

    private static JsonElement Get(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) ? value : default;

    private static bool Number(JsonElement value, out int number)
    {
        number = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out number);
    }

    private static async Task<JsonElement> ExchangeAsync(string host, int method, object parameters,
        byte[] key, byte session, byte magic, CancellationToken ct)
    {
        using var aes = Aes.Create();
        aes.Key = key.AsSpan(0, 16).ToArray();
        var iv = key.AsSpan(16, 16).ToArray();
        int id = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        var body = aes.EncryptCbc(JsonSerializer.SerializeToUtf8Bytes(new
        {
            id, method_id = method, chn = 1, ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), @params = parameters
        }), iv, PaddingMode.PKCS7);
        var header = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(header, Command);
        header[4] = 1;
        header[5] = 2;
        header[6] = session;
        header[7] = magic;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), body.Length);
        using var socket = new TcpClient();
        await socket.ConnectAsync(host, 8089, ct);
        using var stream = socket.GetStream();
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(body, ct);
        await stream.ReadExactlyAsync(header, ct);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
        if (BinaryPrimitives.ReadInt32LittleEndian(header) != Command || header[5] != 2 || size is < 16 or > 65536)
            throw new InvalidDataException("Unexpected power-query packet.");
        var reply = new byte[size];
        await stream.ReadExactlyAsync(reply, ct);
        using var document = JsonDocument.Parse(aes.DecryptCbc(reply, iv, PaddingMode.PKCS7));
        var root = document.RootElement;
        if (!Number(Get(root, "id"), out int replyId) || replyId != id)
            throw new InvalidDataException("Power-query response ID did not match.");
        if (!Number(Get(Get(root, "result"), "code"), out int code) || code != 1000)
            throw new InvalidDataException($"Camera rejected the power query ({code}).");
        return root.Clone();
    }
}
