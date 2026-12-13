namespace Glacier.Pdf.Tests.Fixtures;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Glacier.Graphics.Text;
using Glacier.Pdf.Fonts;

internal enum TestPostTableMode
{
    Strip,
    Preserve,
    Inconsistent
}

/// <summary>
/// Test-only generator that remaps an SFNT font's <c>cmap</c> into Private Use Area code points
/// while preserving glyph outlines unchanged.
/// </summary>
internal static class TestFontFixtureGenerator
{
    public static Dictionary<int, int> CreateDeterministicRemap(
        ParsedFont parsed,
        IEnumerable<int> sourceCharacters,
        int seed = 1337)
    {
        var rng = new Random(seed);
        var uniqueSource = sourceCharacters
            .Where(cp => parsed.CodePointToGlyphId.ContainsKey(cp))
            .Distinct()
            .ToList();

        var puaPool = Enumerable.Range(0xE100, 0x0EF0).ToList();
        for (int i = puaPool.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (puaPool[i], puaPool[j]) = (puaPool[j], puaPool[i]);
        }

        var map = new Dictionary<int, int>(uniqueSource.Count);
        for (int i = 0; i < uniqueSource.Count; i++)
        {
            map[uniqueSource[i]] = puaPool[i];
        }

        return map;
    }

    public static byte[] RemapFont(
        byte[] sfntBytes,
        IReadOnlyDictionary<int, int> originalToRemappedCodePoint,
        TestPostTableMode postMode = TestPostTableMode.Strip,
        string familyName = "Test-Remapped")
    {
        byte[] normalized = WoffDecoder.NormalizeToSfnt(sfntBytes);
        ParsedFont parsed = SfntFontParser.Parse(normalized);

        var remappedCpToGid = new Dictionary<int, ushort>();
        foreach (var (origCp, remappedCp) in originalToRemappedCodePoint)
        {
            if (parsed.CodePointToGlyphId.TryGetValue(origCp, out ushort gid) && gid != 0)
            {
                remappedCpToGid[remappedCp] = gid;
            }
        }

        var tables = new Dictionary<string, byte[]>(parsed.Tables, StringComparer.Ordinal)
        {
            ["cmap"] = BuildCmap(remappedCpToGid),
            ["name"] = BuildSimpleNameTable(familyName, "Regular"),
        };

        if (postMode == TestPostTableMode.Strip)
        {
            tables["post"] = BuildStrippedPost(parsed.Tables.GetValueOrDefault("post"));
        }
        else if (postMode == TestPostTableMode.Inconsistent)
        {
            tables["post"] = BuildInconsistentPost(parsed.Tables.GetValueOrDefault("post"), parsed.NumGlyphs, remappedCpToGid);
        }

        return SfntBinaryPrimitives.BuildSfnt(parsed.SfntVersion, tables);
    }

    public static byte[] BuildCmap(IReadOnlyDictionary<int, ushort> cpToGid)
    {
        byte[] fmt4 = BuildCmapFormat4(cpToGid);
        byte[] fmt12 = BuildCmapFormat12(cpToGid);

        int headerSize = 4 + 2 * 8;
        int fmt4Off = headerSize;
        int fmt12Off = headerSize + fmt4.Length;

        byte[] cmap = new byte[fmt12Off + fmt12.Length];
        SfntBinaryPrimitives.WriteUInt16(cmap, 0, 0);
        SfntBinaryPrimitives.WriteUInt16(cmap, 2, 2);

        SfntBinaryPrimitives.WriteUInt16(cmap, 4, 3);
        SfntBinaryPrimitives.WriteUInt16(cmap, 6, 1);
        SfntBinaryPrimitives.WriteUInt32(cmap, 8, (uint)fmt4Off);

        SfntBinaryPrimitives.WriteUInt16(cmap, 12, 3);
        SfntBinaryPrimitives.WriteUInt16(cmap, 14, 10);
        SfntBinaryPrimitives.WriteUInt32(cmap, 16, (uint)fmt12Off);

        Buffer.BlockCopy(fmt4, 0, cmap, fmt4Off, fmt4.Length);
        Buffer.BlockCopy(fmt12, 0, cmap, fmt12Off, fmt12.Length);
        return cmap;
    }

