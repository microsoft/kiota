using System;
using System.Net.Http;

namespace Kiota.Builder.Logging;

/// <summary>
/// Formats diagnostic locations without URL credentials or access parameters.
/// </summary>
public static class DiagnosticFormatter
{
    /// <summary>
    /// Removes user information, query strings and fragments from HTTP(S) locations.
    /// Local file paths are preserved.
    /// </summary>
    public static string FormatLocation(string location)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (Uri.TryCreate(location, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return new UriBuilder(uri)
            {
                UserName = string.Empty,
                Password = string.Empty,
                Query = string.Empty,
                Fragment = string.Empty,
            }.Uri.AbsoluteUri;
        }
        var trimmedLocation = location.TrimStart();
        return trimmedLocation.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ||
            trimmedLocation.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? "[REDACTED URL]" : location;
    }

    internal static HttpRequestException RedactHttpException(HttpRequestException exception)
    {
        var reason = exception.StatusCode is { } status
            ? FormattableString.Invariant($"HTTP {(int)status} ({status})")
            : exception.HttpRequestError.ToString();
        // Inner exception messages can also contain the original URL or response data.
        return new HttpRequestException(exception.HttpRequestError, $"HTTP request failed: {reason}.",
            statusCode: exception.StatusCode);
    }
}
