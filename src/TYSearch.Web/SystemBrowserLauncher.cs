using System.Diagnostics;

namespace TYSearch.Web;

// Opens http(s) URLs through the Windows shell (system default browser).
public static class SystemBrowserLauncher
{
    public static (bool Ok, string? Error) Open(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return (false, "Only http and https URLs can be opened.");
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static (bool Ok, string? Error) OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return (false, "Invalid URL.");
        }
        return Open(uri);
    }
}
