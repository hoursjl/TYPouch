using System.Net;

namespace TYSearch.Web;

// Builds and validates engine URL templates. {q} is the canonical placeholder;
// the Everything/HuoYing-era %s token is accepted for compatibility.
public static class UrlTemplate
{
    public const string CanonicalToken = "{q}";
    public const string LegacyToken = "%s";

    public static bool HasPlaceholder(string template) =>
        !string.IsNullOrEmpty(template)
        && (template.Contains(CanonicalToken, StringComparison.Ordinal)
            || template.Contains(LegacyToken, StringComparison.Ordinal));

    // Validates an engine template: absolute http(s) URL with a query placeholder.
    public static (bool Ok, string? Error) Validate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return (false, "URL template is empty.");
        }

        if (!HasPlaceholder(template))
        {
            return (false, "URL template must contain a {q} placeholder.");
        }

        var probe = template.Replace(CanonicalToken, "x").Replace(LegacyToken, "x");
        if (!Uri.TryCreate(probe, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return (false, "URL template must be an absolute http or https URL.");
        }

        return (true, null);
    }

    // Produces the final search URL. Throws on an invalid template or blank query.
    public static string Build(string template, string query)
    {
        var (ok, error) = Validate(template);
        if (!ok)
        {
            throw new ArgumentException(error, nameof(template));
        }
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Search query is empty.", nameof(query));
        }

        string encoded = WebUtility.UrlEncode(query.Trim());
        return template.Replace(CanonicalToken, encoded).Replace(LegacyToken, encoded);
    }
}
