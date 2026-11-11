namespace TYSearch.Translate;

// Deterministic script-based language detection. CJK Unified Ideographs imply
// Chinese; Latin letters imply English. Mixed input is decided by majority share.
public static class LanguageDetector
{
    public static Language Detect(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Language.Unknown;
        }

        int cjk = 0, latin = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            int value = rune.Value;
            if (value is >= 0x4E00 and <= 0x9FFF)
            {
                cjk++;
            }
            else if ((value >= 'a' && value <= 'z') || (value >= 'A' && value <= 'Z'))
            {
                latin++;
            }
        }

        if (cjk == 0 && latin == 0)
        {
            return Language.Unknown;
        }
        return cjk > latin ? Language.Chinese : Language.English;
    }

    // Default translation direction: Chinese -> English, otherwise English -> Chinese.
    public static Language DefaultTarget(Language source) => source switch
    {
        Language.Chinese => Language.English,
        Language.English => Language.Chinese,
        _ => Language.Chinese
    };
}
