using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace V380Decoder.src;

// V380 V20 DateTimeSetting uses ticketed commands 315/316 on LAN.
// The SDK's MR relay path wraps commands 115/116 using the 1011 envelope.
internal sealed record CameraClock(DateTime WallTime, int DateType, bool ZoneEnabled,
    int OffsetMinutes, byte DisplayFormat)
{
    public bool SupportsHalfHours => DateType is 2 or 3;
}

internal static class CameraClockProtocol
{
    private const string WallFormat = "yyyy-MM-dd HH:mm:ss";

    internal sealed record RelayLogin(string Username, string Password);

    internal static async Task<CameraClock> ReadAsync(string host, int port, uint deviceId, uint ticket,
        CancellationToken ct, RelayLogin? relay = null)
    {
        bool remote = relay != null;
        var request = relay == null ? BuildRequest(315, deviceId, ticket)
            : BuildRelayRequest(deviceId, port, relay);
        var reply = await ExchangeAsync(host, port, request, remote ? 215 : 415,
            remote ? 51 : 256, remote, ct);
        int payload = remote ? 8 : 9;
        var text = Encoding.ASCII.GetString(reply, payload + 4, 32).TrimEnd('\0', ' ');
        int dateType = Get32(reply, payload);
        int hours = Get32(reply, payload + 36);
        byte flag = reply[payload + 40];
        bool enabled = flag == 1;
        int minutes = dateType >= 2 ? (sbyte)reply[payload + 41] : 0;
        var displayFormat = reply[payload + 42];
        if (!DateTime.TryParseExact(text, WallFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)
            || dateType is < 0 or > 3 || flag > 1
            || (enabled && (hours is < -12 or > 14 || minutes is < -59 or > 59)))
            throw new InvalidDataException("The camera returned an unrecognized clock format.");
        return new(wall, dateType, enabled, hours * 60 + minutes, displayFormat is 12 or 24 ? displayFormat : (byte)0);
    }

