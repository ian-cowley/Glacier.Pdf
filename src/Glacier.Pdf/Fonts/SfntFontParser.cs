namespace Glacier.Pdf.Fonts;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

/// <summary>
/// Parsed representation of an SFNT (<c>.ttf</c> / <c>.otf</c>) font's metadata, metrics, cmap, and <c>post</c> glyph names.
/// </summary>
public sealed class ParsedFont
{
    public uint SfntVersion { get; init; }
    public string FamilyName { get; init; } = string.Empty;
    public string SubfamilyName { get; init; } = string.Empty;
    public ushort UnitsPerEm { get; init; } = 1000;
    public short Ascender { get; init; } = 800;
    public short Descender { get; init; } = -200;
    public short CapHeight { get; init; }
    public short XHeight { get; init; }
    public short IndexToLocFormat { get; init; }
    public ushort NumGlyphs { get; init; }
    public ushort NumberOfHMetrics { get; init; }
    public ushort[] AdvanceWidths { get; init; } = [];
    public short[] LeftSideBearings { get; init; } = [];
    public Dictionary<int, ushort> CodePointToGlyphId { get; } = [];
    public Dictionary<ushort, List<int>> GlyphIdToCodePoints { get; } = [];
    public Dictionary<ushort, string> GlyphNames { get; } = [];
    public Dictionary<string, byte[]> Tables { get; } = new(StringComparer.Ordinal);
    public byte[] SfntBytes { get; init; } = [];

    /// <summary>
    /// Gets the primary mapped Unicode code point for a glyph ID, or <see langword="null"/> if unmapped.
    /// </summary>
    public int? GetPrimaryCodePoint(ushort glyphId) =>
        GlyphIdToCodePoints.TryGetValue(glyphId, out var list) && list.Count > 0 ? list[0] : null;

    /// <summary>
    /// Gets the advance width for a glyph ID in font design units.
    /// </summary>
    public ushort GetAdvanceWidth(ushort glyphId)
    {
        if (AdvanceWidths.Length == 0)
        {
            return 0;
        }
        return glyphId < AdvanceWidths.Length ? AdvanceWidths[glyphId] : AdvanceWidths[^1];
    }
}

