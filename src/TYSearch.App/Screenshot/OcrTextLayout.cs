using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TYSearch.App.Screenshot;

// Rebuild layout from measured word gaps without correcting recognized characters.
internal static class OcrTextLayout
{
    public static string Rebuild(JsonElement response, string fallback)
    {
        if (!response.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array) return fallback;
        var output = new List<string>();
        foreach (var line in lines.EnumerateArray())
        {
            if (!line.TryGetProperty("words", out var words) || words.ValueKind != JsonValueKind.Array) return fallback;
            var tokens = words.EnumerateArray().Select(w => new Word(w.GetProperty("text").GetString() ?? "",
                w.GetProperty("x").GetDouble(), w.GetProperty("width").GetDouble(), w.GetProperty("height").GetDouble(),
                w.TryGetProperty("gapHasInk", out var ink) && ink.ValueKind == JsonValueKind.True)).ToArray();
            var heights = tokens.Where(w => w.Height > 0 && double.IsFinite(w.Height)).Select(w => w.Height).Order().ToArray();
            var height = heights.Length == 0 ? 12 : heights[heights.Length / 2];
            var text = new StringBuilder();
            Word? previous = null;
            foreach (var token in tokens)
            {
                if (token.Text.Length == 0) continue;
                if (previous is { } left && NeedsSpace(left, token, height)) text.Append(' ');
                text.Append(token.Text); previous = token;
            }
            if (text.Length > 0) output.Add(text.ToString());
        }
        var rebuilt = string.Join(Environment.NewLine, output);
        // Preserve punctuation if WinRT's aggregate text and word inventory disagree.
        return rebuilt.Where(c => !char.IsWhiteSpace(c)).SequenceEqual(fallback.Where(c => !char.IsWhiteSpace(c))) ? rebuilt : fallback;
    }

    private static bool NeedsSpace(Word left, Word right, double height)
    {
        var a = left.Text.EnumerateRunes().Last(); var b = right.Text.EnumerateRunes().First();
        var gap = right.X - left.X - left.Width;
        if (!double.IsFinite(gap) || (right.GapHasInk && (Cjk(a) || Cjk(b)))) return false;
        // Slash separators use word gaps; CJK cells naturally leave wider side bearings.
        if (Slash(a) || Slash(b)) return gap > height * (Cjk(a) || Cjk(b) ? .30 : .20);
        // Narrow punctuation occupies only part of its full character cell.
        if (CjkPunctuation(a) || CjkPunctuation(b)) return gap > height * 1.1;
        var before = Rune.GetUnicodeCategory(a); var after = Rune.GetUnicodeCategory(b);
        if (before is UnicodeCategory.OpenPunctuation || after is UnicodeCategory.ClosePunctuation or UnicodeCategory.FinalQuotePunctuation)
            return gap > height;
        if (b.Value is ',' or '.' or ';' or ':' or '!' or '?' || (Rune.IsPunctuation(a) && Cjk(b))) return gap > height;
        return gap > height * (Cjk(a) && Cjk(b) ? .30 : .20);
    }

    private static bool Cjk(Rune c) => c.Value is >= 0x3400 and <= 0x9fff or >= 0xf900 and <= 0xfaff or >= 0x3040 and <= 0x30ff or >= 0xac00 and <= 0xd7af or >= 0x20000 and <= 0x323af;
    private static bool Slash(Rune c) => c.Value is '/' or '\\' or 0xff0f or 0xff3c;
    private static bool CjkPunctuation(Rune c) => Rune.IsPunctuation(c) && (c.Value is >= 0x3000 and <= 0x303f or >= 0xff01 and <= 0xff65);
    private sealed record Word(string Text, double X, double Width, double Height, bool GapHasInk);
}