    internal static byte[] BuildRequest(int command, uint deviceId, uint ticket)
    {
        if (ticket == 0) throw new InvalidOperationException("Camera is not authenticated.");
        var packet = new byte[256];
        Put32(packet, 0, command);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), deviceId);
        packet[8] = 20;
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(9), ticket);
        return packet;
    }

    internal static byte[] BuildWrite(uint deviceId, uint ticket, CameraClock before, DateTimeOffset now)
    {
        int offset = ValidateOffset(before, now);
        var packet = BuildRequest(316, deviceId, ticket);
        Put32(packet, 13, before.DateType);
        WriteWallTime(packet.AsSpan(17, 32), now);
        Put32(packet, 49, offset / 60);
        packet[53] = 1;
        packet[54] = unchecked((byte)(sbyte)(offset % 60));
        packet[55] = before.DisplayFormat;
        return packet;
    }

    internal static byte[] BuildRelayRequest(uint deviceId, int port, RelayLogin login,
        CameraClock? before = null, DateTimeOffset now = default)
    {
        byte[] username = Encoding.UTF8.GetBytes(login.Username);
        byte[] password = Encoding.UTF8.GetBytes(login.Password);
        if (username.Length is 0 or > 31 || password.Length > 28 || Array.IndexOf(username, (byte)0) >= 0)
        {
            CryptographicOperations.ZeroMemory(password);
            throw new InvalidOperationException("The camera credentials exceed the V380 relay clock command’s limits.");
        }

        bool write = before != null;
        int offset;
        var packet = new byte[256];
        byte[] key = new byte[16];
        byte[]? first = null;
        byte[]? encrypted = null;
        try
        {
            offset = write ? ValidateOffset(before!, now) : 0;
            // The legacy relay wraps the device password in two AES-128 ECB
            // layers with PKCS#7 padding. Keep the vendor wire format, but avoid
            // copying beyond the encrypted data as the older SDK does.
            for (int i = 0; i < key.Length; i++)
                key[i] = (byte)RandomNumberGenerator.GetInt32(33, 127);
            using var aes = Aes.Create();
            aes.Key = "macrovideo+*#!^@"u8.ToArray();
            first = aes.EncryptEcb(password, PaddingMode.PKCS7);
            aes.Key = key;
            encrypted = aes.EncryptEcb(first, PaddingMode.PKCS7);

            Put32(packet, 0, write ? 116 : 115);
            Put32(packet, 4, 1011);
            Encoding.ASCII.GetBytes(FormattableString.Invariant($"{deviceId}.nvdvr.net"), packet.AsSpan(8, 50));
            Put32(packet, 58, port);
            username.CopyTo(packet, 62);
            packet[94] = 0x7f;
            packet[95] = 0x6f;
            packet[96] = 0x5f;
            packet[97] = 0x64;
            key.CopyTo(packet, 98);
            encrypted.AsSpan(0, 12).CopyTo(packet.AsSpan(114));

            if (write)
            {
                Put32(packet, 126, before!.DateType);
                WriteWallTime(packet.AsSpan(130, 32), now);
                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(162), deviceId);
                Put32(packet, 166, offset / 60);
                encrypted.AsSpan(12).CopyTo(packet.AsSpan(170, 80));
                packet[250] = unchecked((byte)(sbyte)(offset % 60));
                packet[251] = before.DisplayFormat;
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(126), deviceId);
                encrypted.AsSpan(12).CopyTo(packet.AsSpan(130, 100));
            }
            return packet;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
            CryptographicOperations.ZeroMemory(key);
            if (first != null) CryptographicOperations.ZeroMemory(first);
            if (encrypted != null) CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    private static int ValidateOffset(CameraClock before, DateTimeOffset now)
    {
        int offset = (int)now.Offset.TotalMinutes;
        if (offset is < -720 or > 840 || offset % 30 != 0)
            throw new ArgumentOutOfRangeException(nameof(now), "Use whole-hour or half-hour offsets from UTC−12:00 to UTC+14:00.");
        if (offset % 60 != 0 && !before.SupportsHalfHours)
            throw new InvalidOperationException("Camera did not report half-hour timezone support.");
        return offset;
    }

    private static void WriteWallTime(Span<byte> field, DateTimeOffset now) =>
        Encoding.ASCII.GetBytes(now.ToString(WallFormat, CultureInfo.InvariantCulture), field);

    internal static async Task<CameraClock> SetAsync(string host, int port, uint deviceId, uint ticket,
        TimeSpan offset, CancellationToken ct, RelayLogin? relay = null)
    {
        var before = await ReadAsync(host, port, deviceId, ticket, ct, relay);
        var now = DateTimeOffset.UtcNow.ToOffset(offset);
        var request = relay == null ? BuildWrite(deviceId, ticket, before, now)
            : BuildRelayRequest(deviceId, port, relay, before, now);
        await ExchangeAsync(host, port, request, relay != null ? 216 : 416,
            relay != null ? 12 : 32, relay != null, ct);
        var after = await ReadAsync(host, port, deviceId, ticket, ct, relay);
        if (!after.ZoneEnabled || after.OffsetMinutes != (int)offset.TotalMinutes)
            throw new InvalidDataException("The camera acknowledged the command but did not report the requested UTC offset.");
        if (Math.Abs((after.WallTime - DateTimeOffset.UtcNow.ToOffset(offset).DateTime).TotalSeconds) > 15)
            throw new InvalidDataException("The camera reported the requested UTC offset but its clock is still off.");
        return after;
    }

    private static async Task<byte[]> ExchangeAsync(string host, int port, byte[] packet, int command, int size, bool relay, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(relay ? 8 : 5));
        using var socket = new TcpClient();
        try
        {
            await socket.ConnectAsync(host, port, deadline.Token);
            using var stream = socket.GetStream();
            await stream.WriteAsync(packet, deadline.Token);
            var reply = new byte[size];
            await stream.ReadExactlyAsync(reply.AsMemory(0, 12), deadline.Token);
            if (Get32(reply, 0) != command || Get32(reply, 4) != 1001)
                throw new InvalidDataException($"Clock command was rejected (response {Get32(reply, 0)}, status {Get32(reply, 4)}).");
            await stream.ReadExactlyAsync(reply.AsMemory(12), deadline.Token);
            return reply;
        }
        catch (EndOfStreamException) when (relay)
        {
            throw new InvalidDataException("The V380 relay closed the clock request. Try this camera’s local Wi-Fi entry.");
        }
        finally { CryptographicOperations.ZeroMemory(packet); }
    }

    private static int Get32(byte[] packet, int at) => BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(at));
    private static void Put32(byte[] packet, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(at), value);
}