/// <summary>
/// Pure C# SFNT (<c>.ttf</c> / <c>.otf</c>) parser for <c>cmap</c>, <c>post</c>, <c>hmtx</c>, <c>head</c>,
/// <c>hhea</c>, <c>OS/2</c>, <c>maxp</c>, and <c>name</c> tables.
/// </summary>
public static class SfntFontParser
{
    private static readonly string[] MacStandardNames =
    [
        ".notdef", ".null", "nonmarkingreturn", "space", "exclam", "quotedbl", "numbersign", "dollar",
        "percent", "ampersand", "quotesingle", "parenleft", "parenright", "asterisk", "plus", "comma",
        "hyphen", "period", "slash", "zero", "one", "two", "three", "four",
        "five", "six", "seven", "eight", "nine", "colon", "semicolon", "less",
        "equal", "greater", "question", "at", "A", "B", "C", "D",
        "E", "F", "G", "H", "I", "J", "K", "L",
        "M", "N", "O", "P", "Q", "R", "S", "T",
        "U", "V", "W", "X", "Y", "Z", "bracketleft", "backslash",
        "bracketright", "asciicircum", "underscore", "grave", "a", "b", "c", "d",
        "e", "f", "g", "h", "i", "j", "k", "l",
        "m", "n", "o", "p", "q", "r", "s", "t",
        "u", "v", "w", "x", "y", "z", "braceleft", "bar",
        "braceright", "asciitilde", "Adieresis", "Aring", "Ccedilla", "Eacute", "Ntilde", "Odieresis",
        "Udieresis", "aacute", "agrave", "acircumflex", "adieresis", "atilde", "aring", "ccedilla",
        "eacute", "egrave", "ecircumflex", "edieresis", "iacute", "igrave", "icircumflex", "idieresis",
        "ntilde", "oacute", "ograve", "ocircumflex", "odieresis", "otilde", "uacute", "ugrave",
        "ucircumflex", "udieresis", "dagger", "degree", "cent", "sterling", "section", "bullet",
        "paragraph", "germandbls", "registered", "copyright", "trademark", "acute", "dieresis", "notequal",
        "AE", "Oslash", "infinity", "plusminus", "lessequal", "greaterequal", "yen", "mu",
        "partialdiff", "summation", "product", "pi", "integral", "ordfeminine", "ordmasculine", "Omega",
        "ae", "oslash", "questiondown", "exclamdown", "logicalnot", "radical", "florin", "approxequal",
        "Delta", "guillemotleft", "guillemotright", "ellipsis", "nonbreakingspace", "Agrave", "Atilde", "Otilde",
        "OE", "oe", "endash", "emdash", "quotedblleft", "quotedblright", "quoteleft", "quoteright",
        "divide", "lozenge", "ydieresis", "Ydieresis", "fraction", "currency", "guilsinglleft", "guilsinglright",
        "fi", "fl", "daggerdbl", "periodcentered", "quotesinglbase", "quotedblbase", "perthousand", "Acircumflex",
        "Ecircumflex", "Aacute", "Edieresis", "Egrave", "Iacute", "Icircumflex", "Idieresis", "Igrave",
        "Oacute", "Ocircumflex", "apple", "Ograve", "Uacute", "Ucircumflex", "Ugrave", "dotlessi",
        "circumflex", "tilde", "macron", "breve", "dotaccent", "ring", "cedilla", "hungarumlaut",
        "ogonek", "caron", "Lslash", "lslash", "Scaron", "scaron", "Zcaron", "zcaron",
        "brokenbar", "Eth", "eth", "Yacute", "yacute", "Thorn", "thorn", "minus",
        "multiply", "onesuperior", "twosuperior", "threesuperior", "onehalf", "onequarter", "threequarters", "franc",
        "Gbreve", "gbreve", "Idotaccent", "Scedilla", "scedilla", "Cacute", "cacute", "Ccaron",
        "ccaron", "dcroat"
    ];

