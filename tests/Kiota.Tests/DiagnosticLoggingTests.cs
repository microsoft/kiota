using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using kiota.Handlers;
using Kiota.Builder.Configuration;
using Kiota.Builder.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kiota.Tests;

public sealed class DiagnosticLoggingTests : IDisposable
{
    private readonly string logDirectory = Path.Combine(Path.GetTempPath(), $"kiota-diagnostic-tests-{Guid.NewGuid():N}");

    [Fact]
    public void ConfigurationTraceOmitsLocationsAndOtherUntrustedStrings()
    {
        var configuration = new GenerationConfiguration
        {
            OpenAPIFilePath = "https://user:password@example.com/openapi.yaml?sig=synthetic-secret",
            ApiManifestPath = "https://example.com/apimanifest.json?sig=synthetic-secret",
            OutputPath = "synthetic-secret-output",
            ClientNamespaceName = "synthetic-secret-namespace",
            CleanOutput = true,
        };
        using (var logger = new FileLogLogger(logDirectory, LogLevel.Trace, "test"))
        {
            BaseKiotaCommandHandler.LogConfiguration(logger, configuration);
        }
        var log = File.ReadAllText(Path.Combine(logDirectory, ".kiota.log"));
        Assert.Contains("language=", log);
        Assert.Contains("cleanOutput=True", log);
        Assert.DoesNotContain("synthetic-secret", log, StringComparison.Ordinal);
        Assert.DoesNotContain("example.com", log, StringComparison.Ordinal);
        Assert.DoesNotContain("password", log, StringComparison.Ordinal);
    }

    [Fact]
    public void ExceptionEventsExcludeMessagesAndInnerExceptionPayloads()
    {
        using var activity = new Activity("synthetic-command-failure").Start();
        var exception = new InvalidOperationException("https://example.com/openapi.yaml?sig=synthetic-secret",
            new HttpRequestException("Bearer synthetic-secret"));

        BaseKiotaCommandHandler.RecordException(activity, exception);

        var entry = Assert.Single(activity.Events);
        Assert.Equal("exception", entry.Name);
        var tag = Assert.Single(entry.Tags);
        Assert.Equal("exception.type", tag.Key);
        Assert.Equal(typeof(InvalidOperationException).FullName, tag.Value);
        Assert.DoesNotContain("synthetic-secret", string.Join(" ", activity.Events.SelectMany(item => item.Tags).Select(item => item.Value)), StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(logDirectory))
            Directory.Delete(logDirectory, true);
        GC.SuppressFinalize(this);
    }
}
