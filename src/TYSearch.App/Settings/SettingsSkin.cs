using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using TYSearch.App.Appearance;

namespace TYSearch.App.Settings;

// Import handling delegates all schema validation to the production skin parser.
internal static class SettingsSkin
{
    public static IReadOnlyList<string> BuiltInIds => SkinManager.BuiltInIds;
    public static ResourceDictionary BuiltIn(string id)
    {
        if (!BuiltInIds.Contains(id)) throw new ArgumentException("未知的内置皮肤。");
        var name = char.ToUpperInvariant(id[0]) + id[1..];
        return new ResourceDictionary { Source = new Uri($"/TYSearch;component/Themes/{name}.xaml", UriKind.Relative) };
    }

    private static (SkinLoadResult Result, string Json) ReadValidated(string path, string? expectedId)
    {
        const int maximumBytes = 65536;
        using var stream = File.OpenRead(path);
        if (stream.Length > maximumBytes) throw new InvalidDataException("皮肤文件不得超过 64 KB。");
        var bytes = new byte[maximumBytes + 1];
        int count = 0, read;
        while (count < bytes.Length && (read = stream.Read(bytes, count, bytes.Length - count)) > 0) count += read;
        if (count > maximumBytes) throw new InvalidDataException("皮肤文件不得超过 64 KB。");
        var json = new UTF8Encoding(false, true).GetString(bytes, 0, count).TrimStart('\uFEFF');
        var result = SkinManager.ParseCustomSkin(json, expectedId);
        if (result.UsedFallback) throw new InvalidDataException(DescribeError(result.ErrorCode));
        return (result, json);
    }

    public static (string Id, string Name, ResourceDictionary Resources) Load(string path, string? expectedId = null)
    {
        var (result, json) = ReadValidated(path, expectedId);
        using var document = JsonDocument.Parse(json);
        var name = document.RootElement.TryGetProperty("name", out var value) ? value.GetString()! : result.SkinId;
        return (result.SkinId, name, result.Resources);
    }

    // UserSkinDir is a root; SkinManager resolves root/<id>/skin.json.
    public static string Install(string sourcePath, string rootDirectory, string expectedId)
    {
        var (result, json) = ReadValidated(sourcePath, expectedId);
        var root = Path.GetFullPath(rootDirectory);
        var directory = Path.Combine(root, result.SkinId);
        var destination = Path.Combine(directory, "skin.json");
        if (Path.GetFullPath(sourcePath).Equals(destination, StringComparison.OrdinalIgnoreCase)) return root;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, json, new UTF8Encoding(false));
            File.Move(temporary, destination, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return root;
    }

    private static string DescribeError(string? code)
    {
        var parts = (code ?? "invalid_skin_json").Split(':', 2);
        var token = parts.Length == 2 ? $"（{parts[1]}）" : "";
        return parts[0] switch
        {
            "skin_too_large" => "皮肤文件不得超过 64 KB。",
            "invalid_skin_id" => "皮肤 ID 无效、与内置项重复，或在预览后发生了变化；请重新导入。",
            "invalid_color" => $"颜色令牌{token}须为 #RRGGBB 或 #AARRGGBB。",
            "missing_color" => $"缺少颜色令牌{token}。",
            "invalid_metric" => $"尺寸令牌{token}超出允许范围。",
            "invalid_font" => "字体名称无效。",
            "images_not_supported" => "当前版本不支持自定义背景图片，请将图片令牌设为 null。",
            "unknown_or_duplicate_token" => "皮肤包含未知或重复令牌。",
            "invalid_name" => "皮肤名称须为 1–128 个字符。",
            "invalid_version" => "皮肤 version 须为 1。",
            _ => "皮肤 JSON 格式无效，请按设计文档检查令牌。"
        };
    }
}
