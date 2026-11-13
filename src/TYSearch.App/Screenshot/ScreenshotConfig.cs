namespace TYSearch.App.Config;

public sealed class ScreenshotConfig
{
    // Feature consent is independent of the saved shortcut preference.
    public bool FeatureEnabled { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Ctrl { get; set; } = true;
    public bool Alt { get; set; } = true;
    public bool Shift { get; set; }
    public bool Win { get; set; }
    public int VirtualKey { get; set; } = 'P';
    public string OcrEngine { get; set; } = "rapid";

    internal uint ModifierMask => (Alt ? 1u : 0) | (Ctrl ? 2u : 0) | (Shift ? 4u : 0) | (Win ? 8u : 0);

    internal string? Validate(SearchToggleConfig search, TranslationConfig translation)
    {
        if (OcrEngine is not ("rapid" or "wx")) return "请选择 RapidOCR 或 wxOCR 文字识别引擎。";
        if (!FeatureEnabled || !Enabled) return null;
        if (ModifierMask == 0 || (VirtualKey != 0x20 && VirtualKey is not (>= 'A' and <= 'Z')))
            return "截图快捷键须包含修饰键和 A–Z 字母或空格。";
        if (search.Enabled && search.VirtualKey == VirtualKey && search.ModifierMask == ModifierMask)
            return "截图快捷键与搜索栏快捷键重复，请更换其中一个。";
        if (translation.SelectionHotkeyEnabled && translation.SelectionVirtualKey == VirtualKey
            && SearchToggleConfig.GetModifierMask(translation.SelectionModifiers) == ModifierMask)
            return "截图快捷键与选区翻译快捷键重复，请更换其中一个。";
        return null;
    }
}
