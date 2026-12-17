using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace V380Decoder.src;

// V380 V20 DateTimeSetting: 315/415 read, 316/416 write.
internal sealed record CameraClock(DateTime WallTime, int DateType, bool ZoneEnabled,
    int OffsetMinutes, byte DisplayFormat)
{
    public bool SupportsHalfHours => DateType is 2 or 3;
}

internal static class CameraClockProtocol
{
    private const string WallFormat = "yyyy-MM-dd HH:mm:ss";

    internal static async Task<CameraClock> ReadAsync(string host, int port, uint deviceId, uint ticket, CancellationToken ct)
    {
        var reply = await ExchangeAsync(host, port, BuildRequest(315, deviceId, ticket), 415, 256, ct);
        var text = Encoding.ASCII.GetString(reply, 13, 32).TrimEnd('\0', ' ');
        int dateType = Get32(reply, 9);
        int hours = Get32(reply, 45);
        bool enabled = reply[49] == 1;
        int minutes = dateType >= 2 ? (sbyte)reply[50] : 0;
        if (!DateTime.TryParseExact(text, WallFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)
            || dateType is < 0 or > 3 || reply[49] > 1
            || (enabled && (hours is < -12 or > 14 || minutes is < -59 or > 59)))
            throw new InvalidDataException("The camera returned an unrecognized clock format.");
        return new(wall, dateType, enabled, hours * 60 + minutes, reply[51] is 12 or 24 ? reply[51] : (byte)0);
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
        int offset = (int)now.Offset.TotalMinutes;
        if (offset is < -720 or > 840 || offset % 30 != 0)
            throw new ArgumentOutOfRangeException(nameof(now), "Use whole-hour or half-hour offsets from UTC−12:00 to UTC+14:00.");
        if (offset % 60 != 0 && !before.SupportsHalfHours)
            throw new InvalidOperationException("Camera did not report half-hour timezone support.");

        var packet = BuildRequest(316, deviceId, ticket);
        Put32(packet, 13, before.DateType);
        Encoding.ASCII.GetBytes(now.ToString(WallFormat, CultureInfo.InvariantCulture), packet.AsSpan(17, 32));
        Put32(packet, 49, offset / 60);
        packet[53] = 1;
        packet[54] = unchecked((byte)(sbyte)(offset % 60));
        packet[55] = before.DisplayFormat;
        return packet;
    }

    internal static async Task<CameraClock> SetAsync(string host, int port, uint deviceId, uint ticket,
        TimeSpan offset, CancellationToken ct)
    {
        var before = await ReadAsync(host, port, deviceId, ticket, ct);
        var now = DateTimeOffset.UtcNow.ToOffset(offset);
        await ExchangeAsync(host, port, BuildWrite(deviceId, ticket, before, now), 416, 32, ct);
        var after = await ReadAsync(host, port, deviceId, ticket, ct);
        if (!after.ZoneEnabled || after.OffsetMinutes != (int)offset.TotalMinutes)
            throw new InvalidDataException("The camera acknowledged the command but did not report the requested UTC offset.");
        if (Math.Abs((after.WallTime - DateTimeOffset.UtcNow.ToOffset(offset).DateTime).TotalSeconds) > 15)
            throw new InvalidDataException("The camera reported the requested UTC offset but its clock is still off.");
        return after;
    }

    private static async Task<byte[]> ExchangeAsync(string host, int port, byte[] packet, int command, int size, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var socket = new TcpClient();
        await socket.ConnectAsync(host, port, deadline.Token);
        using var stream = socket.GetStream();
        await stream.WriteAsync(packet, deadline.Token);
        var reply = new byte[size];
        await stream.ReadExactlyAsync(reply, deadline.Token);
        if (Get32(reply, 0) != command || Get32(reply, 4) != 1001)
            throw new InvalidDataException($"Clock command was rejected (response {Get32(reply, 0)}, status {Get32(reply, 4)}).");
        return reply;
    }

    private static int Get32(byte[] packet, int at) => BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(at));
    private static void Put32(byte[] packet, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(at), value);
}