    /// <summary>
    /// Parses a raw SFNT (<c>.ttf</c> or <c>.otf</c>) byte buffer into a <see cref="ParsedFont"/>.
    /// </summary>
    public static ParsedFont Parse(byte[] sfntBytes)
    {
        ArgumentNullException.ThrowIfNull(sfntBytes);
        if (sfntBytes.Length < 12)
        {
            throw new InvalidDataException("Font buffer too small to be a valid SFNT file.");
        }

        ReadOnlySpan<byte> span = sfntBytes;
        uint sfntVersion = SfntBinaryPrimitives.ReadUInt32(span, 0);
        if (sfntVersion is not (0x00010000u or 0x4F54544Fu or 0x74727565u))
        {
            throw new InvalidDataException($"Unsupported SFNT version 0x{sfntVersion:X8}.");
        }

        ushort numTables = SfntBinaryPrimitives.ReadUInt16(span, 4);
        if (12 + numTables * 16 > sfntBytes.Length)
        {
            throw new InvalidDataException("SFNT table directory exceeds buffer length.");
        }

        var tables = new Dictionary<string, byte[]>(numTables, StringComparer.Ordinal);
        for (int i = 0; i < numTables; i++)
        {
            int rec = 12 + i * 16;
            string tag = SfntBinaryPrimitives.ReadTag(span, rec);
            uint offsetU = SfntBinaryPrimitives.ReadUInt32(span, rec + 8);
            uint lengthU = SfntBinaryPrimitives.ReadUInt32(span, rec + 12);
            if ((ulong)offsetU + lengthU > (ulong)sfntBytes.Length)
            {
                continue;
            }

            int offset = (int)offsetU;
            int length = (int)lengthU;

            byte[] slice = new byte[length];
            Buffer.BlockCopy(sfntBytes, offset, slice, 0, length);
            tables[tag] = slice;
        }

        ushort unitsPerEm = 1000;
        short indexToLocFormat = 0;
        if (tables.TryGetValue("head", out byte[]? head) && head.Length >= 54)
        {
            unitsPerEm = SfntBinaryPrimitives.ReadUInt16(head, 18);
            if (unitsPerEm == 0) unitsPerEm = 1000;
            indexToLocFormat = SfntBinaryPrimitives.ReadInt16(head, 50);
        }

        short ascender = 800;
        short descender = -200;
        ushort numberOfHMetrics = 0;
        if (tables.TryGetValue("hhea", out byte[]? hhea) && hhea.Length >= 36)
        {
            ascender = SfntBinaryPrimitives.ReadInt16(hhea, 4);
            descender = SfntBinaryPrimitives.ReadInt16(hhea, 6);
            numberOfHMetrics = SfntBinaryPrimitives.ReadUInt16(hhea, 34);
        }

        ushort numGlyphs = 0;
        if (tables.TryGetValue("maxp", out byte[]? maxp) && maxp.Length >= 6)
        {
            numGlyphs = SfntBinaryPrimitives.ReadUInt16(maxp, 4);
        }

        short capHeight = 0;
        short xHeight = 0;
        if (tables.TryGetValue("OS/2", out byte[]? os2) && os2.Length >= 90)
        {
            ushort version = SfntBinaryPrimitives.ReadUInt16(os2, 0);
            if (version >= 2)
            {
                xHeight = SfntBinaryPrimitives.ReadInt16(os2, 86);
                capHeight = SfntBinaryPrimitives.ReadInt16(os2, 88);
            }
        }

        var (advanceWidths, lsbs) = ParseHmtx(tables.GetValueOrDefault("hmtx"), numGlyphs, numberOfHMetrics);
        var (familyName, subfamilyName) = ParseNameTable(tables.GetValueOrDefault("name"));

        var parsed = new ParsedFont
        {
            SfntVersion = sfntVersion,
            FamilyName = familyName,
            SubfamilyName = subfamilyName,
            UnitsPerEm = unitsPerEm,
            Ascender = ascender,
            Descender = descender,
            CapHeight = capHeight,
            XHeight = xHeight,
            IndexToLocFormat = indexToLocFormat,
            NumGlyphs = numGlyphs,
            NumberOfHMetrics = numberOfHMetrics,
            AdvanceWidths = advanceWidths,
            LeftSideBearings = lsbs,
            SfntBytes = sfntBytes,
        };

        foreach (var kv in tables)
        {
            parsed.Tables[kv.Key] = kv.Value;
        }

        if (tables.TryGetValue("cmap", out byte[]? cmap))
        {
            ParseCmap(cmap, parsed.CodePointToGlyphId, parsed.GlyphIdToCodePoints);
        }

        if (tables.TryGetValue("post", out byte[]? post))
        {
            ParsePost(post, numGlyphs, parsed.GlyphNames);
        }

        return parsed;
    }

    private static (ushort[] advanceWidths, short[] lsbs) ParseHmtx(byte[]? hmtx, ushort numGlyphs, ushort numberOfHMetrics)
    {
        if (hmtx is null || numGlyphs == 0 || numberOfHMetrics == 0)
        {
            return ([], []);
        }

        var advances = new ushort[numGlyphs];
        var lsbs = new short[numGlyphs];
        int metricsCount = Math.Min(numberOfHMetrics, numGlyphs);

        for (int i = 0; i < metricsCount && (i * 4 + 4) <= hmtx.Length; i++)
        {
            advances[i] = SfntBinaryPrimitives.ReadUInt16(hmtx, i * 4);
            lsbs[i] = SfntBinaryPrimitives.ReadInt16(hmtx, i * 4 + 2);
        }

        ushort lastAdv = metricsCount > 0 ? advances[metricsCount - 1] : (ushort)0;
        int lsbBase = numberOfHMetrics * 4;
        for (int i = metricsCount; i < numGlyphs; i++)
        {
            advances[i] = lastAdv;
            int off = lsbBase + (i - metricsCount) * 2;
            if (off + 2 <= hmtx.Length)
            {
                lsbs[i] = SfntBinaryPrimitives.ReadInt16(hmtx, off);
            }
        }

        return (advances, lsbs);
    }

