using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using kiota.Handlers;
using Kiota.Builder.Caching;
using Kiota.Builder.Configuration;
using Kiota.Builder.SearchProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using Xunit;

namespace Kiota.Tests;

public class DownloadCommandTests
{
    [Theory]
    [InlineData("renamed.yaml", "openapi.yaml", false)]
    [InlineData("renamed.yaml", "openapi.yaml", true)]
    [InlineData("renamed.yaml", "openapi:v1.yaml", false)]
    [InlineData("renamed.yaml", "openapi:v1.yaml", true)]
    [InlineData("openapi:v1.yaml", "openapi.yaml", false)]
    [InlineData("openapi:v1.yaml", "openapi.yaml", true)]
    public async Task DownloadsToChosenOutputUsingDescriptionCacheNameAsync(string outputFileName, string descriptionFileName, bool cleanOutput)
    {
        if (OperatingSystem.IsWindows() && outputFileName.Contains(':', StringComparison.Ordinal))
            Assert.Skip("Colon filenames are valid output paths on Unix, not Windows.");

        const string payload = "openapi: 3.0.0\ninfo:\n  title: Test API\n  version: 1.0.0";
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var outputPath = Path.Combine(temporaryDirectory, outputFileName);
            if (cleanOutput)
                await File.WriteAllTextAsync(outputPath, "previous description", TestContext.Current.CancellationToken);
            var uri = new Uri($"https://download-test.invalid/{Guid.NewGuid():N}/{descriptionFileName}");
            var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
            handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
            handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
                .Callback<HttpRequestMessage, CancellationToken>((request, _) => Assert.Equal(uri, request.RequestUri))
                .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
            using var client = new HttpClient(handler.Object);
            var result = new KeyValuePair<string, SearchResult>("test::api", new SearchResult("Test API", "", null, uri, []));
            var configuration = new DownloadConfiguration { OutputPath = outputPath, CleanOutput = cleanOutput };

            var (savedPath, statusCode) = await KiotaDownloadCommandHandler.SaveResultAsync(
                result, configuration, client, NullLogger.Instance, TestContext.Current.CancellationToken);

            Assert.Equal(0, statusCode);
            Assert.Equal(outputPath, savedPath);
            Assert.Equal(outputPath, configuration.OutputPath);
            Assert.Equal(payload, await File.ReadAllTextAsync(outputPath, TestContext.Current.CancellationToken));

            var provider = new DocumentCachingProvider(client, NullLogger.Instance);
            await using var cached = await provider.GetDocumentAsync(uri, "download", DocumentCachingProvider.GetCacheFileName(uri),
                cancellationToken: TestContext.Current.CancellationToken);
            using var reader = new StreamReader(cached);
            Assert.Equal(payload, await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
            handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
        }
        finally
        {
            Directory.Delete(temporaryDirectory, true);
        }
    }
}