    private static byte[] BuildCmapFormat4(IReadOnlyDictionary<int, ushort> cpToGid)
    {
        var bmpPairs = cpToGid
            .Where(static kv => kv.Key is >= 0 and <= 0xFFFE)
            .OrderBy(static kv => kv.Key)
            .ToList();

        var segments = new List<(ushort start, ushort end, short delta)>();
        int idx = 0;
        while (idx < bmpPairs.Count)
        {
            int startCp = bmpPairs[idx].Key;
            ushort startGid = bmpPairs[idx].Value;
            short delta = unchecked((short)(startGid - startCp));
            int endCp = startCp;
            idx++;

            while (idx < bmpPairs.Count &&
                   bmpPairs[idx].Key == endCp + 1 &&
                   unchecked((short)(bmpPairs[idx].Value - bmpPairs[idx].Key)) == delta)
            {
                endCp = bmpPairs[idx].Key;
                idx++;
            }

            segments.Add(((ushort)startCp, (ushort)endCp, delta));
        }
        segments.Add((0xFFFF, 0xFFFF, 1));

        int segCount = segments.Count;
        int segCountX2 = segCount * 2;
        int totalLength = 16 + segCount * 8;
        byte[] buf = new byte[totalLength];

        SfntBinaryPrimitives.WriteUInt16(buf, 0, 4);
        SfntBinaryPrimitives.WriteUInt16(buf, 2, (ushort)totalLength);
        SfntBinaryPrimitives.WriteUInt16(buf, 4, 0);
        SfntBinaryPrimitives.WriteUInt16(buf, 6, (ushort)segCountX2);

        int maxPow2 = 1;
        ushort entrySelector = 0;
        while ((maxPow2 << 1) <= segCount)
        {
            maxPow2 <<= 1;
            entrySelector++;
        }
        ushort searchRange = (ushort)(maxPow2 * 2);
        ushort rangeShift = (ushort)(segCountX2 - searchRange);

        SfntBinaryPrimitives.WriteUInt16(buf, 8, searchRange);
        SfntBinaryPrimitives.WriteUInt16(buf, 10, entrySelector);
        SfntBinaryPrimitives.WriteUInt16(buf, 12, rangeShift);

        int endOff = 14;
        int startOff = endOff + segCountX2 + 2;
        int deltaOff = startOff + segCountX2;
        int rangeOff = deltaOff + segCountX2;

        for (int i = 0; i < segCount; i++)
        {
            SfntBinaryPrimitives.WriteUInt16(buf, endOff + i * 2, segments[i].end);
            SfntBinaryPrimitives.WriteUInt16(buf, startOff + i * 2, segments[i].start);
            SfntBinaryPrimitives.WriteInt16(buf, deltaOff + i * 2, segments[i].delta);
            SfntBinaryPrimitives.WriteUInt16(buf, rangeOff + i * 2, 0);
        }

        return buf;
    }

    private static byte[] BuildCmapFormat12(IReadOnlyDictionary<int, ushort> cpToGid)
    {
        var sorted = cpToGid.OrderBy(static kv => kv.Key).ToList();
        var groups = new List<(uint start, uint end, uint startGid)>();

        int i = 0;
        while (i < sorted.Count)
        {
            uint startCp = (uint)sorted[i].Key;
            uint startGid = sorted[i].Value;
            uint endCp = startCp;
            uint expectedNextGid = startGid + 1;
            i++;

            while (i < sorted.Count &&
                   sorted[i].Key == endCp + 1 &&
                   sorted[i].Value == expectedNextGid)
            {
                endCp++;
                expectedNextGid++;
                i++;
            }

            groups.Add((startCp, endCp, startGid));
        }

        int totalLen = 16 + groups.Count * 12;
        byte[] buf = new byte[totalLen];
        SfntBinaryPrimitives.WriteUInt16(buf, 0, 12);
        SfntBinaryPrimitives.WriteUInt16(buf, 2, 0);
        SfntBinaryPrimitives.WriteUInt32(buf, 4, (uint)totalLen);
        SfntBinaryPrimitives.WriteUInt32(buf, 8, 0);
        SfntBinaryPrimitives.WriteUInt32(buf, 12, (uint)groups.Count);

        for (int g = 0; g < groups.Count; g++)
        {
            int pos = 16 + g * 12;
            SfntBinaryPrimitives.WriteUInt32(buf, pos, groups[g].start);
            SfntBinaryPrimitives.WriteUInt32(buf, pos + 4, groups[g].end);
            SfntBinaryPrimitives.WriteUInt32(buf, pos + 8, groups[g].startGid);
        }

        return buf;
    }

