namespace V380Cameras.Media;

internal static class VideoPackets
{
    public static byte[] ToSample(byte[] frame, bool hevc)
    {
        var data = NalUnits.AnnexBToAvcc(frame);
        // avc1 and hvc1 store parameter sets only in the sample description.
        int length = 0;
        for (int at = 0; at < data.Length;)
        {
            int size = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
            if (size > 0)
            {
                int type = hevc ? (data[at + 4] >> 1) & 63 : data[at + 4] & 31;
                if (!(hevc ? type is 32 or 33 or 34 : type is 7 or 8))
                {
                    Array.Copy(data, at, data, length, size + 4);
                    length += size + 4;
                }
            }
            at += size + 4;
        }
        Array.Resize(ref data, length);
        return data;
    }
}
