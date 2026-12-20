namespace Glacier.Pdf.Documents;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

internal static class PdfLimits
{
    public const long MaxDecompressedBytes = 64L * 1024 * 1024;
    public const long MaxExpansionRatio = 100L;
    public const long MinExpansionAllowanceBytes = 1024L * 1024;
    public const int MaxFilterChainDepth = 4;
    public const int MaxNestingDepth = 64;
    public const int MaxPages = 10_000;
    public const int MaxFormDepth = 16;
    public const int MaxFormInvocations = 1_000;
    public const int MaxXRefHops = 64;
    public const int MaxObjStmEntries = 100_000;
    public const int MaxCMapEntries = 100_000;
    public const int MaxPredictorColumns = 1_000_000;
    public const int MaxPredictorColors = 16;
    public const long MaxLocalFileBytes = 16L * 1024 * 1024;
    public const long MaxCssBytes = 4L * 1024 * 1024;
    public const int MaxBase64Chars = 24 * 1024 * 1024;
    public const long MaxBase64DecodedBytes = 16L * 1024 * 1024;
}

internal abstract record PdfObject;
internal sealed record PdfNull : PdfObject { public static readonly PdfNull Instance = new(); }
internal sealed record PdfBool(bool Value) : PdfObject;
internal sealed record PdfNumber(double Value) : PdfObject
{
    public int AsInt => double.IsFinite(Value)
        ? (int)Math.Clamp(Math.Round(Value), int.MinValue, int.MaxValue)
        : 0;
}
internal sealed record PdfName(string Name) : PdfObject;
internal sealed record PdfBytes(byte[] Bytes, bool IsHex) : PdfObject;
internal sealed record PdfRef(int ObjectNumber, int Generation) : PdfObject;
internal sealed record PdfArray(List<PdfObject> Items) : PdfObject;
internal sealed record PdfDict(Dictionary<string, PdfObject> Entries) : PdfObject
{
    public bool TryGet(string key, out PdfObject value) => Entries.TryGetValue(key, out value!);
    public PdfObject? GetOrDefault(string key) => Entries.TryGetValue(key, out var v) ? v : null;
}
internal sealed record PdfStream(PdfDict Dict, byte[] RawData) : PdfObject;
internal sealed record PdfOperator(string Op) : PdfObject;

/// <summary>
/// Pure C# low-level PDF object graph, xref/ObjStm, stream filter, and <c>/ToUnicode</c> CMap parser.
/// </summary>
internal sealed class PdfDocumentParser
{
    private readonly byte[] _pdf;
    private readonly Dictionary<int, XRefEntry> _xref = [];
    private readonly Dictionary<int, PdfObject> _objectCache = [];
    private readonly Dictionary<int, Dictionary<int, PdfObject>> _objStmCache = [];
    private long _totalDecompressedBytes;

    public PdfDict Trailer { get; private set; } = new([]);

    private PdfDocumentParser(byte[] pdfBytes)
    {
        _pdf = pdfBytes;
    }

    public static PdfDocumentParser Open(byte[] pdfBytes)
    {
        var reader = new PdfDocumentParser(pdfBytes);
        reader.LoadXRef();
        return reader;
    }

    public PdfObject Resolve(PdfObject? obj, int depth = 0)
    {
        if (obj is null) return PdfNull.Instance;
        if (depth > 24) return PdfNull.Instance;
        if (obj is not PdfRef r) return obj;

        if (_objectCache.TryGetValue(r.ObjectNumber, out PdfObject? cached))
        {
            return cached;
        }

        if (!_xref.TryGetValue(r.ObjectNumber, out XRefEntry entry))
        {
            return PdfNull.Instance;
        }

        PdfObject loaded = entry.IsCompressed
            ? LoadFromObjectStream(entry.StreamObjNum, r.ObjectNumber)
            : ReadIndirectObjectAt(entry.Offset);

        _objectCache[r.ObjectNumber] = loaded;
        return loaded is PdfRef ? Resolve(loaded, depth + 1) : loaded;
    }

    public PdfDict? ResolveDict(PdfObject? obj) => Resolve(obj) as PdfDict;
    public PdfStream? ResolveStream(PdfObject? obj) => Resolve(obj) as PdfStream;
    public PdfArray? ResolveArray(PdfObject? obj) => Resolve(obj) as PdfArray;
    public string? ResolveName(PdfObject? obj) => (Resolve(obj) as PdfName)?.Name;

