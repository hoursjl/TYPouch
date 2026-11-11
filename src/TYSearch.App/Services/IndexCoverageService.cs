using System.IO;

namespace TYSearch.App.Services;

// Inspect local volumes only; Everything configuration remains authoritative.
public static class IndexCoverageService
{
    public static string Describe()
    {
        var extra = new List<string>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType == DriveType.Network)
                {
                    extra.Add(drive.Name + "（网络盘）");
                    continue;
                }
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                try
                {
                    if (drive.IsReady && !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                        extra.Add(drive.Name + "（" + drive.DriveFormat + "）");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return "已内置本地索引组件。NTFS 磁盘通过文件系统日志索引；外置盘、网络盘和非 NTFS 磁盘的覆盖范围取决于索引配置。"
            + (extra.Count == 0 ? "" : "\n请核对：" + string.Join("、", extra));
    }
}
