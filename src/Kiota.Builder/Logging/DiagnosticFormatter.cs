using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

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

    internal static OperationCanceledException RedactCancellationException(OperationCanceledException exception, string location,
        CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var safeLocation = FormatLocation(location);
        var callerCanceled = cancellationToken.IsCancellationRequested;
        var token = callerCanceled ? cancellationToken : exception.CancellationToken;
        if (!callerCanceled && (timeout.HasValue || exception.InnerException is TimeoutException))
        {
            var duration = timeout.HasValue ? FormattableString.Invariant($" after {timeout.Value.TotalSeconds} seconds") : string.Empty;
            return new TaskCanceledException($"The request to {safeLocation} timed out{duration}.", new TimeoutException(), token);
        }
        var message = $"The request to {safeLocation} was canceled.";
        return exception is TaskCanceledException
            ? new TaskCanceledException(message, null, token)
            : new OperationCanceledException(message, token);
    }
}