    public byte[] DecodeStream(PdfStream stream)
    {
        byte[] data = stream.RawData;
        PdfObject filterObj = Resolve(stream.Dict.GetOrDefault("Filter"));
        PdfObject parmsObj = Resolve(stream.Dict.GetOrDefault("DecodeParms"));

        var filters = new List<string>();
        if (filterObj is PdfName single)
        {
            filters.Add(single.Name);
        }
        else if (filterObj is PdfArray arr)
        {
            if (arr.Items.Count > PdfLimits.MaxFilterChainDepth)
            {
                throw new InvalidDataException($"PDF filter chain length {arr.Items.Count} exceeds maximum of {PdfLimits.MaxFilterChainDepth}.");
            }
            foreach (var item in arr.Items)
            {
                if (Resolve(item) is PdfName fn) filters.Add(fn.Name);
            }
        }

        var parmsList = new List<PdfDict?>();
        if (parmsObj is PdfDict d)
        {
            parmsList.Add(d);
        }
        else if (parmsObj is PdfArray pa)
        {
            int parmsCount = Math.Min(pa.Items.Count, PdfLimits.MaxFilterChainDepth);
            for (int p = 0; p < parmsCount; p++)
            {
                parmsList.Add(ResolveDict(pa.Items[p]));
            }
        }

        for (int i = 0; i < filters.Count; i++)
        {
            long remaining = PdfLimits.MaxDecompressedBytes - _totalDecompressedBytes;
            if (remaining <= 0)
            {
                throw new InvalidDataException("PDF document exceeded cumulative decompressed byte limit.");
            }

            long ratioCap = data.Length == 0
                ? PdfLimits.MinExpansionAllowanceBytes
                : (data.Length > PdfLimits.MaxDecompressedBytes / PdfLimits.MaxExpansionRatio
                    ? PdfLimits.MaxDecompressedBytes
                    : Math.Max(PdfLimits.MinExpansionAllowanceBytes, (long)data.Length * PdfLimits.MaxExpansionRatio));
            long stageMax = Math.Min(remaining, ratioCap);

            PdfDict? parms = i < parmsList.Count ? parmsList[i] : null;
            data = filters[i] switch
            {
                "FlateDecode" or "Fl" => ApplyPredictor(DecompressFlate(data, stageMax), parms, stageMax),
                "ASCIIHexDecode" or "AHx" => DecodeAsciiHex(data, remaining),
                "ASCII85Decode" or "A85" => DecodeAscii85(data, remaining),
                _ => data,
            };

            _totalDecompressedBytes = checked(_totalDecompressedBytes + data.Length);
            if (_totalDecompressedBytes > PdfLimits.MaxDecompressedBytes)
            {
                throw new InvalidDataException("PDF document exceeded cumulative decompressed byte limit.");
            }
        }

        return data;
    }

    private void LoadXRef()
    {
        int startXref = FindStartXRef();
        if (startXref >= 0 && startXref < _pdf.Length)
        {
            var visitedOffsets = new HashSet<int>();
            int hops = 0;
            int offset = startXref;
            while (offset >= 0 && offset < _pdf.Length && hops < PdfLimits.MaxXRefHops && visitedOffsets.Add(offset))
            {
                offset = ParseXRefAt(offset, visitedOffsets, ref hops);
            }
        }

        if (_xref.Count == 0 || !Trailer.Entries.ContainsKey("Root"))
        {
            ScanFallbackObjects();
        }
    }

    private int FindStartXRef()
    {
        int searchStart = Math.Max(0, _pdf.Length - 2048);
        string tail = Encoding.Latin1.GetString(_pdf, searchStart, _pdf.Length - searchStart);
        int idx = tail.LastIndexOf("startxref", StringComparison.Ordinal);
        if (idx < 0) return -1;

        int pos = searchStart + idx + "startxref".Length;
        SkipWhitespace(ref pos);
        string numStr = ReadTokenString(ref pos);
        return int.TryParse(numStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int offset) ? offset : -1;
    }

