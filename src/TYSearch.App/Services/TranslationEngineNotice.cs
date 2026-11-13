using System.Globalization;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using TYSearch.Translate;

namespace TYSearch.App.Services;

// Startup availability is cached; inference retains ModelManager's full checksum validation.
internal sealed class TranslationEngineNotice(ModelManager models, string workerPath, Func<string, ModelStatus>? validate = null)
{
    private static readonly string[] PackIds = { "runtime", "opus-mt-en-zh", "opus-mt-zh-en" };
    private sealed record VerifiedState(string Fingerprint, DateTimeOffset ValidatedUtc);

    public Task<bool> IsInstalledAsync(CancellationToken token = default) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (!File.Exists(workerPath)) return false;
            var before = Fingerprint();
            if (before is null) return false;
            var cachePath = Path.Combine(models.RootDirectory, ".translation-engine-ready.json");
            try
            {
                CheckNoLinks(cachePath);
                if (File.Exists(cachePath) && new FileInfo(cachePath).Length <= 4096)
                {
                    var cached = JsonSerializer.Deserialize<VerifiedState>(File.ReadAllText(cachePath));
                    var age = cached is null ? TimeSpan.MaxValue : DateTimeOffset.UtcNow - cached.ValidatedUtc;
                    if (cached?.Fingerprint == before && age >= TimeSpan.Zero && age < TimeSpan.FromDays(7)) return true;
                }
            }
            catch (Exception error) when (Expected(error)) { /* Invalid caches require real verification. */ }
            foreach (var id in PackIds)
            {
                token.ThrowIfCancellationRequested();
                if ((validate ?? models.Validate)(id) != ModelStatus.Valid) return false;
            }
            token.ThrowIfCancellationRequested();
            // Do not cache a tree that changed while its contents were being verified.
            if (Fingerprint() != before) return false;
            string? pending = null;
            try
            {
                CheckNoLinks(cachePath);
                pending = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(pending, JsonSerializer.Serialize(new VerifiedState(before, DateTimeOffset.UtcNow)));
                File.Move(pending, cachePath, true);
                pending = null;
            }
            catch (Exception error) when (Expected(error)) { /* Read-only installs can still use a valid engine. */ }
            finally { if (pending is not null) try { File.Delete(pending); } catch (Exception error) when (Expected(error)) { } }
            return true;
        }
        catch (Exception error) when (Expected(error)) { return false; }
    }, token);

    private string? Fingerprint()
    {
        var stamp = new StringBuilder("TYsearch-engine-ready-v1\n");
        foreach (var id in PackIds)
        {
            var root = models.ModelDirectory(id);
            var metadataPath = CheckedFile(root, "model.json");
            if (!File.Exists(metadataPath) || new FileInfo(metadataPath).Length is < 1 or > 16777216) return null;
            var info = models.ReadMetadata(id);
            if (info is null || info.Id != id || info.Files is null || info.Checksums is null || info.Files.Count is < 1 or > 20000
                || info.Files.Any(string.IsNullOrWhiteSpace) || info.SourceTokenizer is null || info.TargetTokenizer is null
                || info.Files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != info.Files.Count) return null;
            var names = info.Files.Select(name => name.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (id == "runtime")
            {
                if (info.Engine != "python-runtime" || !names.Contains("python.exe")
                    || !names.Any(name => name.StartsWith("ctranslate2/", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".pyd", StringComparison.OrdinalIgnoreCase))
                    || !names.Any(name => name.StartsWith("sentencepiece/", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".pyd", StringComparison.OrdinalIgnoreCase))) return null;
            }
            else if (info.Engine != "ctranslate2" || info.Pair != (id == "opus-mt-en-zh" ? "en->zh" : "zh->en")
                || !names.Contains("model/model.bin") || !names.Contains("model/config.json")
                || !names.Contains(info.SourceTokenizer.Replace('\\', '/')) || !names.Contains(info.TargetTokenizer.Replace('\\', '/'))) return null;
            stamp.Append(id).Append(':').Append(ModelManager.ComputeSha256(metadataPath)).Append('\n');
            foreach (var relative in info.Files.OrderBy(name => name, StringComparer.Ordinal))
            {
                if (!info.Checksums.TryGetValue(relative, out var expected) || !Regex.IsMatch(expected, "\\A[0-9a-fA-F]{64}\\z")) return null;
                var file = new FileInfo(CheckedFile(root, relative));
                if (!file.Exists) return null;
                stamp.Append(relative).Append(':').Append(file.Length.ToString(CultureInfo.InvariantCulture)).Append(':')
                    .Append(file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append(':')
                    .Append(file.CreationTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp.ToString())));
    }

    private static string CheckedFile(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':')
            || relative.Split('/', '\\').Any(part => part is "" or "." or "..")) throw new ArgumentException("Invalid engine path.");
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Engine file escapes its pack.");
        CheckNoLinks(path);
        return path;
    }

    private static void CheckNoLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if (Path.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Engine paths cannot contain links.");
    }

    private static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or JsonException;

    public static Window CreatePrompt(Action openSettings)
    {
        var window = new Window
        {
            Title = "翻译引擎未安装", Width = 470, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowActivated = false, FontSize = 14
        };
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "使用翻译功能必须先下载并安装翻译引擎", TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "搜索、截图和局域网功能可继续使用。可在翻译设置中下载或离线导入。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 20) });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var install = new Button { Name = "InstallButton", Content = "打开翻译设置", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 10, 0) };
        var later = new Button { Name = "LaterButton", Content = "稍后", Padding = new Thickness(14, 7, 14, 7) };
        install.Click += (_, _) => { window.Close(); openSettings(); };
        later.Click += (_, _) => window.Close();
        buttons.Children.Add(install); buttons.Children.Add(later); panel.Children.Add(buttons);
        window.Content = panel;
        return window;
    }
}
