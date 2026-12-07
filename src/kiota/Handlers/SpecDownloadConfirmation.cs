namespace kiota.Handlers;

internal sealed class SpecDownloadConfirmation
{
    internal TextReader Input { get; init; } = Console.In;
    internal TextWriter Error { get; init; } = Console.Error;
    internal Func<bool> IsInputRedirected { get; init; } = () => Console.IsInputRedirected;

    internal async Task<bool> ConfirmAsync(Uri destination, bool assumeYes, CancellationToken cancellationToken)
    {
        await Error.WriteLineAsync($"OpenAPI description URL: {FormatDestination(destination)}").ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (assumeYes)
                return true;
            if (IsInputRedirected())
            {
                await Error.WriteLineAsync("Download cancelled: interactive input is required. Use --yes to confirm downloads in scripts.").ConfigureAwait(false);
                return false;
            }
            while (true)
            {
                await Error.WriteAsync("Download this OpenAPI description? [y/N] ").ConfigureAwait(false);
                await Error.FlushAsync(cancellationToken).ConfigureAwait(false);
                // Console's synchronized reader can block before returning its asynchronous operation.
                var response = await Task.Run(async () => await Input.ReadLineAsync(cancellationToken).ConfigureAwait(false), cancellationToken)
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                response = response?.Trim();
                if (string.Equals(response, "y", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(response, "yes", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (string.IsNullOrEmpty(response) ||
                    string.Equals(response, "n", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(response, "no", StringComparison.OrdinalIgnoreCase))
                {
                    await Error.WriteLineAsync("Download cancelled.").ConfigureAwait(false);
                    return false;
                }
                await Error.WriteLineAsync("Enter y or n.").ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await Error.WriteLineAsync("Download cancelled.").ConfigureAwait(false);
            return false;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            await Error.WriteLineAsync("Download cancelled: input is unavailable. Use --yes to confirm downloads in scripts.").ConfigureAwait(false);
            return false;
        }
    }

    private static string FormatDestination(Uri destination)
    {
        var builder = new UriBuilder(destination)
        {
            Scheme = destination.Scheme.ToLowerInvariant(),
            Host = destination.IdnHost.ToLowerInvariant(),
        };
        return builder.Uri.AbsoluteUri;
    }
}