    private int ParseXRefAt(int offset, HashSet<int> visitedOffsets, ref int hops)
    {
        if (hops++ >= PdfLimits.MaxXRefHops || offset < 0 || offset >= _pdf.Length) return -1;
        int pos = offset;
        SkipWhitespace(ref pos);
        if (pos + 4 <= _pdf.Length && MatchAscii(pos, "xref"))
        {
            pos += 4;
            while (pos < _pdf.Length)
            {
                SkipWhitespace(ref pos);
                if (MatchAscii(pos, "trailer"))
                {
                    pos += 7;
                    SkipWhitespace(ref pos);
                    if (ReadObject(ref pos) is PdfDict trailerDict)
                    {
                        MergeTrailer(trailerDict);
                        if (trailerDict.TryGet("XRefStm", out var stmObj) && stmObj is PdfNumber stmNum)
                        {
                            int stmOff = stmNum.AsInt;
                            if (stmOff >= 0 && stmOff < _pdf.Length && visitedOffsets.Add(stmOff))
                            {
                                ParseXRefAt(stmOff, visitedOffsets, ref hops);
                            }
                        }
                        return trailerDict.TryGet("Prev", out var prevObj) && prevObj is PdfNumber prevNum
                            ? prevNum.AsInt
                            : -1;
                    }
                    break;
                }

                string startTok = ReadTokenString(ref pos);
                string countTok = ReadTokenString(ref pos);
                if (!int.TryParse(startTok, NumberStyles.Integer, CultureInfo.InvariantCulture, out int startObj) ||
                    !int.TryParse(countTok, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) ||
                    count < 0)
                {
                    break;
                }

                SkipWhitespace(ref pos);
                for (int i = 0; i < count && pos <= _pdf.Length - 18; i++)
                {
                    int lineStart = pos;
                    while (pos < _pdf.Length && _pdf[pos] is not ((byte)'\r' or (byte)'\n')) pos++;
                    string line = Encoding.ASCII.GetString(_pdf, lineStart, pos - lineStart).Trim();
                    while (pos < _pdf.Length && _pdf[pos] is (byte)'\r' or (byte)'\n') pos++;

                    string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && parts[2] == "n" &&
                        int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int objOff))
                    {
                        _xref.TryAdd(startObj + i, new XRefEntry(false, objOff, 0));
                    }
                }
            }
            return -1;
        }

        PdfObject obj = ReadIndirectObjectAt(offset);
        if (obj is PdfStream xrefStream)
        {
            MergeTrailer(xrefStream.Dict);
            ParseXRefStream(xrefStream);
            return xrefStream.Dict.TryGet("Prev", out var prevObj) && prevObj is PdfNumber prevNum
                ? prevNum.AsInt
                : -1;
        }

        return -1;
    }

    private void MergeTrailer(PdfDict dict)
    {
        foreach (var (k, v) in dict.Entries)
        {
            Trailer.Entries.TryAdd(k, v);
        }
    }

    private void ParseXRefStream(PdfStream xrefStream)
    {
        byte[] data = DecodeStream(xrefStream);
        if (xrefStream.Dict.GetOrDefault("W") is not PdfArray wArr || wArr.Items.Count < 3)
        {
            return;
        }

        if (wArr.Items[0] is not PdfNumber w0Num ||
            wArr.Items[1] is not PdfNumber w1Num ||
            wArr.Items[2] is not PdfNumber w2Num)
        {
            return;
        }

        int w0 = w0Num.AsInt;
        int w1 = w1Num.AsInt;
        int w2 = w2Num.AsInt;
        if (w0 is < 0 or > 8 || w1 is < 0 or > 8 || w2 is < 0 or > 8) return;
        int stride = w0 + w1 + w2;
        if (stride <= 0) return;

        int size = xrefStream.Dict.TryGet("Size", out var sObj) && sObj is PdfNumber sNum ? sNum.AsInt : 0;
        var ranges = new List<(int start, int count)>();
        if (xrefStream.Dict.GetOrDefault("Index") is PdfArray idxArr)
        {
            for (int i = 0; i + 1 < idxArr.Items.Count; i += 2)
            {
                if (idxArr.Items[i] is PdfNumber startNum && idxArr.Items[i + 1] is PdfNumber countNum && countNum.AsInt > 0)
                {
                    ranges.Add((startNum.AsInt, countNum.AsInt));
                }
            }
        }
        else if (size > 0)
        {
            ranges.Add((0, size));
        }

        int pos = 0;
        foreach (var (start, count) in ranges)
        {
            for (int i = 0; i < count && pos <= data.Length - stride; i++)
            {
                int type = w0 == 0 ? 1 : (int)ReadBigEndianInt(data, pos, w0);
                long field1 = ReadBigEndianInt(data, pos + w0, w1);
                pos += stride;

                if (type == 1 && field1 is >= 0 and <= int.MaxValue)
                {
                    _xref.TryAdd(start + i, new XRefEntry(false, (int)field1, 0));
                }
                else if (type == 2 && field1 is >= 0 and <= int.MaxValue)
                {
                    _xref.TryAdd(start + i, new XRefEntry(true, 0, (int)field1));
                }
            }
        }
    }

    private PdfObject LoadFromObjectStream(int streamObjNum, int targetObjNum)
    {
        if (!_objStmCache.TryGetValue(streamObjNum, out var map))
        {
            map = [];
            _objStmCache[streamObjNum] = map;

            if (Resolve(new PdfRef(streamObjNum, 0)) is PdfStream stm)
            {
                byte[] decoded = DecodeStream(stm);
                int n = stm.Dict.TryGet("N", out var nObj) && nObj is PdfNumber nNum ? nNum.AsInt : 0;
                int first = stm.Dict.TryGet("First", out var fObj) && fObj is PdfNumber fNum ? fNum.AsInt : 0;
                if (n < 0 || n > PdfLimits.MaxObjStmEntries)
                {
                    throw new InvalidDataException($"PDF object stream /N value {n} is outside valid bounds.");
                }
                if (first < 0 || first > decoded.Length)
                {
                    return PdfNull.Instance;
                }

                var headerReader = new PdfBufferParser(decoded);
                var offsets = new List<(int objNum, int relOffset)>(Math.Min(n, Math.Max(0, decoded.Length / 4)));
                int pos = 0;
                for (int i = 0; i < n && pos < decoded.Length; i++)
                {
                    if (headerReader.ReadObject(ref pos) is PdfNumber on &&
                        headerReader.ReadObject(ref pos) is PdfNumber ro)
                    {
                        offsets.Add((on.AsInt, ro.AsInt));
                    }
                    else
                    {
                        break;
                    }
                }

                foreach (var (objNum, relOffset) in offsets)
                {
                    long absL = (long)first + relOffset;
                    if (absL >= 0 && absL < decoded.Length)
                    {
                        int abs = (int)absL;
                        map[objNum] = headerReader.ReadObject(ref abs);
                    }
                }
            }
        }

        return map.TryGetValue(targetObjNum, out PdfObject? found) ? found : PdfNull.Instance;
    }

    private void ScanFallbackObjects()
    {
        string text = Encoding.Latin1.GetString(_pdf);
        int idx = 0;
        while ((idx = text.IndexOf(" obj", idx, StringComparison.Ordinal)) >= 0)
        {
            int lineStart = idx;
            while (lineStart > 0 && text[lineStart - 1] is not ('\r' or '\n'))
            {
                lineStart--;
            }

            string header = text[lineStart..idx].Trim();
            string[] parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && int.TryParse(parts[0], out int objNum) && int.TryParse(parts[1], out int gen))
            {
                _xref.TryAdd(objNum, new XRefEntry(false, lineStart, 0));
                if (!Trailer.Entries.ContainsKey("Root"))
                {
                    var obj = ReadIndirectObjectAt(lineStart);
                    if (obj is PdfDict d && ResolveName(d.GetOrDefault("Type")) == "Catalog")
                    {
                        Trailer.Entries["Root"] = new PdfRef(objNum, gen);
                    }
                }
            }
            idx += 4;
        }
    }

    private PdfObject ReadIndirectObjectAt(int offset)
    {
        if (offset < 0 || offset >= _pdf.Length) return PdfNull.Instance;
        var parser = new PdfBufferParser(_pdf);
        int pos = offset;
        _ = parser.ReadObject(ref pos);
        _ = parser.ReadObject(ref pos);
        parser.SkipWhitespaceAndComments(ref pos);
        if (pos + 3 <= _pdf.Length && _pdf[pos] == 'o' && _pdf[pos + 1] == 'b' && _pdf[pos + 2] == 'j')
        {
            pos += 3;
        }

        PdfObject value = parser.ReadObject(ref pos);
        if (value is PdfDict dict)
        {
            parser.SkipWhitespaceAndComments(ref pos);
            if (pos <= _pdf.Length - 6 && _pdf.AsSpan(pos, 6).SequenceEqual("stream"u8))
            {
                pos += 6;
                if (pos < _pdf.Length && _pdf[pos] == '\r') pos++;
                if (pos < _pdf.Length && _pdf[pos] == '\n') pos++;

                int streamLen = -1;
                if (dict.TryGet("Length", out PdfObject lenObj))
                {
                    if (lenObj is PdfNumber ln)
                    {
                        streamLen = ln.AsInt;
                    }
                    else if (lenObj is PdfRef lenRef && lenRef.ObjectNumber > 0)
                    {
                        if (_xref.TryGetValue(lenRef.ObjectNumber, out var entry) && !entry.IsCompressed)
                        {
                            var lenParser = new PdfBufferParser(_pdf);
                            int lp = entry.Offset;
                            _ = lenParser.ReadObject(ref lp);
                            _ = lenParser.ReadObject(ref lp);
                            lenParser.SkipWhitespaceAndComments(ref lp);
                            if (MatchAscii(lp, "obj")) lp += 3;
                            if (lenParser.ReadObject(ref lp) is PdfNumber resolvedLen)
                            {
                                streamLen = resolvedLen.AsInt;
                            }
                        }
                    }
                }

                if (streamLen < 0 || streamLen > _pdf.Length - pos)
                {
                    int endIdx = FindBytes(_pdf, pos, "endstream"u8);
                    streamLen = endIdx >= pos ? endIdx - pos : Math.Max(0, _pdf.Length - pos);
                    while (streamLen > 0 && _pdf[pos + streamLen - 1] is (byte)'\r' or (byte)'\n')
                    {
                        streamLen--;
                    }
                }

                byte[] raw = new byte[streamLen];
                Buffer.BlockCopy(_pdf, pos, raw, 0, streamLen);
                return new PdfStream(dict, raw);
            }
        }

        return value;
    }

    private PdfObject ReadObject(ref int pos) => new PdfBufferParser(_pdf).ReadObject(ref pos);
    private void SkipWhitespace(ref int pos) => new PdfBufferParser(_pdf).SkipWhitespaceAndComments(ref pos);

    private bool MatchAscii(int pos, string text)
    {
        if (pos + text.Length > _pdf.Length) return false;
        for (int i = 0; i < text.Length; i++)
        {
            if (_pdf[pos + i] != (byte)text[i]) return false;
        }
        return true;
    }

    private string ReadTokenString(ref int pos)
    {
        SkipWhitespace(ref pos);
        int start = pos;
        while (pos < _pdf.Length && !PdfBufferParser.IsWhitespace(_pdf[pos]) && !PdfBufferParser.IsDelimiter(_pdf[pos]))
        {
            pos++;
        }
        return Encoding.ASCII.GetString(_pdf, start, pos - start);
    }

    private static long ReadBigEndianInt(byte[] data, int offset, int width)
    {
        if (width <= 0) return 0;
        if (width > 8 || offset < 0 || width > data.Length - offset) return 0;
        long val = 0;
        for (int i = 0; i < width; i++)
        {
            val = (val << 8) | data[offset + i];
        }
        return val;
    }

    private static int FindBytes(byte[] haystack, int start, ReadOnlySpan<byte> needle)
    {
        int idx = haystack.AsSpan(start).IndexOf(needle);
        return idx >= 0 ? start + idx : -1;
    }

    private static byte[] DecompressFlate(byte[] data, long maxBytes)
    {
        if (data.Length == 0) return [];
        if (maxBytes <= 0)
        {
            throw new InvalidDataException("PDF FlateDecode stream exceeded maximum allowed decompressed size.");
        }

        if (TryDecompressStream(data, useZlib: true, maxBytes, out byte[] zlibResult, out bool zlibLimitHit))
        {
            return zlibResult;
        }
        if (zlibLimitHit)
        {
            throw new InvalidDataException("PDF FlateDecode stream exceeded maximum allowed decompressed size or expansion ratio.");
        }

        if (TryDecompressStream(data, useZlib: false, maxBytes, out byte[] rawResult, out bool rawLimitHit))
        {
            return rawResult;
        }
        if (rawLimitHit)
        {
            throw new InvalidDataException("PDF FlateDecode stream exceeded maximum allowed decompressed size or expansion ratio.");
        }

        return data;
    }

    private static bool TryDecompressStream(byte[] data, bool useZlib, long maxBytes, out byte[] result, out bool limitExceeded)
    {
        result = [];
        limitExceeded = false;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65_536);
        try
        {
            using var src = new MemoryStream(data, writable: false);
            using Stream inflater = useZlib
                ? new ZLibStream(src, CompressionMode.Decompress)
                : new DeflateStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream();

            long total = 0;
            while (true)
            {
                int read = inflater.Read(buffer, 0, buffer.Length);
                if (read == 0) break;

                total += read;
                if (total > maxBytes)
                {
                    limitExceeded = true;
                    return false;
                }

                dst.Write(buffer, 0, read);
            }

            result = dst.ToArray();
            return true;
        }
        catch (InvalidDataException) when (!limitExceeded)
        {
            return false;
        }
        catch (IOException) when (!limitExceeded)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static byte[] ApplyPredictor(byte[] data, PdfDict? parms, long maxOutputBytes)
    {
        if (parms is null) return data;
        int predictor = parms.TryGet("Predictor", out var pObj) && pObj is PdfNumber pn ? pn.AsInt : 1;
        if (predictor <= 1) return data;

        int columns = parms.TryGet("Columns", out var cObj) && cObj is PdfNumber cn ? cn.AsInt : 1;
        int colors = parms.TryGet("Colors", out var clObj) && clObj is PdfNumber cln ? cln.AsInt : 1;
        int bpc = parms.TryGet("BitsPerComponent", out var bObj) && bObj is PdfNumber bn ? bn.AsInt : 8;

        if (columns < 1 || columns > PdfLimits.MaxPredictorColumns)
        {
            throw new InvalidDataException($"PDF predictor /Columns value {columns} is outside valid bounds [1..{PdfLimits.MaxPredictorColumns}].");
        }
        if (colors < 1 || colors > PdfLimits.MaxPredictorColors)
        {
            throw new InvalidDataException($"PDF predictor /Colors value {colors} is outside valid bounds [1..{PdfLimits.MaxPredictorColors}].");
        }
        if (bpc is not (1 or 2 or 4 or 8 or 16))
        {
            throw new InvalidDataException($"PDF predictor /BitsPerComponent value {bpc} is invalid.");
        }

        long maxCap = Math.Min(maxOutputBytes, Math.Min(PdfLimits.MaxDecompressedBytes, int.MaxValue));
        long bitsPerPixel;
        long bytesPerPixelL;
        long rowBits;
        long rowBytesL;
        try
        {
            bitsPerPixel = checked((long)colors * bpc);
            bytesPerPixelL = Math.Max(1L, (bitsPerPixel + 7L) / 8L);
            rowBits = checked((long)columns * bitsPerPixel);
            rowBytesL = Math.Max(1L, (rowBits + 7L) / 8L);
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException("PDF predictor dimensions overflowed.", ex);
        }

        if (rowBytesL > maxCap)
        {
            throw new InvalidDataException($"PDF predictor row size {rowBytesL} exceeds maximum allowed output of {maxCap} bytes.");
        }

        int bytesPerPixel = (int)bytesPerPixelL;
        int rowBytes = (int)rowBytesL;

        if (predictor == 2)
        {
            if (bpc != 8)
            {
                throw new InvalidDataException($"Unsupported TIFF Predictor 2 BitsPerComponent: {bpc}.");
            }

            long rowsL = data.Length / rowBytesL;
            long outLenL;
            try
            {
                outLenL = checked(rowsL * rowBytesL);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException("PDF TIFF predictor output size overflowed.", ex);
            }
            if (outLenL > maxCap)
            {
                throw new InvalidDataException("PDF TIFF predictor output exceeds maximum allowed size.");
            }

            byte[] output = new byte[(int)outLenL];
            Buffer.BlockCopy(data, 0, output, 0, (int)outLenL);
            for (long r = 0; r < rowsL; r++)
            {
                int rowOff = (int)(r * rowBytes);
                for (int x = bytesPerPixel; x < rowBytes; x++)
                {
                    output[rowOff + x] = unchecked((byte)(output[rowOff + x] + output[rowOff + x - bytesPerPixel]));
                }
            }
            return output;
        }

        if (predictor is >= 10 and <= 15)
        {
            long strideL = checked(rowBytesL + 1L);
            long rowsL = data.Length / strideL;
            long outLenL;
            try
            {
                outLenL = checked(rowsL * rowBytesL);
            }
            catch (OverflowException ex)
            {
                throw new InvalidDataException("PDF PNG predictor output size overflowed.", ex);
            }
            if (outLenL > maxCap)
            {
                throw new InvalidDataException("PDF PNG predictor output exceeds maximum allowed size.");
            }

            int stride = (int)strideL;
            int rows = (int)rowsL;
            byte[] output = new byte[(int)outLenL];
            byte[] prevRow = new byte[rowBytes];

            for (int r = 0; r < rows; r++)
            {
                byte filterType = data[r * stride];
                int inOff = r * stride + 1;
                int outOff = r * rowBytes;

                for (int x = 0; x < rowBytes; x++)
                {
                    byte raw = data[inOff + x];
                    byte left = x >= bytesPerPixel ? output[outOff + x - bytesPerPixel] : (byte)0;
                    byte up = prevRow[x];
                    byte upLeft = x >= bytesPerPixel ? prevRow[x - bytesPerPixel] : (byte)0;

                    byte recon = filterType switch
                    {
                        0 => raw,
                        1 => unchecked((byte)(raw + left)),
                        2 => unchecked((byte)(raw + up)),
                        3 => unchecked((byte)(raw + ((left + up) >> 1))),
                        4 => unchecked((byte)(raw + Paeth(left, up, upLeft))),
                        _ => raw,
                    };
                    output[outOff + x] = recon;
                }

                Buffer.BlockCopy(output, outOff, prevRow, 0, rowBytes);
            }
            return output;
        }

        throw new InvalidDataException($"Unsupported PDF predictor value: {predictor}.");

        static int Paeth(int a, int b, int c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a);
            int pb = Math.Abs(p - b);
            int pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : (pb <= pc ? b : c);
        }
    }

    private static byte[] DecodeAsciiHex(byte[] data, long maxBytes)
    {
        using var ms = new MemoryStream();
        int hi = -1;
        foreach (byte b in data)
        {
            if (b == '>') break;
            int val = b switch
            {
                >= (byte)'0' and <= (byte)'9' => b - '0',
                >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
                _ => -1,
            };
            if (val < 0) continue;
            if (hi < 0) hi = val;
            else
            {
                if (ms.Length >= maxBytes)
                {
                    throw new InvalidDataException("PDF ASCIIHexDecode stream exceeded maximum allowed size.");
                }
                ms.WriteByte((byte)((hi << 4) | val));
                hi = -1;
            }
        }
        if (hi >= 0)
        {
            if (ms.Length >= maxBytes)
            {
                throw new InvalidDataException("PDF ASCIIHexDecode stream exceeded maximum allowed size.");
            }
            ms.WriteByte((byte)(hi << 4));
        }
        return ms.ToArray();
    }

    private static byte[] DecodeAscii85(byte[] data, long maxBytes)
    {
        using var ms = new MemoryStream();
        ulong tuple = 0;
        int count = 0;
        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            if (b == '~') break;
            if (PdfBufferParser.IsWhitespace(b)) continue;
            if (b == 'z' && count == 0)
            {
                if (ms.Length + 4 > maxBytes)
                {
                    throw new InvalidDataException("PDF ASCII85Decode stream exceeded maximum allowed size.");
                }
                ms.Write([0, 0, 0, 0]);
                continue;
            }
            if (b < '!' || b > 'u') continue;
            tuple = tuple * 85UL + (ulong)(b - '!');
            if (tuple > uint.MaxValue)
            {
                throw new InvalidDataException("PDF ASCII85Decode tuple overflow.");
            }
            count++;
            if (count == 5)
            {
                if (ms.Length + 4 > maxBytes)
                {
                    throw new InvalidDataException("PDF ASCII85Decode stream exceeded maximum allowed size.");
                }
                ms.WriteByte((byte)(tuple >> 24));
                ms.WriteByte((byte)(tuple >> 16));
                ms.WriteByte((byte)(tuple >> 8));
                ms.WriteByte((byte)tuple);
                tuple = 0;
                count = 0;
            }
        }
        if (count > 1)
        {
            for (int i = count; i < 5; i++) tuple = tuple * 85UL + 84UL;
            if (tuple > uint.MaxValue)
            {
                throw new InvalidDataException("PDF ASCII85Decode trailing tuple overflow.");
            }
            if (ms.Length + (count - 1) > maxBytes)
            {
                throw new InvalidDataException("PDF ASCII85Decode stream exceeded maximum allowed size.");
            }
            for (int i = 0; i < count - 1; i++)
            {
                ms.WriteByte((byte)(tuple >> (24 - i * 8)));
            }
        }
        return ms.ToArray();
    }

    public static List<PdfObject> TokenizeContentStream(byte[] contentBytes)
    {
        var tokens = new List<PdfObject>();
        var parser = new PdfBufferParser(contentBytes);
        int pos = 0;
        while (true)
        {
            parser.SkipWhitespaceAndComments(ref pos);
            if (pos >= contentBytes.Length) break;
            tokens.Add(parser.ReadObject(ref pos, allowOperator: true));
        }
        return tokens;
    }

    public static Dictionary<uint, string> ParseToUnicodeCMap(byte[] cmapBytes)
    {
        var map = new Dictionary<uint, string>();
        if (cmapBytes.Length == 0) return map;

        var tokens = TokenizeContentStream(cmapBytes);
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i] is not PdfOperator op) continue;

            if (op.Op == "beginbfchar" && i > 0 && tokens[i - 1] is PdfNumber countNum)
            {
                int count = countNum.AsInt;
                int cursor = i + 1;
                for (int k = 0; k < count && cursor + 1 < tokens.Count && map.Count < PdfLimits.MaxCMapEntries; k++, cursor += 2)
                {
                    if (tokens[cursor] is PdfBytes src && tokens[cursor + 1] is PdfBytes dst)
                    {
                        uint code = BytesToUInt(src.Bytes);
                        map[code] = DecodeCMapUtf16(dst.Bytes);
                    }
                }
                i = cursor - 1;
            }
            else if (op.Op == "beginbfrange" && i > 0 && tokens[i - 1] is PdfNumber rCountNum)
            {
                int count = rCountNum.AsInt;
                int cursor = i + 1;
                for (int k = 0; k < count && cursor + 2 < tokens.Count && map.Count < PdfLimits.MaxCMapEntries; k++, cursor += 3)
                {
                    if (tokens[cursor] is not PdfBytes lo || tokens[cursor + 1] is not PdfBytes hi) continue;
                    uint startCode = BytesToUInt(lo.Bytes);
                    uint endCode = BytesToUInt(hi.Bytes);
                    if (endCode < startCode || endCode - startCode > 10_000) continue;

                    if (tokens[cursor + 2] is PdfBytes baseDst)
                    {
                        byte[] buf = (byte[])baseDst.Bytes.Clone();
                        for (uint c = startCode; c <= endCode && map.Count < PdfLimits.MaxCMapEntries; c++)
                        {
                            map[c] = DecodeCMapUtf16(buf);
                            IncrementBigEndian(buf);
                        }
                    }
                    else if (tokens[cursor + 2] is PdfArray arr)
                    {
                        int idx = 0;
                        for (uint c = startCode; c <= endCode && idx < arr.Items.Count && map.Count < PdfLimits.MaxCMapEntries; c++, idx++)
                        {
                            if (arr.Items[idx] is PdfBytes itemBytes)
                            {
                                map[c] = DecodeCMapUtf16(itemBytes.Bytes);
                            }
                        }
                    }
                }
                i = cursor - 1;
            }
        }

        return map;
    }

    private static void IncrementBigEndian(byte[] buf)
    {
        for (int i = buf.Length - 1; i >= 0; i--)
        {
            if (buf[i] < 0xFF)
            {
                buf[i]++;
                return;
            }
            buf[i] = 0;
        }
    }

    private static uint BytesToUInt(byte[] bytes)
    {
        uint v = 0;
        foreach (byte b in bytes) v = (v << 8) | b;
        return v;
    }

    private static string DecodeCMapUtf16(byte[] bytes) =>
        bytes.Length == 1
            ? char.ConvertFromUtf32(bytes[0])
            : Encoding.BigEndianUnicode.GetString(bytes);

    private readonly record struct XRefEntry(bool IsCompressed, int Offset, int StreamObjNum);
}

