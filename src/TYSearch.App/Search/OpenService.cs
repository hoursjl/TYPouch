using System.Diagnostics;
using System.IO;

namespace TYSearch.App.Search;

/// <summary>Opens indexed items through the Windows shell.</summary>
internal static class OpenService
{
    public static bool Open(string fullPath)
    {
        return OpenWithResult(fullPath).Success;
    }

    public static FileActionResult OpenWithResult(string fullPath)
    {
        return FileActionService.Execute(() =>
        {
            var path = FileActionService.ExistingPath(fullPath);
            // Folders always use Explorer; files keep their registered association.
            var start = CreateStartInfo(path, Directory.Exists(path));
            using var process = Process.Start(start);
            return new FileActionResult(true, null);
        });
    }

    internal static ProcessStartInfo CreateStartInfo(string path, bool isFolder) => isFolder
        ? FileActionService.ExplorerStartInfo(path, false)
        : new ProcessStartInfo(path) { UseShellExecute = true };
}