    private static (string family, string subfamily) ParseNameTable(byte[]? nameTable)
    {
        if (nameTable is null || nameTable.Length < 6)
        {
            return (string.Empty, string.Empty);
        }

        ushort count = SfntBinaryPrimitives.ReadUInt16(nameTable, 2);
        ushort stringOffset = SfntBinaryPrimitives.ReadUInt16(nameTable, 4);
        string family = string.Empty;
        string subfamily = string.Empty;
        int bestFamilyPriority = -1;
        int bestSubPriority = -1;

        for (int i = 0; i < count && (6 + (i + 1) * 12) <= nameTable.Length; i++)
        {
            int rec = 6 + i * 12;
            ushort platformId = SfntBinaryPrimitives.ReadUInt16(nameTable, rec);
            ushort encodingId = SfntBinaryPrimitives.ReadUInt16(nameTable, rec + 2);
            ushort langId = SfntBinaryPrimitives.ReadUInt16(nameTable, rec + 4);
            ushort nameId = SfntBinaryPrimitives.ReadUInt16(nameTable, rec + 6);
            ushort len = SfntBinaryPrimitives.ReadUInt16(nameTable, rec + 8);
            ushort off = SfntBinaryPrimitives.ReadUInt16(nameTable, rec + 10);

            if (nameId is not (1 or 2 or 16 or 17))
            {
                continue;
            }

            int absOff = stringOffset + off;
            if (absOff + len > nameTable.Length || len == 0)
            {
                continue;
            }

            int priority = (platformId, encodingId, langId) switch
            {
                (3, 1, 0x0409) => 10,
                (3, _, _) => 8,
                (0, _, _) => 6,
                (1, 0, 0) => 4,
                _ => 1,
            };

            string decoded = platformId is 3 or 0
                ? Encoding.BigEndianUnicode.GetString(nameTable, absOff, len)
                : Encoding.Latin1.GetString(nameTable, absOff, len);

            if ((nameId == 1 || nameId == 16) && priority + (nameId == 16 ? 1 : 0) > bestFamilyPriority)
            {
                bestFamilyPriority = priority + (nameId == 16 ? 1 : 0);
                family = decoded.Trim();
            }
            else if ((nameId == 2 || nameId == 17) && priority + (nameId == 17 ? 1 : 0) > bestSubPriority)
            {
                bestSubPriority = priority + (nameId == 17 ? 1 : 0);
                subfamily = decoded.Trim();
            }
        }

        return (family, subfamily);
    }

