using System.IO.Compression;

namespace TYPouch.Translate;

public static class EnglishPronunciation
{
    private static readonly Lazy<Dictionary<string, string>> Dictionary = new(Load);

    public static string? Find(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string word = text.Trim().TrimEnd('.', '?', '!').Replace('’', '\'');
        if (word.Length is 0 or > 64 || word.Any(character => !char.IsAsciiLetter(character) && character is not ('-' or '\'')))
            return null;
        return Dictionary.Value.GetValueOrDefault(word);
    }

    private static Dictionary<string, string> Load()
    {
        // CMUdict pronunciations converted to broad American English IPA at build time.
        using var resource = typeof(EnglishPronunciation).Assembly.GetManifestResourceStream("TYPouch.Translate.Resources.cmudict-ipa.tsv.gz")!;
        using var compressed = new GZipStream(resource, CompressionMode.Decompress);
        using var reader = new StreamReader(compressed);
        var words = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
        {
            int separator = line.IndexOf('\t');
            words.Add(line[..separator], "/" + line[(separator + 1)..].Replace("\t", "/  /") + "/");
        }
        return words;
    }
}
