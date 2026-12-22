using System.Text;

namespace ASPAssistant.Core.Services;

/// <summary>Matches OCR text against a caller-supplied catalog of operator and equipment names.</summary>
public sealed class CardNameMatcher
{
    private readonly record struct Entry(string Canonical, string Normalized);

    private static readonly char[] IgnoredPunctuation = ['·', '•', '・', '"', '“', '”'];
    private static readonly char[] SlotNoiseChars =
        ['M', 'X', '入', 'λ', '×', '△', '□', '◇', '|', '/', '\\', '-', '_', '.', ','];

    private readonly Dictionary<string, string> _exact = new(StringComparer.Ordinal);
    private readonly Entry[] _byLengthDesc;
    private readonly Entry[] _fuzzyCandidates;

    public CardNameMatcher(IEnumerable<string> catalogNames)
    {
        var entries = new List<Entry>();
        foreach (var raw in catalogNames)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string norm = Normalize(raw);
            if (norm.Length == 0 || !_exact.TryAdd(norm, raw)) continue;
            entries.Add(new Entry(raw, norm));
        }

        _byLengthDesc = entries.OrderByDescending(e => e.Normalized.Length).ToArray();
        // Two-character names are exact-only (1-char edit = 50% similarity collides too often).
        _fuzzyCandidates = entries.Where(e => e.Normalized.Length >= 3).ToArray();
    }

    public static string Normalize(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string nfkc = raw.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(nfkc.Length);
        foreach (char c in nfkc)
        {
            if (char.IsWhiteSpace(c) || Array.IndexOf(IgnoredPunctuation, c) >= 0)
                continue;
            sb.Append(c);
        }
        return sb.ToString()
            .Replace("傑", "杰", StringComparison.Ordinal)
            .Replace("奧", "奥", StringComparison.Ordinal)
            .Replace("薩", "萨", StringComparison.Ordinal)
            .Replace("異", "异", StringComparison.Ordinal)
            .Replace("卫成推荐信", "卫戍推荐信", StringComparison.Ordinal)
            .Replace("野繫", "野鬃", StringComparison.Ordinal)
            .Replace("野紫", "野鬃", StringComparison.Ordinal)
            .Replace("云边", "云迹", StringComparison.Ordinal)
            .Replace("斯卡菜", "斯卡蒂", StringComparison.Ordinal)
            .Replace("复泰", "复奏", StringComparison.Ordinal);
    }

    public static string StripSlotNoise(string normalized)
    {
        if (normalized.Length == 0) return "";
        int start = 0;
        int end = normalized.Length;
        while (start < end && IsSlotNoise(normalized[start])) start++;
        while (end > start && IsSlotNoise(normalized[end - 1])) end--;
        return normalized[start..end];
    }

    private static bool IsSlotNoise(char c) =>
        char.IsAsciiDigit(c) || Array.IndexOf(SlotNoiseChars, c) >= 0;

    /// <summary>Matches a single-slot line OCR result; returns null if empty or ambiguous.</summary>
    public string? MatchSingleSlot(string rawText)
    {
        string normalized = Normalize(rawText);
        if (normalized.Length == 0) return null;

        if (_exact.TryGetValue(normalized, out var exact))
            return exact;

        string stripped = StripSlotNoise(normalized);
        if (stripped.Length > 0 && stripped != normalized && _exact.TryGetValue(stripped, out var strippedExact))
            return strippedExact;

        string probe = stripped.Length > 0 ? stripped : normalized;
        if (probe.Length < 2) return null;

        // Longest substring match against full catalog; reject long unrelated sentences.
        foreach (var entry in _byLengthDesc)
        {
            if (entry.Normalized.Length < 2) break;
            if (probe.Contains(entry.Normalized, StringComparison.Ordinal))
            {
                if (probe.Length <= entry.Normalized.Length + 3)
                    return entry.Canonical;
                break;
            }
        }

        // High-threshold fuzzy match strictly on 3+ char catalog names with unambiguous margin.
        Entry? best = null;
        double bestSim = 0;
        int bestDist = int.MaxValue;
        double secondBestSim = 0;

        foreach (var candidate in _fuzzyCandidates)
        {
            int maxLen = Math.Max(probe.Length, candidate.Normalized.Length);
            if (Math.Abs(candidate.Normalized.Length - probe.Length) > 2)
                continue;

            int dist = LevenshteinDistance(probe, candidate.Normalized);
            double sim = 1.0 - (double)dist / maxLen;

            if (sim > bestSim || (sim == bestSim && dist < bestDist))
            {
                secondBestSim = bestSim;
                bestSim = sim;
                bestDist = dist;
                best = candidate;
            }
            else if (sim > secondBestSim)
            {
                secondBestSim = sim;
            }
        }

        if (best is not { } winner) return null;
        bool passesScore = (bestSim >= 0.66 && bestDist <= 1)
            || (winner.Normalized.Length >= 4 && bestSim >= 0.75);
        if (!passesScore || bestSim - secondBestSim < 0.08)
            return null;

        return winner.Canonical;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length];
    }
}