    private static void ParseCmap(
        byte[] cmap,
        Dictionary<int, ushort> cpToGid,
        Dictionary<ushort, List<int>> gidToCps)
    {
        if (cmap.Length < 4)
        {
            return;
        }

        ushort numSubtables = SfntBinaryPrimitives.ReadUInt16(cmap, 2);
        var candidates = new List<(int priority, int offset, ushort format)>();

        for (int i = 0; i < numSubtables && (4 + (i + 1) * 8) <= cmap.Length; i++)
        {
            int rec = 4 + i * 8;
            ushort platformId = SfntBinaryPrimitives.ReadUInt16(cmap, rec);
            ushort encodingId = SfntBinaryPrimitives.ReadUInt16(cmap, rec + 2);
            uint subOffsetU = SfntBinaryPrimitives.ReadUInt32(cmap, rec + 4);
            if ((ulong)subOffsetU + 2 > (ulong)cmap.Length)
            {
                continue;
            }

            int subOffset = (int)subOffsetU;

            ushort format = SfntBinaryPrimitives.ReadUInt16(cmap, subOffset);
            int priority = (platformId, encodingId, format) switch
            {
                (3, 10, 12) => 100,
                (0, 4, 12) => 95,
                (0, 3, 12) => 90,
                (3, 1, 4) => 85,
                (0, 3, 4) => 80,
                (0, _, 4) => 75,
                (3, 0, 4) => 70,
                (1, 0, 0) => 40,
                (1, 0, 6) => 35,
                (_, _, 12) => 30,
                (_, _, 4) => 25,
                (_, _, 6) => 15,
                (_, _, 0) => 10,
                _ => 0,
            };

            if (priority > 0)
            {
                candidates.Add((priority, subOffset, format));
            }
        }

        foreach (var candidate in candidates.OrderByDescending(static c => c.priority))
        {
            var temp = new Dictionary<int, ushort>();
            switch (candidate.format)
            {
                case 12:
                    ParseCmapFormat12(cmap, candidate.offset, temp);
                    break;
                case 4:
                    ParseCmapFormat4(cmap, candidate.offset, temp);
                    break;
                case 6:
                    ParseCmapFormat6(cmap, candidate.offset, temp);
                    break;
                case 0:
                    ParseCmapFormat0(cmap, candidate.offset, temp);
                    break;
            }

            if (temp.Count > 0)
            {
                foreach (var (cp, gid) in temp)
                {
                    if (gid == 0)
                    {
                        continue;
                    }

                    cpToGid[cp] = gid;
                    if (!gidToCps.TryGetValue(gid, out var list))
                    {
                        list = [];
                        gidToCps[gid] = list;
                    }
                    if (!list.Contains(cp))
                    {
                        list.Add(cp);
                    }
                }
                break;
            }
        }
    }

    private static void ParseCmapFormat12(byte[] cmap, int offset, Dictionary<int, ushort> map)
    {
        if (offset + 16 > cmap.Length) return;
        uint numGroups = SfntBinaryPrimitives.ReadUInt32(cmap, offset + 12);
        int pos = offset + 16;

        for (uint i = 0; i < numGroups && pos + 12 <= cmap.Length; i++, pos += 12)
        {
            uint startCp = SfntBinaryPrimitives.ReadUInt32(cmap, pos);
            uint endCp = SfntBinaryPrimitives.ReadUInt32(cmap, pos + 4);
            uint startGid = SfntBinaryPrimitives.ReadUInt32(cmap, pos + 8);
            if (endCp < startCp || endCp > 0x10FFFF) continue;

            uint count = endCp - startCp + 1;
            if (count > 200_000) continue;

            for (uint k = 0; k < count; k++)
            {
                uint gid = startGid + k;
                if (gid > ushort.MaxValue) break;
                map[(int)(startCp + k)] = (ushort)gid;
            }
        }
    }

