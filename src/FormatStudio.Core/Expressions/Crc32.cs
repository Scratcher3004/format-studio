namespace FormatStudio.Expressions;

/// <summary>The standard CRC-32 (IEEE 802.3, reflected, polynomial 0xEDB88320, initial value and final xor 0xFFFFFFFF) of <c>crc32()</c>.</summary>
public static class Crc32
{
    private static readonly uint[] Table = Build();

    private static uint[] Build()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[i] = value;
        }

        return table;
    }

    /// <summary>The checksum of <paramref name="data"/>; the checksum of the bytes of "123456789" is 0xCBF43926.</summary>
    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}