internal sealed class PdfBufferParser(byte[] buf)
{
    public static bool IsWhitespace(byte b) =>
        b is 0 or 9 or 10 or 12 or 13 or 32;

    public static bool IsDelimiter(byte b) =>
        b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    public void SkipWhitespaceAndComments(ref int pos)
    {
        while (pos < buf.Length)
        {
            byte b = buf[pos];
            if (IsWhitespace(b))
            {
                pos++;
                continue;
            }
            if (b == '%')
            {
                while (pos < buf.Length && buf[pos] is not ((byte)'\r' or (byte)'\n')) pos++;
                continue;
            }
            break;
        }
    }

    public PdfObject ReadObject(ref int pos, bool allowOperator = false, int depth = 0)
    {
        if (depth > PdfLimits.MaxNestingDepth)
        {
            throw new InvalidDataException($"PDF object nesting depth exceeded maximum of {PdfLimits.MaxNestingDepth}.");
        }

        SkipWhitespaceAndComments(ref pos);
        if (pos >= buf.Length) return PdfNull.Instance;

        byte b = buf[pos];
        if (b == '<')
        {
            if (pos + 1 < buf.Length && buf[pos + 1] == '<')
            {
                return ReadDict(ref pos, depth + 1);
            }
            return ReadHexString(ref pos);
        }

        if (b == '(') return ReadLiteralString(ref pos);
        if (b == '[') return ReadArray(ref pos, depth + 1);
        if (b == '/') return ReadName(ref pos);

        string token = ReadBareToken(ref pos);
        if (token.Length == 0)
        {
            pos++;
            return PdfNull.Instance;
        }
        if (token == "true") return new PdfBool(true);
        if (token == "false") return new PdfBool(false);
        if (token == "null") return PdfNull.Instance;

        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
        {
            if (!allowOperator && int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int objNum))
            {
                int saved = pos;
                SkipWhitespaceAndComments(ref pos);
                string tok2 = ReadBareToken(ref pos);
                if (int.TryParse(tok2, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gen))
                {
                    SkipWhitespaceAndComments(ref pos);
                    string tok3 = ReadBareToken(ref pos);
                    if (tok3 == "R")
                    {
                        return new PdfRef(objNum, gen);
                    }
                }
                pos = saved;
            }
            return new PdfNumber(num);
        }

