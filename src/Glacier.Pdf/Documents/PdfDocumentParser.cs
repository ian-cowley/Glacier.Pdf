namespace Glacier.Pdf.Documents;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

internal abstract record PdfObject;
internal sealed record PdfNull : PdfObject { public static readonly PdfNull Instance = new(); }
internal sealed record PdfBool(bool Value) : PdfObject;
internal sealed record PdfNumber(double Value) : PdfObject
{
    public int AsInt => (int)Math.Round(Value);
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
            foreach (var item in pa.Items)
            {
                parmsList.Add(ResolveDict(item));
            }
        }

        for (int i = 0; i < filters.Count; i++)
        {
            PdfDict? parms = i < parmsList.Count ? parmsList[i] : null;
            data = filters[i] switch
            {
                "FlateDecode" or "Fl" => ApplyPredictor(DecompressFlate(data), parms),
                "ASCIIHexDecode" or "AHx" => DecodeAsciiHex(data),
                "ASCII85Decode" or "A85" => DecodeAscii85(data),
                _ => data,
            };
        }

        return data;
    }

    private void LoadXRef()
    {
        int startXref = FindStartXRef();
        if (startXref >= 0 && startXref < _pdf.Length)
        {
            var visitedOffsets = new HashSet<int>();
            int offset = startXref;
            while (offset >= 0 && offset < _pdf.Length && visitedOffsets.Add(offset))
            {
                offset = ParseXRefAt(offset);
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

    private int ParseXRefAt(int offset)
    {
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
                            ParseXRefAt(stmNum.AsInt);
                        }
                        return trailerDict.TryGet("Prev", out var prevObj) && prevObj is PdfNumber prevNum
                            ? prevNum.AsInt
                            : -1;
                    }
                    break;
                }

                string startTok = ReadTokenString(ref pos);
                string countTok = ReadTokenString(ref pos);
                if (!int.TryParse(startTok, out int startObj) || !int.TryParse(countTok, out int count))
                {
                    break;
                }

                SkipWhitespace(ref pos);
                for (int i = 0; i < count && pos + 18 <= _pdf.Length; i++)
                {
                    int lineStart = pos;
                    while (pos < _pdf.Length && _pdf[pos] is not ((byte)'\r' or (byte)'\n')) pos++;
                    string line = Encoding.ASCII.GetString(_pdf, lineStart, pos - lineStart).Trim();
                    while (pos < _pdf.Length && _pdf[pos] is (byte)'\r' or (byte)'\n') pos++;

                    string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && parts[2] == "n" && int.TryParse(parts[0], out int objOff))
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

        int w0 = ((PdfNumber)wArr.Items[0]).AsInt;
        int w1 = ((PdfNumber)wArr.Items[1]).AsInt;
        int w2 = ((PdfNumber)wArr.Items[2]).AsInt;
        int stride = w0 + w1 + w2;
        if (stride <= 0) return;

        int size = xrefStream.Dict.TryGet("Size", out var sObj) && sObj is PdfNumber sNum ? sNum.AsInt : 0;
        var ranges = new List<(int start, int count)>();
        if (xrefStream.Dict.GetOrDefault("Index") is PdfArray idxArr)
        {
            for (int i = 0; i + 1 < idxArr.Items.Count; i += 2)
            {
                ranges.Add((((PdfNumber)idxArr.Items[i]).AsInt, ((PdfNumber)idxArr.Items[i + 1]).AsInt));
            }
        }
        else
        {
            ranges.Add((0, size));
        }

        int pos = 0;
        foreach (var (start, count) in ranges)
        {
            for (int i = 0; i < count && pos + stride <= data.Length; i++)
            {
                int type = w0 == 0 ? 1 : (int)ReadBigEndianInt(data, pos, w0);
                long field1 = ReadBigEndianInt(data, pos + w0, w1);
                pos += stride;

                if (type == 1)
                {
                    _xref.TryAdd(start + i, new XRefEntry(false, (int)field1, 0));
                }
                else if (type == 2)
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

                var headerReader = new PdfBufferParser(decoded);
                var offsets = new List<(int objNum, int relOffset)>(n);
                int pos = 0;
                for (int i = 0; i < n; i++)
                {
                    if (headerReader.ReadObject(ref pos) is PdfNumber on &&
                        headerReader.ReadObject(ref pos) is PdfNumber ro)
                    {
                        offsets.Add((on.AsInt, ro.AsInt));
                    }
                }

                foreach (var (objNum, relOffset) in offsets)
                {
                    int abs = first + relOffset;
                    if (abs >= 0 && abs < decoded.Length)
                    {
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
            if (pos + 6 <= _pdf.Length && Encoding.ASCII.GetString(_pdf, pos, 6) == "stream")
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
                            if (lp + 3 <= _pdf.Length && _pdf[lp] == 'o') lp += 3;
                            if (lenParser.ReadObject(ref lp) is PdfNumber resolvedLen)
                            {
                                streamLen = resolvedLen.AsInt;
                            }
                        }
                    }
                }

                if (streamLen < 0 || pos + streamLen > _pdf.Length)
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

    private static byte[] DecompressFlate(byte[] data)
    {
        if (data.Length == 0) return [];
        try
        {
            using var src = new MemoryStream(data);
            using var zlib = new ZLibStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream();
            zlib.CopyTo(dst);
            return dst.ToArray();
        }
        catch
        {
            try
            {
                using var src = new MemoryStream(data);
                using var deflate = new DeflateStream(src, CompressionMode.Decompress);
                using var dst = new MemoryStream();
                deflate.CopyTo(dst);
                return dst.ToArray();
            }
            catch
            {
                return data;
            }
        }
    }

    private static byte[] ApplyPredictor(byte[] data, PdfDict? parms)
    {
        if (parms is null) return data;
        int predictor = parms.TryGet("Predictor", out var pObj) && pObj is PdfNumber pn ? pn.AsInt : 1;
        if (predictor <= 1) return data;

        int columns = parms.TryGet("Columns", out var cObj) && cObj is PdfNumber cn ? cn.AsInt : 1;
        int colors = parms.TryGet("Colors", out var clObj) && clObj is PdfNumber cln ? cln.AsInt : 1;
        int bpc = parms.TryGet("BitsPerComponent", out var bObj) && bObj is PdfNumber bn ? bn.AsInt : 8;
        int bytesPerPixel = Math.Max(1, (colors * bpc + 7) / 8);
        int rowBytes = Math.Max(1, (columns * colors * bpc + 7) / 8);

        if (predictor >= 10)
        {
            int stride = rowBytes + 1;
            int rows = data.Length / stride;
            byte[] output = new byte[rows * rowBytes];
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

        return data;

        static int Paeth(int a, int b, int c)
        {
            int p = a + b - c;
            int pa = Math.Abs(p - a);
            int pb = Math.Abs(p - b);
            int pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : (pb <= pc ? b : c);
        }
    }

    private static byte[] DecodeAsciiHex(byte[] data)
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
            else { ms.WriteByte((byte)((hi << 4) | val)); hi = -1; }
        }
        if (hi >= 0) ms.WriteByte((byte)(hi << 4));
        return ms.ToArray();
    }

    private static byte[] DecodeAscii85(byte[] data)
    {
        using var ms = new MemoryStream();
        uint tuple = 0;
        int count = 0;
        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            if (b == '~') break;
            if (PdfBufferParser.IsWhitespace(b)) continue;
            if (b == 'z' && count == 0)
            {
                ms.Write([0, 0, 0, 0]);
                continue;
            }
            if (b < '!' || b > 'u') continue;
            tuple = tuple * 85 + (uint)(b - '!');
            count++;
            if (count == 5)
            {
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
            for (int i = count; i < 5; i++) tuple = tuple * 85 + 84;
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
                for (int k = 0; k < count && cursor + 1 < tokens.Count; k++, cursor += 2)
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
                for (int k = 0; k < count && cursor + 2 < tokens.Count; k++, cursor += 3)
                {
                    if (tokens[cursor] is not PdfBytes lo || tokens[cursor + 1] is not PdfBytes hi) continue;
                    uint startCode = BytesToUInt(lo.Bytes);
                    uint endCode = BytesToUInt(hi.Bytes);
                    if (endCode < startCode || endCode - startCode > 10_000) continue;

                    if (tokens[cursor + 2] is PdfBytes baseDst)
                    {
                        byte[] buf = (byte[])baseDst.Bytes.Clone();
                        for (uint c = startCode; c <= endCode; c++)
                        {
                            map[c] = DecodeCMapUtf16(buf);
                            if (buf.Length > 0) buf[^1]++;
                        }
                    }
                    else if (tokens[cursor + 2] is PdfArray arr)
                    {
                        int idx = 0;
                        for (uint c = startCode; c <= endCode && idx < arr.Items.Count; c++, idx++)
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

    public PdfObject ReadObject(ref int pos, bool allowOperator = false)
    {
        SkipWhitespaceAndComments(ref pos);
        if (pos >= buf.Length) return PdfNull.Instance;

        byte b = buf[pos];
        if (b == '<')
        {
            if (pos + 1 < buf.Length && buf[pos + 1] == '<')
            {
                return ReadDict(ref pos);
            }
            return ReadHexString(ref pos);
        }

        if (b == '(') return ReadLiteralString(ref pos);
        if (b == '[') return ReadArray(ref pos);
        if (b == '/') return ReadName(ref pos);

        string token = ReadBareToken(ref pos);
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

    private PdfDict ReadDict(ref int pos)
    {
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
            PdfObject keyObj = ReadObject(ref pos);
            if (keyObj is not PdfName keyName)
            {
                break;
            }
            PdfObject valObj = ReadObject(ref pos);
            dict[keyName.Name] = valObj;
        }
        return new PdfDict(dict);
    }

    private PdfArray ReadArray(ref int pos)
    {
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
            items.Add(ReadObject(ref pos));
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