    private static byte[] BuildStrippedPost(byte[]? originalPost)
    {
        byte[] post = new byte[32];
        if (originalPost is not null && originalPost.Length >= 32)
        {
            Buffer.BlockCopy(originalPost, 0, post, 0, 32);
        }
        SfntBinaryPrimitives.WriteUInt32(post, 0, 0x00030000u);
        return post;
    }

    private static byte[] BuildInconsistentPost(
        byte[]? originalPost,
        ushort numGlyphs,
        Dictionary<int, ushort> remappedCpToGid)
    {
        using var ms = new MemoryStream();
        byte[] header = new byte[32];
        if (originalPost is not null && originalPost.Length >= 32)
        {
            Buffer.BlockCopy(originalPost, 0, header, 0, 32);
        }
        SfntBinaryPrimitives.WriteUInt32(header, 0, 0x00020000u);
        ms.Write(header);

        Span<byte> u16 = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(u16, numGlyphs);
        ms.Write(u16);

        var mappedGids = new HashSet<ushort>(remappedCpToGid.Values);
        for (ushort gid = 0; gid < numGlyphs; gid++)
        {
            ushort wrongIdx = 0;
            if (mappedGids.Contains(gid))
            {
                wrongIdx = (ushort)(36 + ((gid * 17 + 13) % 58));
            }
            BinaryPrimitives.WriteUInt16BigEndian(u16, wrongIdx);
            ms.Write(u16);
        }

        return ms.ToArray();
    }

    private static byte[] BuildSimpleNameTable(string family, string subfamily)
    {
        var records = new (ushort nameId, string value)[]
        {
            (1, family),
            (2, subfamily),
            (4, $"{family} {subfamily}"),
            (6, family.Replace(" ", string.Empty)),
        };

        using var strings = new MemoryStream();
        var encodedRecs = new List<(ushort nameId, ushort len, ushort off)>();

        foreach (var (nameId, value) in records)
        {
            byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(value);
            encodedRecs.Add((nameId, (ushort)utf16.Length, (ushort)strings.Position));
            strings.Write(utf16);
        }

        int stringStorageOff = 6 + encodedRecs.Count * 12;
        byte[] table = new byte[stringStorageOff + strings.Length];
        SfntBinaryPrimitives.WriteUInt16(table, 0, 0);
        SfntBinaryPrimitives.WriteUInt16(table, 2, (ushort)encodedRecs.Count);
        SfntBinaryPrimitives.WriteUInt16(table, 4, (ushort)stringStorageOff);

        for (int i = 0; i < encodedRecs.Count; i++)
        {
            int pos = 6 + i * 12;
            SfntBinaryPrimitives.WriteUInt16(table, pos, 3);
            SfntBinaryPrimitives.WriteUInt16(table, pos + 2, 1);
            SfntBinaryPrimitives.WriteUInt16(table, pos + 4, 0x0409);
            SfntBinaryPrimitives.WriteUInt16(table, pos + 6, encodedRecs[i].nameId);
            SfntBinaryPrimitives.WriteUInt16(table, pos + 8, encodedRecs[i].len);
            SfntBinaryPrimitives.WriteUInt16(table, pos + 10, encodedRecs[i].off);
        }

        byte[] strBytes = strings.ToArray();
        Buffer.BlockCopy(strBytes, 0, table, stringStorageOff, strBytes.Length);
        return table;
    }
}