        return allowOperator ? new PdfOperator(token) : new PdfName(token);
    }

    private PdfDict ReadDict(ref int pos, int depth)
    {
        if (depth > PdfLimits.MaxNestingDepth)
        {
            throw new InvalidDataException($"PDF dictionary nesting depth exceeded maximum of {PdfLimits.MaxNestingDepth}.");
        }

        pos += 2;
        var dict = new Dictionary<string, PdfObject>(StringComparer.Ordinal);
        while (pos < buf.Length)
        {
            SkipWhitespaceAndComments(ref pos);
            if (pos + 1 < buf.Length && buf[pos] == '>' && buf[pos + 1] == '>')
            {
                pos += 2;
                break;
            }

            if (pos >= buf.Length) break;
            int before = pos;
            PdfObject keyObj = ReadObject(ref pos, depth: depth);
            if (pos == before || keyObj is not PdfName keyName)
            {
                break;
            }
            PdfObject valObj = ReadObject(ref pos, depth: depth);
            dict[keyName.Name] = valObj;
        }
        return new PdfDict(dict);
    }

    private PdfArray ReadArray(ref int pos, int depth)
    {
        if (depth > PdfLimits.MaxNestingDepth)
        {
            throw new InvalidDataException($"PDF array nesting depth exceeded maximum of {PdfLimits.MaxNestingDepth}.");
        }

        pos++;
        var items = new List<PdfObject>();
        while (pos < buf.Length)
        {
            SkipWhitespaceAndComments(ref pos);
            if (pos < buf.Length && buf[pos] == ']')
            {
                pos++;
                break;
            }
            int before = pos;
            items.Add(ReadObject(ref pos, depth: depth));
            if (pos == before) break;
        }
        return new PdfArray(items);
    }

    private PdfName ReadName(ref int pos)
    {
        pos++;
        var sb = new StringBuilder();
        while (pos < buf.Length && !IsWhitespace(buf[pos]) && !IsDelimiter(buf[pos]))
        {
            if (buf[pos] == '#' && pos + 2 < buf.Length)
            {
                string hex = Encoding.ASCII.GetString(buf, pos + 1, 2);
                if (byte.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte decoded))
                {
                    sb.Append((char)decoded);
                    pos += 3;
                    continue;
                }
            }
            sb.Append((char)buf[pos++]);
        }
        return new PdfName(sb.ToString());
    }

    private PdfBytes ReadHexString(ref int pos)
    {
        pos++;
        using var ms = new MemoryStream();
        int hi = -1;
        while (pos < buf.Length)
        {
            byte b = buf[pos++];
            if (b == '>') break;
            int v = b switch
            {
                >= (byte)'0' and <= (byte)'9' => b - '0',
                >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
                _ => -1,
            };
            if (v < 0) continue;
            if (hi < 0) hi = v;
            else { ms.WriteByte((byte)((hi << 4) | v)); hi = -1; }
        }
        if (hi >= 0) ms.WriteByte((byte)(hi << 4));
        return new PdfBytes(ms.ToArray(), IsHex: true);
    }

    private PdfBytes ReadLiteralString(ref int pos)
    {
        pos++;
        using var ms = new MemoryStream();
        int parenDepth = 1;
        while (pos < buf.Length && parenDepth > 0)
        {
            byte b = buf[pos++];
            if (b == '\\' && pos < buf.Length)
            {
                byte esc = buf[pos++];
                switch (esc)
                {
                    case (byte)'n': ms.WriteByte((byte)'\n'); break;
                    case (byte)'r': ms.WriteByte((byte)'\r'); break;
                    case (byte)'t': ms.WriteByte((byte)'\t'); break;
                    case (byte)'b': ms.WriteByte((byte)'\b'); break;
                    case (byte)'f': ms.WriteByte((byte)'\f'); break;
                    case (byte)'(': ms.WriteByte((byte)'('); break;
                    case (byte)')': ms.WriteByte((byte)')'); break;
                    case (byte)'\\': ms.WriteByte((byte)'\\'); break;
                    case (byte)'\r':
                        if (pos < buf.Length && buf[pos] == '\n') pos++;
                        break;
                    case (byte)'\n':
                        break;
                    case >= (byte)'0' and <= (byte)'7':
                        int oct = esc - '0';
                        for (int k = 0; k < 2 && pos < buf.Length && buf[pos] is >= (byte)'0' and <= (byte)'7'; k++)
                        {
                            oct = (oct << 3) | (buf[pos++] - '0');
                        }
                        ms.WriteByte((byte)oct);
                        break;
                    default:
                        ms.WriteByte(esc);
                        break;
                }
                continue;
            }

            if (b == '(') { parenDepth++; ms.WriteByte(b); }
            else if (b == ')') { parenDepth--; if (parenDepth > 0) ms.WriteByte(b); }
            else ms.WriteByte(b);
        }

        return new PdfBytes(ms.ToArray(), IsHex: false);
    }

    private string ReadBareToken(ref int pos)
    {
        int start = pos;
        while (pos < buf.Length && !IsWhitespace(buf[pos]) && !IsDelimiter(buf[pos]))
        {
            pos++;
        }
        return Encoding.ASCII.GetString(buf, start, pos - start);
    }
}
