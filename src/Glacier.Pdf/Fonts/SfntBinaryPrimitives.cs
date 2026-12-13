namespace Glacier.Pdf.Fonts;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

/// <summary>
/// Shared big-endian binary primitives and SFNT table checksum/assembly helpers.
/// </summary>
internal static class SfntBinaryPrimitives
{
    public static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));

    public static short ReadInt16(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadInt16BigEndian(data.Slice(offset, 2));

    public static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));

    public static int ReadInt32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset, 4));

    public static void WriteUInt16(Span<byte> dest, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16BigEndian(dest.Slice(offset, 2), value);

    public static void WriteInt16(Span<byte> dest, int offset, short value) =>
        BinaryPrimitives.WriteInt16BigEndian(dest.Slice(offset, 2), value);

    public static void WriteUInt32(Span<byte> dest, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(offset, 4), value);

    public static string ReadTag(ReadOnlySpan<byte> data, int offset) =>
        Encoding.ASCII.GetString(data.Slice(offset, 4));

    public static uint ComputeTableChecksum(ReadOnlySpan<byte> tableBytes)
    {
        uint sum = 0;
        int fullWords = tableBytes.Length / 4;
        for (int i = 0; i < fullWords; i++)
        {
            sum += BinaryPrimitives.ReadUInt32BigEndian(tableBytes.Slice(i * 4, 4));
        }

        int remainder = tableBytes.Length & 3;
        if (remainder > 0)
        {
            Span<byte> tail = stackalloc byte[4];
            tail.Clear();
            tableBytes.Slice(fullWords * 4, remainder).CopyTo(tail);
            sum += BinaryPrimitives.ReadUInt32BigEndian(tail);
        }

        return sum;
    }

    public static (ushort searchRange, ushort entrySelector, ushort rangeShift) ComputeSearchParams(int numTables)
    {
        int maxPower2 = 1;
        ushort entrySelector = 0;
        while ((maxPower2 << 1) <= numTables)
        {
            maxPower2 <<= 1;
            entrySelector++;
        }

        ushort searchRange = (ushort)(maxPower2 * 16);
        ushort rangeShift = (ushort)(numTables * 16 - searchRange);
        return (searchRange, entrySelector, rangeShift);
    }

    public static byte[] BuildSfnt(uint sfntVersion, IReadOnlyDictionary<string, byte[]> tables)
    {
        var sortedTags = tables.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
        int numTables = sortedTags.Length;
        int headerSize = 12 + numTables * 16;

        int totalSize = headerSize;
        foreach (string tag in sortedTags)
        {
            int len = tables[tag].Length;
            totalSize += (len + 3) & ~3;
        }

        byte[] result = new byte[totalSize];
        Span<byte> span = result;

        WriteUInt32(span, 0, sfntVersion);
        WriteUInt16(span, 4, (ushort)numTables);
        var (searchRange, entrySelector, rangeShift) = ComputeSearchParams(numTables);
        WriteUInt16(span, 6, searchRange);
        WriteUInt16(span, 8, entrySelector);
        WriteUInt16(span, 10, rangeShift);

        int headOffset = -1;
        int currentOffset = headerSize;

        for (int i = 0; i < numTables; i++)
        {
            string tag = sortedTags[i];
            byte[] rawTable = tables[tag];
            byte[] tableData = (byte[])rawTable.Clone();

            if (tag == "head" && tableData.Length >= 12)
            {
                Array.Clear(tableData, 8, 4);
                headOffset = currentOffset;
            }

            uint checksum = ComputeTableChecksum(tableData);
            Buffer.BlockCopy(tableData, 0, result, currentOffset, tableData.Length);

            int recOffset = 12 + i * 16;
            Encoding.ASCII.GetBytes(tag.PadRight(4).AsSpan(0, 4), span.Slice(recOffset, 4));
            WriteUInt32(span, recOffset + 4, checksum);
            WriteUInt32(span, recOffset + 8, (uint)currentOffset);
            WriteUInt32(span, recOffset + 12, (uint)tableData.Length);

            currentOffset += (tableData.Length + 3) & ~3;
        }

        if (headOffset >= 0)
        {
            uint wholeChecksum = ComputeTableChecksum(result);
            uint checkSumAdjustment = unchecked(0xB1B0AFBAu - wholeChecksum);
            WriteUInt32(span, headOffset + 8, checkSumAdjustment);
        }

        return result;
    }
}
