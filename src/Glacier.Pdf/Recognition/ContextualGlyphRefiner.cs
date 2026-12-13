namespace Glacier.Pdf.Recognition;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

/// <summary>
/// Represents a token in a document text stream tied to either an optional glyph ID or literal text.
/// </summary>
public readonly record struct DocumentGlyphToken(ushort? GlyphId, string LiteralText);

/// <summary>
/// Refines ambiguous visual glyph predictions (such as <c>l/I/1</c>, <c>O/0</c>, <c>c/C</c>, <c>s/S</c>)
/// using document-wide character bigrams, casing rules, digit adjacency, common-word recognition, and bijection constraints.
/// </summary>
public static class ContextualGlyphRefiner
{
    private static readonly HashSet<string> ConfusableChars = new(StringComparer.Ordinal)
    {
        "l", "I", "1", "|",
        "0", "O", "o", "8",
        "c", "C", "s", "S", "v", "V", "w", "W", "x", "X", "z", "Z", "p", "P", "k", "K", "u", "U",
        "'", "’", "‘", ",", ".", "·", "-", "–", "—", "\"", "“", "”"
    };

    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "are", "as", "at", "be", "been", "being", "but", "by", "can", "could", "did", "do",
        "does", "done", "down", "each", "even", "every", "few", "first", "for", "from", "get", "give", "go",
        "good", "great", "had", "has", "have", "he", "her", "here", "him", "his", "how", "if", "in", "into",
        "is", "it", "its", "just", "know", "large", "last", "let", "like", "line", "little", "long", "look",
        "made", "make", "man", "many", "may", "me", "more", "most", "much", "must", "my", "name", "never",
        "new", "next", "no", "not", "now", "of", "off", "old", "on", "one", "only", "or", "other", "our",
        "out", "over", "own", "page", "part", "people", "place", "put", "read", "right", "said", "same",
        "say", "see", "she", "should", "show", "small", "so", "some", "still", "such", "take", "tell",
        "than", "that", "the", "their", "them", "then", "there", "these", "they", "thing", "think", "this",
        "those", "through", "time", "to", "too", "two", "under", "up", "us", "use", "used", "very", "want",
        "was", "way", "we", "well", "were", "what", "when", "where", "which", "while", "who", "why", "will",
        "with", "word", "work", "world", "would", "write", "written", "year", "you", "your",
        "int", "ext", "day", "night", "fade", "cut", "angle", "scene", "script", "screenplay",
        "font", "text", "ai", "model", "human", "author", "document", "protect", "protected", "melbourne",
        "rmit", "university", "australian", "indigenous", "languages", "courier", "typewriter"
    };

    private static readonly Dictionary<string, double> TopBigrams = BuildBigramTable();

    /// <summary>
    /// Refines glyph predictions in-place using the document's full glyph token stream.
    /// </summary>
    public static void Refine(
        IReadOnlyList<DocumentGlyphToken> tokens,
        Dictionary<ushort, GlyphPrediction> predictions)
    {
        if (tokens.Count == 0 || predictions.Count == 0)
        {
            return;
        }

        var occurrences = new Dictionary<ushort, List<int>>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].GlyphId is ushort gid && predictions.ContainsKey(gid))
            {
                if (!occurrences.TryGetValue(gid, out var list))
                {
                    list = [];
                    occurrences[gid] = list;
                }
                list.Add(i);
            }
        }

        var ambiguous = new List<ushort>();
        foreach (var (gid, pred) in predictions)
        {
            if (pred.IsBlank || pred.TopCandidates.Count < 2 || !occurrences.ContainsKey(gid))
            {
                continue;
            }

            if (pred.IsExactReferenceMatch)
            {
                continue;
            }

            double gap = pred.TopCandidates[0].Score - pred.TopCandidates[1].Score;
            if (gap < 0.14 || ConfusableChars.Contains(pred.BestCharacter))
            {
                ambiguous.Add(gid);
            }
        }

        if (ambiguous.Count == 0)
        {
            return;
        }

        string[] currentChars = new string[tokens.Count];
        void SyncChars()
        {
            for (int i = 0; i < tokens.Count; i++)
            {
                currentChars[i] = tokens[i].GlyphId is ushort gid && predictions.TryGetValue(gid, out var p)
                    ? p.BestCharacter
                    : tokens[i].LiteralText;
            }
        }

        SyncChars();

        for (int pass = 0; pass < 4; pass++)
        {
            bool changed = false;

            foreach (ushort gid in ambiguous)
            {
                GlyphPrediction pred = predictions[gid];
                double topScore = pred.TopCandidates[0].Score;
                var viable = pred.TopCandidates
                    .Where(c => topScore - c.Score <= 0.17)
                    .ToList();

                if (viable.Count < 2)
                {
                    continue;
                }

                List<int> positions = occurrences[gid];
                string bestChar = pred.BestCharacter;
                double bestTotal = double.NegativeInfinity;

                var claimedByOthers = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var (otherGid, otherPred) in predictions)
                {
                    if (otherGid != gid && !otherPred.IsBlank && occurrences.ContainsKey(otherGid) &&
                        !string.IsNullOrEmpty(otherPred.BestCharacter))
                    {
                        if (!claimedByOthers.TryGetValue(otherPred.BestCharacter, out double existingConf) ||
                            otherPred.Confidence > existingConf)
                        {
                            claimedByOthers[otherPred.BestCharacter] = otherPred.Confidence;
                        }
                    }
                }

                foreach (GlyphCandidate candidate in viable)
                {
                    double visualTerm = candidate.Score * 14.0 * positions.Count;
                    double contextTerm = 0.0;

                    foreach (int pos in positions)
                    {
                        contextTerm += ScoreLocalContext(currentChars, pos, candidate.Character);
                    }

                    double bijectionPenalty = 0.0;
                    if (claimedByOthers.TryGetValue(candidate.Character, out double otherConf))
                    {
                        bijectionPenalty = otherConf >= candidate.Score ? 1.6 * positions.Count : 0.6 * positions.Count;
                    }

                    double total = visualTerm + contextTerm - bijectionPenalty;
                    if (total > bestTotal)
                    {
                        bestTotal = total;
                        bestChar = candidate.Character;
                    }
                }

                if (bestChar != pred.BestCharacter)
                {
                    pred.BestCharacter = bestChar;
                    var matchedCand = pred.TopCandidates.FirstOrDefault(c => c.Character == bestChar);
                    if (matchedCand is not null)
                    {
                        pred.Confidence = matchedCand.Score;
                    }
                    changed = true;
                    SyncChars();
                }
            }

            if (!changed)
            {
                break;
            }
        }
    }

    private static double ScoreLocalContext(string[] stream, int pos, string cand)
    {
        if (cand.Length != 1) return 0.0;
        char c = cand[0];
        double score = 0.0;

        char prev = pos > 0 && stream[pos - 1].Length > 0 ? stream[pos - 1][^1] : '\0';
        char next = pos + 1 < stream.Length && stream[pos + 1].Length > 0 ? stream[pos + 1][0] : '\0';
        char prev2 = pos > 1 && stream[pos - 2].Length > 0 ? stream[pos - 2][^1] : '\0';

        if (prev != '\0')
        {
            string bg = string.Create(2, (char.ToLowerInvariant(prev), char.ToLowerInvariant(c)), static (s, p) =>
            {
                s[0] = p.Item1;
                s[1] = p.Item2;
            });
            if (TopBigrams.TryGetValue(bg, out double w))
            {
                score += w;
            }
        }

        if (next != '\0')
        {
            string bg = string.Create(2, (char.ToLowerInvariant(c), char.ToLowerInvariant(next)), static (s, p) =>
            {
                s[0] = p.Item1;
                s[1] = p.Item2;
            });
            if (TopBigrams.TryGetValue(bg, out double w))
            {
                score += w;
            }
        }

        bool prevLower = char.IsLower(prev);
        bool nextLower = char.IsLower(next);
        bool prevUpper = char.IsUpper(prev);
        bool nextUpper = char.IsUpper(next);
        bool prevWordBound = prev == '\0' || char.IsWhiteSpace(prev) || prev is '(' or '[' or '"' or '“' or '‘' or '\n';
        bool nextWordBound = next == '\0' || char.IsWhiteSpace(next) || next is '.' or ',' or '!' or '?' or ':' or ';' or ')' or ']' or '"' or '”' or '’' or '\n';

        if (prevLower && nextLower)
        {
            if (char.IsLower(c)) score += 1.6;
            else if (char.IsUpper(c)) score -= 2.0;
            else if (char.IsDigit(c)) score -= 2.4;
        }
        else if (prevLower || nextLower)
        {
            bool sentenceStart = prev == '\0' || prev == '\n' ||
                (char.IsWhiteSpace(prev) && prev2 is '.' or '!' or '?');

            if (prevWordBound && nextLower)
            {
                if (sentenceStart)
                {
                    if (char.IsUpper(c)) score += 1.3;
                    else if (char.IsLower(c)) score -= 0.7;
                }
                else
                {
                    if (char.IsLower(c)) score += 0.8;
                    else if (char.IsDigit(c)) score -= 2.2;
                }
            }
            else if (prevLower && nextWordBound)
            {
                if (char.IsLower(c)) score += 1.4;
                else if (char.IsUpper(c)) score -= 1.8;
                else if (char.IsDigit(c)) score -= 2.0;
            }
        }
        else if ((prevUpper && nextUpper) || (prevWordBound && nextUpper) || (prevUpper && nextWordBound))
        {
            if (char.IsUpper(c)) score += 1.6;
            else if (char.IsLower(c)) score -= 1.6;
            else if (char.IsDigit(c)) score -= 2.4;
        }

        if (prevWordBound && (nextWordBound || next == '\'' || next == '’'))
        {
            if (c == 'I') score += 2.2;
            else if (c == 'l') score -= 2.0;
        }

        bool prevDigit = char.IsDigit(prev);
        bool nextDigit = char.IsDigit(next);
        bool numericPunct = (prevDigit && next is '.' or ':' or ',' or '%' or '-') ||
                            (nextDigit && prev is '.' or ':' or ',' or '$' or '£' or '€' or '-');
        if (prevDigit || nextDigit || numericPunct)
        {
            if (char.IsDigit(c)) score += 2.6;
            else if (c is 'O' or 'o' or 'l' or 'I') score -= 2.2;
        }

        if (char.IsLetter(c))
        {
            string word = ExtractWordAround(stream, pos, cand);
            if (word.Length >= 2 && CommonWords.Contains(word))
            {
                score += 1.8;
            }
            else if (word == "I")
            {
                score += 1.8;
            }
        }

        return score;
    }

    private static string ExtractWordAround(string[] stream, int pos, string cand)
    {
        int start = pos;
        while (start > 0 && stream[start - 1].Length == 1 && char.IsLetter(stream[start - 1][0]))
        {
            start--;
        }

        int end = pos;
        while (end + 1 < stream.Length && stream[end + 1].Length == 1 && char.IsLetter(stream[end + 1][0]))
        {
            end++;
        }

        var sb = new StringBuilder(end - start + 1);
        for (int i = start; i <= end; i++)
        {
            sb.Append(i == pos ? cand : stream[i]);
        }
        return sb.ToString();
    }

    private static Dictionary<string, double> BuildBigramTable()
    {
        var table = new Dictionary<string, double>(StringComparer.Ordinal);
        string[] tier1 =
        [
            "th", "he", "in", "er", "an", "re", "on", "at", "en", "nd", "ti", "es", "or", "te", "of",
            "ed", "is", "it", "al", "ar", "st", "to", "nt", "ng", "se", "ha", "as", "ou", "io", "le",
            "ve", "co", "me", "de", "hi", "ri", "ro", "ic", "ne", "ea", "ra", "ce", "li", "ch", "ll",
            "be", "ma", "si", "om", "ur", " t", " a", " i", " s", " w", " o", " c", " m", " f", " b",
            "e ", "s ", "t ", "d ", "n ", "r ", "y ", "o "
        ];
        string[] tier2 =
        [
            "el", "la", "ta", "di", "ca", "pe", "ec", "il", "lo", "ul", "ol", "ly", "na", "ni", "us",
            "no", "ac", "ge", "et", "pr", "po", "tr", "so", "un", "wi", "wh", "we", "sh", "fo", "ho",
            "pl", "bl", "cl", "fl", "gl", "sl", "cr", "br", "dr", "fr", "gr", "sp", "sc", "sk", "sm",
            "sn", "sw", "tw", "qu", "oo", "ee", "ss", "tt", "ff", "pp", "rr", "mm", "nn", "cc",
            " p", " d", " h", " n", " l", " g", " r", " u", " y", " k", " v", " j",
            ", ", ". ", ": ", "; ", "'s", "'t", "’s", "’t", "n'", "n’"
        ];

        foreach (string b in tier1) table[b] = 0.85;
        foreach (string b in tier2) table.TryAdd(b, 0.45);
        return table;
    }
}
