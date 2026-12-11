using System.CommandLine;
using System.Diagnostics;
using kiota.Extension;
using kiota.Telemetry;
using Kiota.Builder;
using Kiota.Builder.Caching;
using Kiota.Builder.Configuration;
using Kiota.Builder.SearchProviders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace kiota.Handlers;

internal class KiotaDownloadCommandHandler : BaseKiotaCommandHandler
{
    public required Option<bool> YesOption
    {
        get; init;
    }
    internal SpecDownloadConfirmation DownloadConfirmation { get; init; } = new();
    private readonly KeyValuePair<string, object?>[] _commonTags =
    [
        new(TelemetryLabels.TagCommandName, "download"),
        new(TelemetryLabels.TagCommandRevision, 1)
    ];
    public required Argument<string> SearchTermArgument
    {
        get; init;
    }
    public required Option<string> VersionOption
    {
        get; init;
    }
    public required Option<string> OutputPathOption
    {
        get; init;
    }
    public required Option<bool> ClearCacheOption
    {
        get; init;
    }
    public required Option<bool> CleanOutputOption
    {
        get; init;
    }
    public required Option<bool> DisableSSLValidationOption
    {
        get; init;
    }
    public override async Task<int> InvokeAsync(ParseResult parseResult, CancellationToken cancellationToken = default)
    {
        // Span start time
        Stopwatch? stopwatch = Stopwatch.StartNew();
        var startTime = DateTimeOffset.UtcNow;
        // Get options
        string searchTerm = parseResult.GetValue(SearchTermArgument) ?? string.Empty;
        string? version0 = parseResult.GetValue(VersionOption);
        string? outputPath0 = parseResult.GetValue(OutputPathOption);
        bool cleanOutput = parseResult.GetValue(CleanOutputOption);
        bool clearCache = parseResult.GetValue(ClearCacheOption);
        bool disableSSLValidation = parseResult.GetValue(DisableSSLValidationOption);
        var logLevel = parseResult.GetResult(LogLevelOption)?.GetValueOrDefault<LogLevel>() as LogLevel?;
        var instrumentation = ServiceProvider.GetService<Instrumentation>();
        var activitySource = instrumentation?.ActivitySource;

        CreateTelemetryTags(activitySource, version0, outputPath0, cleanOutput, clearCache, disableSSLValidation,
            logLevel, out var tags);
        // Start span
        using var invokeActivity = activitySource?.StartActivity(ActivityKind.Internal, name: TelemetryLabels.SpanDownloadCommand,
            startTime: startTime,
            tags: _commonTags.ConcatNullable(tags)?.Concat(Telemetry.Telemetry.GetThreadTags()));
        // Command duration meter
        var meterRuntime = instrumentation?.CreateCommandDurationHistogram();
        if (meterRuntime is null) stopwatch = null;
        // Add this run to the command execution counter
        var tl = new TagList(_commonTags.AsSpan()).AddAll(tags.OrEmpty());
        instrumentation?.CreateCommandExecutionCounter().Add(1, tl);

        string outputPath = outputPath0.OrEmpty();
        string version = version0.OrEmpty();
        Configuration.Download.ClearCache = clearCache;
        Configuration.Download.DisableSSLValidation = disableSSLValidation;
        Configuration.Download.CleanOutput = cleanOutput;
        Configuration.Download.OutputPath = NormalizeSlashesInPath(outputPath);

        Configuration.Search.ClearCache = Configuration.Download.ClearCache;

        var (loggerFactory, logger) = GetLoggerAndFactory<KiotaSearcher>(parseResult);
        using (loggerFactory)
        {
            await CheckForNewVersionAsync(logger, cancellationToken).ConfigureAwait(false);
            LogConfiguration(logger, Configuration.Generation);

            try
            {
                var results = await SearchAsync(searchTerm, version, loggerFactory, cancellationToken).ConfigureAwait(false);
                var result = await SaveResultsAsync(searchTerm, version, results, parseResult.GetValue(YesOption), logger, cancellationToken);
                invokeActivity?.SetStatus(ActivityStatusCode.Ok);
                return result;
            }
            catch (Exception ex)
            {
                invokeActivity?.SetStatus(ActivityStatusCode.Error);
                RecordException(invokeActivity, ex);
#if DEBUG
                logger.LogCritical(ex, "error downloading a description: {exceptionMessage}", ex.Message);
                throw; // so debug tools go straight to the source of the exception when attached
#else
                logger.LogCritical("error downloading a description: {exceptionMessage}", ex.Message);
                return 1;
#endif
            }
            finally
            {
                if (stopwatch is not null) meterRuntime?.Record(stopwatch.Elapsed.TotalSeconds, tl);
            }
        }
    }
    private async Task<int> SaveResultsAsync(string searchTerm, string version, IDictionary<string, SearchResult> results, bool assumeYes, ILogger logger, CancellationToken cancellationToken)
    {
        if (!results.Any())
        {
            DisplayError("No matching result found, use the search command to find the right key");
            return 1;
        }
        else if (!string.IsNullOrEmpty(searchTerm) && searchTerm.Contains(KiotaSearcher.ProviderSeparator) && results.TryGetValue(searchTerm, out var selectedResult))
        {
            var descriptionUrl = selectedResult.DescriptionUrl;
            if (descriptionUrl is null)
            {
                logger.LogCritical("The description could not be found");
                return 1;
            }
            if (!await DownloadConfirmation.ConfirmAsync(descriptionUrl, assumeYes, cancellationToken).ConfigureAwait(false))
                return 1;
            var (path, statusCode) = await SaveResultAsync(new(searchTerm, selectedResult),
                Configuration.Download, httpClient, logger, cancellationToken).ConfigureAwait(false);
            if (statusCode == 0)
            {
                DisplaySuccess($"File successfully downloaded to {path}");
                DisplayShowHint(searchTerm, version, path);
                DisplayGenerateHint(path, string.Empty, Enumerable.Empty<string>(), Enumerable.Empty<string>());
            }
            return statusCode;
        }
        else
        {
            DisplayError("Multiple matches found, use the key to select a specific description. You can find the key by using the search command.");
            return 1;
        }
    }
    internal static async Task<(string, int)> SaveResultAsync(KeyValuePair<string, SearchResult> result, DownloadConfiguration configuration, HttpClient httpClient, ILogger logger, CancellationToken cancellationToken)
    {
        string path;
        if (result.Value.DescriptionUrl is null)
        {
            logger.LogCritical("The description could not be found");
            return (string.Empty, 1);
        }
        var descriptionUrl = result.Value.DescriptionUrl;
        try
        {
            Console.WriteLine($"output path: {configuration.OutputPath}");
            var defaultOutputPath = new DownloadConfiguration().OutputPath.Replace('/', Path.DirectorySeparatorChar);
            var defaultExtension = Path.GetExtension(defaultOutputPath)[1..];
            var fileExtension = Path.GetExtension(descriptionUrl.ToString())[1..];
            if (configuration.OutputPath.Equals(defaultOutputPath, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(fileExtension) &&
                !fileExtension.Equals(defaultExtension, StringComparison.OrdinalIgnoreCase))
                configuration.OutputPath = configuration.OutputPath[..^defaultExtension.Length] + fileExtension;
            path = Path.IsPathFullyQualified(configuration.OutputPath)
                ? configuration.OutputPath
                : Path.GetFullPath(configuration.OutputPath);
            if (string.IsNullOrEmpty(Path.GetFileName(path)))
            {
                logger.LogCritical("The output path does not contain a file name: {path}", path);
                return (path, 1);
            }
        }
        catch (Exception)
        {
            logger.LogCritical("Invalid output path: {path}", configuration.OutputPath);
            return (string.Empty, 1);
        }
        if (File.Exists(path))
        {
            if (configuration.CleanOutput)
                File.Delete(path);
            else
            {
                logger.LogCritical("Output path already exists and the clean output option was not specified: {path}", path);
                return (path, 1);
            }
        }
        if (Path.GetDirectoryName(path) is string directoryName && !Directory.Exists(directoryName))
            Directory.CreateDirectory(directoryName);

        var cacheProvider = new DocumentCachingProvider(httpClient, logger)
        {
            ClearCache = true,
        };
        await using var document = await cacheProvider.GetDocumentAsync(descriptionUrl, "download",
            DocumentCachingProvider.GetCacheFileName(descriptionUrl), cancellationToken: cancellationToken).ConfigureAwait(false);
        await using var fileStream = File.Create(path);
        await document.CopyToAsync(fileStream, cancellationToken);
        await fileStream.FlushAsync(cancellationToken);
        return (path, 0);
    }

    private static void CreateTelemetryTags(ActivitySource? activitySource, string? version,
        string? outputPath, bool cleanOutput, bool clearCache, bool disableSslValidation, LogLevel? logLevel,
        out List<KeyValuePair<string, object?>>? tags)
    {
        // set up telemetry tags
        const string redacted = TelemetryLabels.RedactedValuePlaceholder;
        tags = activitySource?.HasListeners() == true ? new List<KeyValuePair<string, object?>>(8)
            {
                new(TelemetryLabels.TagCommandSource, TelemetryLabels.CommandSourceCliValue),
                // search term is required, so it's always available
                new($"{TelemetryLabels.TagCommandParams}.search_term", redacted),
                new($"{TelemetryLabels.TagCommandParams}.clean_output", cleanOutput),
                new($"{TelemetryLabels.TagCommandParams}.clear_cache", clearCache),
                new($"{TelemetryLabels.TagCommandParams}.disable_ssl_validation", disableSslValidation),
            } : null;
        if (outputPath is not null) tags?.Add(new KeyValuePair<string, object?>($"{TelemetryLabels.TagCommandParams}.output", redacted));
        if (version is not null) tags?.Add(new KeyValuePair<string, object?>($"{TelemetryLabels.TagCommandParams}.version", redacted));
        if (logLevel is { } ll) tags?.Add(new KeyValuePair<string, object?>($"{TelemetryLabels.TagCommandParams}.log_level", ll.ToString("G")));
    }
}
