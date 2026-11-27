using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace TYPouch.FlyingMouse;

public enum ClipboardKind { Content, Files }
public sealed record ClipboardSnapshot(ClipboardKind Kind, IReadOnlyDictionary<string, byte[]> Formats, string[] Paths);
public sealed record ClipboardBundle(Guid Id, ClipboardKind Kind, string Path, long Length, string Hash)
{
    public const int MaxEntries = 4096;
    public const long MaxContent = 64L * 1024 * 1024;
    public const long ArchiveOverhead = 4 * 1024 * 1024;
    public static readonly IReadOnlySet<string> ContentFormats = new HashSet<string> { "text", "html", "rtf", "dib", "dibv5", "png" };
    public static bool ValidLength(ClipboardKind kind, long length) =>
        length > 0 && (kind == ClipboardKind.Files || length <= MaxContent + ArchiveOverhead);

    public static ClipboardBundle Create(ClipboardSnapshot snapshot, string directory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Directory.CreateDirectory(directory);
        string path = System.IO.Path.Combine(directory, "bundle.zip");
        try
        {
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
            {
                long total = 0; int count = 0;
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                void Add(string source, string name)
                {
                    token.ThrowIfCancellationRequested(); AssertLocalPath(source);
                    bool folder = Directory.Exists(source);
                    ValidateName(name, allowShortcuts: true);
                    if (!names.Add(name) || ++count > MaxEntries) throw new InvalidDataException("剪贴板项目重复或超过 4096 项。");
                    var entry = zip.CreateEntry("files/" + name + (folder ? "/" : ""), CompressionLevel.NoCompression);
                    if (folder)
                    {
                        foreach (string child in Directory.EnumerateFileSystemEntries(source)) Add(child, name + "/" + System.IO.Path.GetFileName(child));
                    }
                    else
                    {
                        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                        using var target = entry.Open(); CopyExact(input, target, input.Length, token);
                    }
                }
                if (snapshot.Kind == ClipboardKind.Files)
                {
                    if (snapshot.Paths.Length == 0 || snapshot.Formats.Count != 0) throw new InvalidDataException("文件剪贴板无效。");
                    foreach (string root in snapshot.Paths) Add(root, System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(root)));
                }
                else
                {
                    if (snapshot.Kind != ClipboardKind.Content || snapshot.Formats.Count == 0 || snapshot.Paths.Length != 0) throw new InvalidDataException("内容剪贴板无效。");
                    foreach (var (name, bytes) in snapshot.Formats)
                    {
                        ValidateContent(name, bytes); total += bytes.Length;
                        if (total > MaxContent) throw new InvalidDataException("一次剪贴板内容最多 64 MiB。");
                        using var target = zip.CreateEntry("content/" + name, CompressionLevel.NoCompression).Open(); target.Write(bytes);
                    }
                }
            }
            using var stream = File.OpenRead(path);
            if (!ValidLength(snapshot.Kind, stream.Length)) throw new InvalidDataException("剪贴板数据过大。");
            return new(Guid.NewGuid(), snapshot.Kind, path, stream.Length, Convert.ToHexString(SHA256.HashDataAsync(stream, token).GetAwaiter().GetResult()));
        }
        catch { File.Delete(path); throw; }
    }

    public static ClipboardSnapshot Extract(string archive, string directory, ClipboardKind kind, CancellationToken token, bool allowShortcuts = false)
    {
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(kind)) throw new InvalidDataException("未知剪贴板类型。");
        using var input = File.OpenRead(archive);
        bool files = kind == ClipboardKind.Files;
        if (!ValidLength(kind, input.Length)) throw new InvalidDataException("剪贴板数据过大。");
        ValidateDirectory(input, files);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        if (zip.Entries.Count is < 1 or > MaxEntries) throw new InvalidDataException("剪贴板项目数量无效。");
        var names = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase); long total = 0;
        string prefix = kind == ClipboardKind.Files ? "files/" : "content/";
        // Validate the complete namespace before creating any destination file.
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("剪贴板类型不一致。");
            bool folder = entry.FullName.EndsWith('/'); string name = entry.FullName[prefix.Length..].TrimEnd('/');
            ValidateName(name, allowShortcuts);
            if (!names.TryAdd(name, folder) || (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 || (folder && entry.Length != 0)) throw new InvalidDataException("剪贴板路径重复或包含链接。");
            if (kind == ClipboardKind.Content && (folder || !ContentFormats.Contains(name) || entry.Length > (name is "text" or "html" or "rtf" ? 4 * 1024 * 1024 : MaxContent))) throw new InvalidDataException("剪贴板格式无效。");
            long available = (files ? input.Length : MaxContent) - total;
            if (entry.Length < 0 || entry.Length > available || files && entry.CompressedLength != entry.Length)
                throw new InvalidDataException("归档文件大小无效。");
            total += entry.Length;
        }
        foreach (string name in names.Keys)
        {
            int slash = name.IndexOf('/');
            while (slash >= 0)
            {
                if (!names.TryGetValue(name[..slash], out bool folder) || !folder) throw new InvalidDataException("剪贴板目录缺失或与文件冲突。");
                slash = name.IndexOf('/', slash + 1);
            }
        }
        Directory.CreateDirectory(directory); AssertLocalPath(directory);
        var formats = new Dictionary<string, byte[]>();
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested(); string name = entry.FullName[prefix.Length..].TrimEnd('/');
            using var source = entry.Open();
            if (kind == ClipboardKind.Content)
            {
                using var bytes = new MemoryStream(); CopyExact(source, bytes, entry.Length, token);
                var value = bytes.ToArray(); ValidateContent(name, value); formats.Add(name, value);
            }
            else
            {
                string target = System.IO.Path.Combine(directory, name.Replace('/', System.IO.Path.DirectorySeparatorChar));
                if (names[name]) Directory.CreateDirectory(target);
                else
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!); AssertLocalPath(System.IO.Path.GetDirectoryName(target)!);
                    using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None); CopyExact(source, output, entry.Length, token);
                }
            }
        }
        return new(kind, formats, kind == ClipboardKind.Files ? names.Keys.Where(n => !n.Contains('/')).Select(n => System.IO.Path.Combine(directory, n)).ToArray() : []);
    }

    public static void ValidateContent(string name, byte[] bytes)
    {
        if (!ContentFormats.Contains(name) || bytes.Length == 0 || bytes.LongLength > (name is "text" or "html" or "rtf" ? 4 * 1024 * 1024 : MaxContent)) throw new InvalidDataException("剪贴板内容格式或大小无效。");
        if (name == "text" && (bytes.Length % 2 != 0 || bytes.Length < 2 || bytes[^1] != 0 || bytes[^2] != 0)) throw new InvalidDataException("Unicode 剪贴板缺少终止符。");
        if (name is "dib" or "dibv5")
        {
            if (bytes.Length < 40) throw new InvalidDataException("位图头无效。");
            int header = BitConverter.ToInt32(bytes), width = BitConverter.ToInt32(bytes, 4), height = BitConverter.ToInt32(bytes, 8);
            if (name == "dibv5" && header != 124) throw new InvalidDataException("CF_DIBV5 必须包含完整 V5 头。");
            if (header == 124 && (bytes.Length < 124 || BitConverter.ToUInt32(bytes, 112) != 0 || BitConverter.ToUInt32(bytes, 116) != 0 ||
                BitConverter.ToUInt32(bytes, 56) is not (0 or 0x73524742 or 0x57696E20))) throw new InvalidDataException("不传输位图链接或嵌入颜色配置。");
            int bits = BitConverter.ToUInt16(bytes, 14), compression = BitConverter.ToInt32(bytes, 16); long rows = Math.Abs((long)height);
            bool rgb = compression == 0 || (compression == 3 && bits == 32 && header is 108 or 124 && bytes.Length >= header &&
                BitConverter.ToUInt32(bytes, 40) == 0x00FF0000 && BitConverter.ToUInt32(bytes, 44) == 0x0000FF00 && BitConverter.ToUInt32(bytes, 48) == 0x000000FF &&
                BitConverter.ToUInt32(bytes, 52) is 0 or 0xFF000000);
            if (header is not (40 or 108 or 124) || width <= 0 || rows == 0 || width * rows > 16000000 || bits is not (24 or 32) ||
                BitConverter.ToUInt16(bytes, 12) != 1 || !rgb || header + ((width * (long)bits + 31) / 32 * 4) * rows > bytes.Length)
                throw new InvalidDataException("只支持有界的 24/32 位 RGB 剪贴板位图。");
        }
        if (name == "png" && (bytes.Length < 33 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) is 0 or > 16000 ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) is 0 or > 16000 ||
            (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) * System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)) > 16000000))
            throw new InvalidDataException("PNG 剪贴板图片无效或过大。");
    }
    public static void ValidateName(string path, bool allowShortcuts = false)
    {
        if (path.Length is < 1 or > 2000) throw new InvalidDataException("剪贴板路径长度无效。");
        foreach (string part in path.Split('/'))
        {
            string stem = part.Split('.')[0].ToUpperInvariant();
            if (part.Length is < 1 or > 240 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                (!allowShortcuts && part.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) ||
                part.Any(c => c < 32 || "<>:\"\\|?*".Contains(c)) || stem is "CON" or "PRN" or "AUX" or "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && ("123456789¹²³".Contains(stem[3])))) throw new InvalidDataException("剪贴板包含不安全的 Windows 文件名。");
        }
    }
    public static void AssertLocalPath(string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        if (full.StartsWith("\\\\", StringComparison.Ordinal)) throw new InvalidDataException("剪贴板不自动读取网络路径。");
        if (new DriveInfo(System.IO.Path.GetPathRoot(full)!).DriveType == DriveType.Network) throw new InvalidDataException("剪贴板不自动读取映射网络盘。");
        for (string? current = full; !string.IsNullOrEmpty(current); current = System.IO.Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("剪贴板不传输符号链接或重解析目录。");
    }
    private static void ValidateDirectory(FileStream input, bool allowZip64)
    {
        // Validate sizes and entry count before ZipArchive loads the central directory.
        byte[] tail = new byte[(int)Math.Min(input.Length, 65557)];
        input.Position = input.Length - tail.Length; input.ReadExactly(tail);
        for (int i = tail.Length - 22; i >= 0; i--)
        {
            if (BitConverter.ToUInt32(tail, i) != 0x06054B50 || i + 22 + BitConverter.ToUInt16(tail, i + 20) != tail.Length) continue;
            long end = input.Length - tail.Length + i;
            long entries = BitConverter.ToUInt16(tail, i + 10);
            long size = BitConverter.ToUInt32(tail, i + 12), offset = BitConverter.ToUInt32(tail, i + 16);
            if (BitConverter.ToUInt16(tail, i + 4) != 0 || BitConverter.ToUInt16(tail, i + 6) != 0 ||
                BitConverter.ToUInt16(tail, i + 8) != entries)
                throw new InvalidDataException("归档分卷或目录无效。");
            if (allowZip64 && (entries == ushort.MaxValue || size == uint.MaxValue || offset == uint.MaxValue))
                (entries, size, offset, end) = ReadZip64Directory(input, end);
            long maxDirectorySize = allowZip64 ? (long)MaxEntries * (46 + 3 * ushort.MaxValue) : ArchiveOverhead;
            if (entries is < 1 or > MaxEntries || size < 0 || size > maxDirectorySize || offset < 0 || offset != end - size)
                throw new InvalidDataException("归档中央目录无效或过大。");
            input.Position = offset;
            int actual = 0; byte[] header = new byte[46];
            while (input.Position < end)
            {
                if (end - input.Position < header.Length) throw new InvalidDataException("归档目录被截断。");
                input.ReadExactly(header);
                if (BitConverter.ToUInt32(header) != 0x02014B50 || ++actual > entries ||
                    allowZip64 && BitConverter.ToUInt16(header, 10) != 0)
                    throw new InvalidDataException("归档条目格式或数量无效。");
                int extra = BitConverter.ToUInt16(header, 28) + BitConverter.ToUInt16(header, 30) + BitConverter.ToUInt16(header, 32);
                if (extra > end - input.Position) throw new InvalidDataException("归档目录被截断。");
                input.Position += extra;
            }
            if (actual != entries) throw new InvalidDataException("归档条目数量不符。");
            input.Position = 0;
            return;
        }
        throw new InvalidDataException("归档缺少有效目录。");
    }

    private static (long Entries, long Size, long Offset, long End) ReadZip64Directory(FileStream input, long end)
    {
        if (end < 76) throw new InvalidDataException("ZIP64 目录不完整。");
        Span<byte> locator = stackalloc byte[20];
        input.Position = end - locator.Length; input.ReadExactly(locator);
        long record = BitConverter.ToInt64(locator[8..]);
        if (BitConverter.ToUInt32(locator) != 0x07064B50 || BitConverter.ToUInt32(locator[4..]) != 0 ||
            BitConverter.ToUInt32(locator[16..]) != 1 || record < 0 || record > end - 76)
            throw new InvalidDataException("ZIP64 目录定位无效。");
        Span<byte> header = stackalloc byte[56];
        input.Position = record; input.ReadExactly(header);
        long entries = BitConverter.ToInt64(header[32..]);
        if (BitConverter.ToUInt32(header) != 0x06064B50 || BitConverter.ToInt64(header[4..]) != end - 32 - record ||
            BitConverter.ToUInt32(header[16..]) != 0 || BitConverter.ToUInt32(header[20..]) != 0 ||
            BitConverter.ToInt64(header[24..]) != entries)
            throw new InvalidDataException("ZIP64 目录记录无效。");
        return (entries, BitConverter.ToInt64(header[40..]), BitConverter.ToInt64(header[48..]), record);
    }

    public static void CopyExact(Stream source, Stream target, long length, CancellationToken token)
    {
        byte[] buffer = new byte[65536];
        while (length > 0)
        {
            token.ThrowIfCancellationRequested(); int got = source.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
            if (got == 0) throw new EndOfStreamException("剪贴板数据不完整。");
            target.Write(buffer, 0, got); length -= got;
        }
    }
}
