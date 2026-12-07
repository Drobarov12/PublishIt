using PublishIt.Core.Configuration;

namespace PublishIt.Auth;

/// <summary>
/// Stops <c>redirect_to</c> from being used for open redirects. A URL is allowed if it is the site URL (or below it),
/// or matches PUBLISHIT_AUTH_REDIRECT_ALLOWLIST (exact, or prefix when the entry ends with <c>*</c>).
/// Anything else falls back to the site URL.
/// </summary>
public sealed class RedirectValidator(PublishItOptions options)
{
    public string Resolve(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return options.AuthSiteUrl;
        return IsAllowed(requested) ? requested : options.AuthSiteUrl;
    }

    public bool IsAllowed(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        // Fragments would clash with the tokens we append in the fragment.
        if (!string.IsNullOrEmpty(uri.Fragment)) return false;

        if (IsSameOrBelow(url, options.AuthSiteUrl)) return true;

        foreach (var entry in options.AuthRedirectAllowlist)
        {
            if (entry.EndsWith('*'))
            {
                if (url.StartsWith(entry[..^1], StringComparison.Ordinal)) return true;
            }
            else if (string.Equals(url, entry, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool IsSameOrBelow(string url, string baseUrl)
    {
        var b = baseUrl.TrimEnd('/');
        return url == b || url.StartsWith(b + "/", StringComparison.Ordinal) ||
               url.StartsWith(b + "?", StringComparison.Ordinal);
    }
}