    private static void ParseCmapFormat4(byte[] cmap, int offset, Dictionary<int, ushort> map)
    {
        if (offset + 14 > cmap.Length) return;
        ushort segCountX2 = SfntBinaryPrimitives.ReadUInt16(cmap, offset + 6);
        int segCount = segCountX2 / 2;
        int endCodeOff = offset + 14;
        int startCodeOff = endCodeOff + segCountX2 + 2;
        int idDeltaOff = startCodeOff + segCountX2;
        int idRangeOff = idDeltaOff + segCountX2;

        if (idRangeOff + segCountX2 > cmap.Length) return;

        for (int i = 0; i < segCount; i++)
        {
            ushort endCode = SfntBinaryPrimitives.ReadUInt16(cmap, endCodeOff + i * 2);
            ushort startCode = SfntBinaryPrimitives.ReadUInt16(cmap, startCodeOff + i * 2);
            short idDelta = SfntBinaryPrimitives.ReadInt16(cmap, idDeltaOff + i * 2);
            ushort idRangeOffset = SfntBinaryPrimitives.ReadUInt16(cmap, idRangeOff + i * 2);

            if (startCode == 0xFFFF && endCode == 0xFFFF) break;

            for (int cp = startCode; cp <= endCode; cp++)
            {
                ushort gid;
                if (idRangeOffset == 0)
                {
                    gid = unchecked((ushort)(cp + idDelta));
                }
                else
                {
                    int glyphIndexAddr = idRangeOff + i * 2 + idRangeOffset + (cp - startCode) * 2;
                    if (glyphIndexAddr + 2 > cmap.Length) continue;
                    ushort glyphIndex = SfntBinaryPrimitives.ReadUInt16(cmap, glyphIndexAddr);
                    gid = glyphIndex == 0 ? (ushort)0 : unchecked((ushort)(glyphIndex + idDelta));
                }

                if (gid != 0)
                {
                    map[cp] = gid;
                }
            }
        }
    }

    private static void ParseCmapFormat6(byte[] cmap, int offset, Dictionary<int, ushort> map)
    {
        if (offset + 10 > cmap.Length) return;
        ushort firstCode = SfntBinaryPrimitives.ReadUInt16(cmap, offset + 6);
        ushort entryCount = SfntBinaryPrimitives.ReadUInt16(cmap, offset + 8);
        int pos = offset + 10;
        for (int i = 0; i < entryCount && pos + 2 <= cmap.Length; i++, pos += 2)
        {
            ushort gid = SfntBinaryPrimitives.ReadUInt16(cmap, pos);
            if (gid != 0)
            {
                map[firstCode + i] = gid;
            }
        }
    }

    private static void ParseCmapFormat0(byte[] cmap, int offset, Dictionary<int, ushort> map)
    {
        if (offset + 262 > cmap.Length) return;
        for (int cp = 0; cp < 256; cp++)
        {
            byte gid = cmap[offset + 6 + cp];
            if (gid != 0)
            {
                map[cp] = gid;
            }
        }
    }

    private static void ParsePost(byte[] post, ushort numGlyphs, Dictionary<ushort, string> glyphNames)
    {
        if (post.Length < 32) return;
        uint version = SfntBinaryPrimitives.ReadUInt32(post, 0);

        if (version == 0x00010000u)
        {
            int limit = Math.Min(MacStandardNames.Length, numGlyphs > 0 ? numGlyphs : MacStandardNames.Length);
            for (ushort gid = 0; gid < limit; gid++)
            {
                glyphNames[gid] = MacStandardNames[gid];
            }
            return;
        }

        if (version != 0x00020000u || post.Length < 34)
        {
            return;
        }

        ushort postNumGlyphs = SfntBinaryPrimitives.ReadUInt16(post, 32);
        int nameIndexOff = 34;
        int namesDataOff = nameIndexOff + postNumGlyphs * 2;
        if (namesDataOff > post.Length) return;

        var customNames = new List<string>();
        int cursor = namesDataOff;
        while (cursor < post.Length)
        {
            int len = post[cursor++];
            if (cursor + len > post.Length) break;
            customNames.Add(Encoding.ASCII.GetString(post, cursor, len));
            cursor += len;
        }

        for (ushort gid = 0; gid < postNumGlyphs; gid++)
        {
            ushort idx = SfntBinaryPrimitives.ReadUInt16(post, nameIndexOff + gid * 2);
            if (idx < MacStandardNames.Length)
            {
                glyphNames[gid] = MacStandardNames[idx];
            }
            else
            {
                int customIdx = idx - MacStandardNames.Length;
                if (customIdx < customNames.Count)
                {
                    glyphNames[gid] = customNames[customIdx];
                }
            }
        }
    }
}
