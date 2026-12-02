using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using Xunit;

namespace Kiota.Builder.Caching.Tests;

public sealed class DocumentCachingProviderTests : IDisposable
{
    private readonly string temporaryDirectory = Path.Combine(Path.GetTempPath(), $"kiota-cache-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(temporaryDirectory))
            Directory.Delete(temporaryDirectory, true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task DefensiveProgrammingAsync()
    {
        using var client = new HttpClient();
        var mockLogger = new Mock<ILogger>().Object;

        Assert.Throws<ArgumentNullException>(() => new DocumentCachingProvider(null, null));
        Assert.Throws<ArgumentNullException>(() => new DocumentCachingProvider(client, null));
        Assert.Throws<ArgumentNullException>(() => new DocumentCachingProvider(null, mockLogger));

        var provider = new DocumentCachingProvider(client, mockLogger);
        await Assert.ThrowsAsync<ArgumentNullException>(() => provider.GetDocumentAsync(null, null, null, cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentNullException>(() => provider.GetDocumentAsync(new Uri("https://localhost"), null, null, cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentNullException>(() => provider.GetDocumentAsync(new Uri("https://localhost"), "foo", null, cancellationToken: TestContext.Current.CancellationToken));
    }
    private const string ResponsePayload = @"{
  ""headers"": {
    ""Accept"": ""text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.7"", 
    ""Accept-Encoding"": ""gzip, deflate, br"", 
    ""Accept-Language"": ""en-US,en;q=0.9,fr;q=0.8"", 
    ""Host"": ""httpbin.org"", 
    ""Sec-Ch-Ua"": ""\""Not.A/Brand\"";v=\""8\"", \""Chromium\"";v=\""114\"", \""Microsoft Edge\"";v=\""114\"""", 
    ""Sec-Ch-Ua-Mobile"": ""?0"", 
    ""Sec-Ch-Ua-Platform"": ""\""Windows\"""", 
    ""Sec-Fetch-Dest"": ""document"", 
    ""Sec-Fetch-Mode"": ""navigate"", 
    ""Sec-Fetch-Site"": ""none"", 
    ""Sec-Fetch-User"": ""?1"", 
    ""Upgrade-Insecure-Requests"": ""1"", 
    ""User-Agent"": ""Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36 Edg/114.0.1823.51"", 
    ""X-Amzn-Trace-Id"": ""Root=1-64944685-218f4c485cb4eae87e33ab7e""
  }
}";
    private static readonly Lazy<HttpClient> HttpClientInstance = new(() =>
    {
        var handlerMock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handlerMock
        .Protected()
        // Setup the PROTECTED method to mock
        .Setup<Task<HttpResponseMessage>>(
            "SendAsync",
            ItExpr.IsAny<HttpRequestMessage>(),
            ItExpr.IsAny<CancellationToken>()
        )
        // prepare the expected response of the mocked http call
        .ReturnsAsync(() => new HttpResponseMessage()
        {
            StatusCode = HttpStatusCode.OK,
            Content = new StringContent(ResponsePayload, new MediaTypeHeaderValue("application/json")),
        })
        .Verifiable();
        return new HttpClient(handlerMock.Object);
    });
    [Fact]
    public async Task GetsCachedAsync()
    {
        var client = HttpClientInstance.Value; //not disposed on purpose
        var mockLogger = new Mock<ILogger>().Object;
        var provider = new DocumentCachingProvider(client, mockLogger, temporaryDirectory);
        await using var result = await provider.GetDocumentAsync(new Uri("https://localhost/foo.json"), "foo", "bar.json", cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(ResponsePayload.Length, result.Length);
    }
    [Fact]
    public async Task GetsWhenCacheIsOutdatedAsync()
    {
        var client = HttpClientInstance.Value; //not disposed on purpose
        var mockLogger = new Mock<ILogger>().Object;
        var provider = new DocumentCachingProvider(client, mockLogger, temporaryDirectory);
        await using var result1 = await provider.GetDocumentAsync(new Uri("https://localhost/foo.json"), "foo", "bar.json", cancellationToken: TestContext.Current.CancellationToken);
        provider.Duration = TimeSpan.FromMilliseconds(-1);
        await using var result2 = await provider.GetDocumentAsync(new Uri("https://localhost/foo.json"), "foo", "bar.json", cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(result2);
        Assert.Equal(ResponsePayload.Length, result2.Length);
    }
    [Fact]
    public async Task GetsWhenCacheIsClearedAsync()
    {
        var client = HttpClientInstance.Value; //not disposed on purpose
        var mockLogger = new Mock<ILogger>().Object;
        var provider = new DocumentCachingProvider(client, mockLogger, temporaryDirectory);
        await using var result1 = await provider.GetDocumentAsync(new Uri("https://localhost/foo.json"), "foo", "bar.json", cancellationToken: TestContext.Current.CancellationToken);
        provider.ClearCache = true;
        await using var result2 = await provider.GetDocumentAsync(new Uri("https://localhost/foo.json"), "foo", "bar.json", cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(result2);
        Assert.Equal(ResponsePayload.Length, result2.Length);
    }

    [Fact]
    public async Task DeletesAllResponseCachesButPreservesOtherFilesAsync()
    {
        var provider = new DocumentCachingProvider(HttpClientInstance.Value, new Mock<ILogger>().Object, temporaryDirectory);
        foreach (var category in new[] { "generation", "download", "manifests", "search" })
        {
            await using var result = await provider.GetDocumentAsync(new Uri("https://cache-test.invalid/private.json"),
                category, "description.json", cancellationToken: TestContext.Current.CancellationToken);
        }
        var preservedFiles = new[]
        {
            Path.Combine(temporaryDirectory, "kiota", "backup", "workspace.json"),
            Path.Combine(temporaryDirectory, "kiota", "auth", "synthetic-token.txt"),
            Path.Combine(temporaryDirectory, ".kiota", "documents", "client", "openapi.yml"),
            Path.Combine(temporaryDirectory, "download", "openapi.yml"),
            Path.Combine(temporaryDirectory, "generated", "client.cs"),
        };
        foreach (var file in preservedFiles)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "synthetic content", TestContext.Current.CancellationToken);
        }
        var cacheDirectory = Path.Combine(temporaryDirectory, "kiota", "cache");
        Assert.Equal(4, Directory.GetFiles(cacheDirectory, "*", SearchOption.AllDirectories).Length);

        Assert.True(DocumentCachingProvider.DeleteCache(temporaryDirectory, TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(cacheDirectory));
        foreach (var file in preservedFiles)
            Assert.Equal("synthetic content", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.False(DocumentCachingProvider.DeleteCache(temporaryDirectory, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DoesNotCreateMissingCacheWhenLoggingOut()
    {
        Assert.False(DocumentCachingProvider.DeleteCache(temporaryDirectory, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(temporaryDirectory));
    }

    [Fact]
    public async Task ReportsInvalidCacheDirectoryInsteadOfSkippingItAsync()
    {
        var kiotaDirectory = Path.Combine(temporaryDirectory, "kiota");
        Directory.CreateDirectory(kiotaDirectory);
        var cachePath = Path.Combine(kiotaDirectory, "cache");
        await File.WriteAllTextAsync(cachePath, "not a directory", TestContext.Current.CancellationToken);

        Assert.Throws<IOException>(() => DocumentCachingProvider.DeleteCache(temporaryDirectory, TestContext.Current.CancellationToken));
        Assert.Equal("not a directory", await File.ReadAllTextAsync(cachePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReportsCacheDeletionFailureAsync()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Windows read-only files reject deletion even when their parent is writable.");
        var cacheDirectory = Path.Combine(temporaryDirectory, "kiota", "cache");
        Directory.CreateDirectory(cacheDirectory);
        var cacheFile = Path.Combine(cacheDirectory, "response.json");
        await File.WriteAllTextAsync(cacheFile, ResponsePayload, TestContext.Current.CancellationToken);
        File.SetAttributes(cacheFile, FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => DocumentCachingProvider.DeleteCache(temporaryDirectory, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.SetAttributes(cacheFile, FileAttributes.Normal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsDirectoryLinksAndPreservesWorkspaceAsync(bool nested)
    {
        var link = Path.Combine(temporaryDirectory, "kiota", "cache");
        if (nested)
            link = Path.Combine(link, "search");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var workspace = Path.Combine(temporaryDirectory, "workspace");
        Directory.CreateDirectory(workspace);
        var description = Path.Combine(workspace, "openapi.yml");
        await File.WriteAllTextAsync(description, ResponsePayload, TestContext.Current.CancellationToken);
        if (OperatingSystem.IsWindows())
        {
            var startInfo = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add($"New-Item -ItemType Junction -Path '{link.Replace("'", "''", StringComparison.Ordinal)}' -Target '{workspace.Replace("'", "''", StringComparison.Ordinal)}' -ErrorAction Stop | Out-Null");
            using var process = Process.Start(startInfo);
            Assert.NotNull(process);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, process.ExitCode);
        }
        else
            Directory.CreateSymbolicLink(link, workspace);
        try
        {
            Assert.Throws<IOException>(() => DocumentCachingProvider.DeleteCache(temporaryDirectory, TestContext.Current.CancellationToken));
            Assert.Equal(ResponsePayload, await File.ReadAllTextAsync(description, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(link);
        }
    }
}
