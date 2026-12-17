using System.Buffers.Binary;
using System.Text;

namespace V380Decoder.src;

// Cloud SD packet layouts: https://github.com/fleshmit/v380-SD-card-fetcher/blob/main/docs/PROTOCOL.md
internal static class RelayMedia
{
    internal static byte[] Request(uint command, uint deviceId, int port, uint ticket)
    {
        var packet = new byte[256];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, command);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(4), 1012);
        Encoding.ASCII.GetBytes($"{deviceId}.nvdvr.net", packet.AsSpan(8, 50));
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(58), (uint)port);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(62), deviceId);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(66), ticket);
        return packet;
    }
}
