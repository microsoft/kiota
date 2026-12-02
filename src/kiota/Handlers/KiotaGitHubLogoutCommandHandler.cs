using System.CommandLine;
using System.Diagnostics;
using kiota.Extension;
using kiota.Telemetry;
using Kiota.Builder.Caching;
using Kiota.Builder.SearchProviders.GitHub.Authentication;
using Kiota.Builder.WorkspaceManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace kiota.Handlers;

internal class KiotaGitHubLogoutCommandHandler : BaseKiotaCommandHandler
{
    private readonly KeyValuePair<string, object?>[] _commonTags =
    [
        new(TelemetryLabels.TagCommandName, "logout-github"),
        new(TelemetryLabels.TagCommandRevision, 1)
    ];
    public override async Task<int> InvokeAsync(ParseResult parseResult, CancellationToken cancellationToken = default)
    {
        // Span start time
        Stopwatch? stopwatch = Stopwatch.StartNew();
        var startTime = DateTimeOffset.UtcNow;
        // Get options
        var logLevel = parseResult.GetResult(LogLevelOption)?.GetValueOrDefault<LogLevel>() as LogLevel?;
        var instrumentation = ServiceProvider.GetService<Instrumentation>();
        var activitySource = instrumentation?.ActivitySource;

        CreateTelemetryTags(activitySource, logLevel, out var tags);
        // Start span
        using var invokeActivity = activitySource?.StartActivity(ActivityKind.Internal, name: TelemetryLabels.SpanGitHubLogoutCommand,
            startTime: startTime,
            tags: _commonTags.ConcatNullable(tags)?.Concat(Telemetry.Telemetry.GetThreadTags()));
        // Command duration meter
        var meterRuntime = instrumentation?.CreateCommandDurationHistogram();
        if (meterRuntime is null) stopwatch = null;
        // Add this run to the command execution counter
        var tl = new TagList(_commonTags.AsSpan()).AddAll(tags.OrEmpty());
        instrumentation?.CreateCommandExecutionCounter().Add(1, tl);

        var (loggerFactory, logger) = GetLoggerAndFactory<TempFolderCachingAccessTokenProvider>(parseResult);
        using (loggerFactory)
        {
            await CheckForNewVersionAsync(logger, cancellationToken).ConfigureAwait(false);
            try
            {
                var deviceCodeAuthProvider = GetGitHubDeviceStorageService(logger);
                var deleted = await LogoutAsync(deviceCodeAuthProvider.TokenStorageService.Value,
                    GetGitHubPatStorageService(logger), DocumentCachingProvider.DeleteCache,
                    WorkspaceManagementService.DeleteBackups, cancellationToken).ConfigureAwait(false);
                if (deleted)
                    DisplaySuccess("Logged out successfully.");
                else
                    DisplaySuccess("Already logged out.");
                invokeActivity?.SetStatus(ActivityStatusCode.Ok);
                return 0;
            }
            catch (Exception ex)
            {
                invokeActivity?.SetStatus(ActivityStatusCode.Error);
                RecordException(invokeActivity, ex);
#if DEBUG
                logger.LogCritical(ex, "error logging out from GitHub: {exceptionMessage}", ex.Message);
                throw; // so debug tools go straight to the source of the exception when attached
#else
                logger.LogCritical("error logging out from GitHub: {exceptionMessage}", ex.Message);
                return 1;
#endif
            }
            finally
            {
                if (stopwatch is not null) meterRuntime?.Record(stopwatch.Elapsed.TotalSeconds, tl);
            }
        }
    }

    internal static async Task<bool> LogoutAsync(ITokenStorageService deviceStorage, ITokenStorageService patStorage,
        Func<CancellationToken, bool> deleteCache, Func<CancellationToken, bool> deleteBackups, CancellationToken cancellationToken)
    {
        var cacheDeletion = Task.Run(() => deleteCache(cancellationToken), cancellationToken);
        var backupDeletion = Task.Run(() => deleteBackups(cancellationToken), cancellationToken);
        var results = await Task.WhenAll(DeleteTokensAsync(deviceStorage, patStorage, cancellationToken), cacheDeletion, backupDeletion).ConfigureAwait(false);
        return results.Any(static deleted => deleted);
    }

    internal static async Task<bool> DeleteTokensAsync(ITokenStorageService deviceStorage, ITokenStorageService patStorage, CancellationToken cancellationToken)
    {
        var results = await Task.WhenAll(DeleteAsync(deviceStorage), DeleteAsync(patStorage)).ConfigureAwait(false);
        return results.Any(static deleted => deleted);

        async Task<bool> DeleteAsync(ITokenStorageService storage) =>
            await storage.DeleteTokenAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void CreateTelemetryTags(ActivitySource? activitySource, LogLevel? logLevel,
        out List<KeyValuePair<string, object?>>? tags)
    {
        // set up telemetry tags
        tags = activitySource?.HasListeners() == true ? new List<KeyValuePair<string, object?>>(2)
        {
            new(TelemetryLabels.TagCommandSource, TelemetryLabels.CommandSourceCliValue),
        } : null;
        if (logLevel is { } ll) tags?.Add(new KeyValuePair<string, object?>($"{TelemetryLabels.TagCommandParams}.log_level", ll.ToString("G")));
    }
}
