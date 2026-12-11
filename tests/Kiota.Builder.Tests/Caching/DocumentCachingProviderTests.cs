using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using kiota.Rpc;
using Kiota.Builder.Logging;
using Kiota.Builder.SearchProviders.GitHub.Authentication;
using Kiota.Builder.WorkspaceManagement;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using Xunit;

namespace Kiota.Builder.Caching.Tests;

public sealed class DocumentCachingProviderTests : IDisposable
{
    private readonly string temporaryDirectory = Path.Join(Path.GetTempPath(), $"kiota-cache-tests-{Guid.NewGuid():N}");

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

    [Theory]
    [InlineData("openapi:v1")]
    [InlineData("openapi*.json")]
    [InlineData("CON")]
    [InlineData("NUL.json")]
    public async Task CachesDocumentsWithNonPortableUrlFileNamesAsync(string fileName)
    {
        var uri = new Uri($"https://cache-test.invalid/{fileName}");
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
            ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => Assert.Equal(uri.AbsoluteUri, request.RequestUri!.AbsoluteUri))
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ResponsePayload) });
        using var client = new HttpClient(handler.Object);
        var provider = new DocumentCachingProvider(client, new Mock<ILogger>().Object, temporaryDirectory);
        for (var index = 0; index < 2; index++)
        {
            await using var stream = await provider.GetDocumentAsync(uri, "generation", DocumentCachingProvider.GetCacheFileName(uri),
                cancellationToken: TestContext.Current.CancellationToken);
            using var reader = new StreamReader(stream);
            Assert.Equal(ResponsePayload, await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        }
        var cachedFile = Assert.Single(Directory.GetFiles(Path.Join(temporaryDirectory, "kiota", "cache"), "*", SearchOption.AllDirectories));
        Assert.Equal(ResponsePayload, await File.ReadAllTextAsync(cachedFile, TestContext.Current.CancellationToken));
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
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

    [Theory]
    [InlineData(LogLevel.Warning)]
    [InlineData(LogLevel.Trace)]
    public async Task RedactsDownloadFailuresInLogsAndExceptionChainsAsync(LogLevel logLevel)
    {
        var uri = new Uri("https://synthetic-user:synthetic-password@cache-test.invalid:8443/openapi.yaml?sig=synthetic-query#synthetic-fragment");
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
            ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => Assert.Equal(uri.OriginalString, request.RequestUri!.OriginalString))
            .ThrowsAsync(new HttpRequestException(HttpRequestError.HttpProtocolError, $"Failed request: {uri}",
                new InvalidOperationException("Bearer synthetic-response-secret"), HttpStatusCode.Unauthorized));
        using var client = new HttpClient(handler.Object);
        var logDirectory = Path.Join(temporaryDirectory, "diagnostics");
        using (var logger = new FileLogLogger(logDirectory, logLevel, "test"))
        {
            var provider = new DocumentCachingProvider(client, logger, temporaryDirectory);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                provider.GetDocumentAsync(uri, "generation", "openapi.yaml", cancellationToken: TestContext.Current.CancellationToken));
            logger.LogCritical(exception, "error generating the client: {Message}", exception.Message);

            var httpException = Assert.IsType<HttpRequestException>(exception.InnerException);
            Assert.Equal(HttpStatusCode.Unauthorized, httpException.StatusCode);
            Assert.Equal(HttpRequestError.HttpProtocolError, httpException.HttpRequestError);
            Assert.Contains("https://cache-test.invalid:8443/openapi.yaml", exception.Message);
            Assert.Contains("401", exception.Message);
            Assert.DoesNotContain("synthetic-", exception.ToString(), StringComparison.Ordinal);
            using var activity = new Activity("synthetic-download-failure").Start();
            activity.AddException(exception);
            Assert.DoesNotContain("synthetic-", string.Join(" ", activity.Events.SelectMany(entry => entry.Tags).Select(tag => tag.Value)), StringComparison.Ordinal);
        }
        var log = await File.ReadAllTextAsync(Path.Join(logDirectory, ".kiota.log"), TestContext.Current.CancellationToken);
        Assert.Contains("https://cache-test.invalid:8443/openapi.yaml", log);
        Assert.DoesNotContain("synthetic-", log, StringComparison.Ordinal);
        handler.Protected().Verify("SendAsync", Times.Once(),
            ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    [Theory]
    [InlineData("caller", false)]
    [InlineData("caller", true)]
    [InlineData("caller-timeout", false)]
    [InlineData("caller-timeout", true)]
    [InlineData("timeout", false)]
    [InlineData("timeout", true)]
    [InlineData("other", false)]
    [InlineData("other", true)]
    public async Task RedactsCancellationInLogsAndExceptionChainsAsync(string kind, bool responseBody)
    {
        var uri = new Uri("https://synthetic-user:synthetic-password@cache-test.invalid:8443/openapi.yaml?sig=synthetic-query#synthetic-fragment");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        OperationCanceledException CreateCancellation(CancellationToken token)
        {
            if (kind.StartsWith("caller", StringComparison.Ordinal))
                cancellation.Cancel();
            Exception inner = kind.EndsWith("timeout", StringComparison.Ordinal)
                ? new TimeoutException("synthetic-timeout", new InvalidOperationException("synthetic-inner"))
                : new InvalidOperationException("synthetic-inner");
            return kind == "other"
                ? new OperationCanceledException($"Canceled request: {uri}", inner, token)
                : new TaskCanceledException($"Canceled request: {uri}", inner, token);
        }

        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new CanceledContent(CreateCancellation) };
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
            ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((request, token) =>
            {
                Assert.Equal(uri.OriginalString, request.RequestUri!.OriginalString);
                return responseBody ? Task.FromResult(response) : Task.FromException<HttpResponseMessage>(CreateCancellation(token));
            });
        using var client = new HttpClient(handler.Object);
        var logDirectory = Path.Join(temporaryDirectory, "diagnostics");
        using (var logger = new FileLogLogger(logDirectory, LogLevel.Trace, "test"))
        {
            var provider = new DocumentCachingProvider(client, logger, temporaryDirectory);
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                provider.GetDocumentAsync(uri, "generation", "openapi.yaml", cancellationToken: cancellation.Token));
            logger.LogCritical(exception, "download failed: {Message}", exception.Message);

            Assert.Contains("https://cache-test.invalid:8443/openapi.yaml", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-", exception.ToString(), StringComparison.Ordinal);
            if (kind.StartsWith("caller", StringComparison.Ordinal))
                Assert.Equal(cancellation.Token, exception.CancellationToken);
            if (kind == "other")
                Assert.IsType<OperationCanceledException>(exception);
            else
                Assert.IsType<TaskCanceledException>(exception);
            if (kind == "timeout")
            {
                Assert.IsType<TaskCanceledException>(exception);
                Assert.Contains("timed out", exception.Message, StringComparison.Ordinal);
                Assert.Null(Assert.IsType<TimeoutException>(exception.InnerException).InnerException);
            }
            else
            {
                Assert.DoesNotContain("timed out", exception.Message, StringComparison.Ordinal);
                Assert.Null(exception.InnerException);
            }

            using var activity = new Activity("synthetic-canceled-download").Start();
            activity.AddException(exception);
            Assert.DoesNotContain("synthetic-", string.Join(" ", activity.Events.SelectMany(entry => entry.Tags).Select(tag => tag.Value)), StringComparison.Ordinal);
        }
        var log = await File.ReadAllTextAsync(Path.Join(logDirectory, ".kiota.log"), TestContext.Current.CancellationToken);
        Assert.Contains("https://cache-test.invalid:8443/openapi.yaml", log, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-", log, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.Join(temporaryDirectory, "kiota", "cache"), "*", SearchOption.AllDirectories));
        handler.Protected().Verify("SendAsync", Times.Once(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
    }

    private sealed class CanceledContent(Func<CancellationToken, OperationCanceledException> createException) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken cancellationToken) =>
            Task.FromException(createException(cancellationToken));
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Theory]
    [InlineData("https://synthetic-user:synthetic-password@cache-test.invalid/openapi.yaml?sig=synthetic-query#synthetic-fragment")]
    [InlineData("http://localhost/openapi.yaml?sig=synthetic-query#synthetic-fragment")]
    public async Task RedactsSuccessfulDownloadLogsWithoutChangingRequestsAsync(string location)
    {
        var uri = new Uri(location);
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
            ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) => Assert.Equal(uri.OriginalString, request.RequestUri!.OriginalString))
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ResponsePayload) });
        using var client = new HttpClient(handler.Object);
        var logger = new FakeLogger<DocumentCachingProvider>();
        var provider = new DocumentCachingProvider(client, logger, temporaryDirectory) { Duration = TimeSpan.FromSeconds(-1) };
        for (var index = 0; index < 2; index++)
        {
            await using var result = await provider.GetDocumentAsync(uri, "generation", "openapi.yaml",
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(ResponsePayload.Length, result.Length);
        }
        Assert.NotEmpty(logger.LogEntries);
        Assert.All(logger.LogEntries, entry => Assert.DoesNotContain("synthetic-", entry.message, StringComparison.Ordinal));
        handler.Protected().Verify("SendAsync", Times.Exactly(2),
            ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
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
            Path.Join(temporaryDirectory, "kiota", "backup", "workspace.json"),
            Path.Join(temporaryDirectory, "kiota", "auth", "synthetic-token.txt"),
            Path.Join(temporaryDirectory, ".kiota", "documents", "client", "openapi.yml"),
            Path.Join(temporaryDirectory, "download", "openapi.yml"),
            Path.Join(temporaryDirectory, "generated", "client.cs"),
        };
        foreach (var file in preservedFiles)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "synthetic content", TestContext.Current.CancellationToken);
        }
        var cacheDirectory = Path.Join(temporaryDirectory, "kiota", "cache");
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CacheAccessRejectsUnprotectedTemporaryAncestorsAsync(bool swapAncestor)
    {
        var shared = Path.Join(temporaryDirectory, "shared");
        var session = Path.Join(shared, "session");
        var temporaryRoot = Path.Join(session, "temp");
        Directory.CreateDirectory(temporaryRoot);
        string? outsideSentinel = null;
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(shared);
            var security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        else
            File.SetUnixFileMode(shared, TokenCacheSecurity.DirectoryMode | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);

        if (swapAncestor)
        {
            Directory.Move(session, Path.Join(shared, "displaced"));
            var destination = Path.Join(temporaryDirectory, "outside");
            var outsideRoot = Path.Join(destination, "temp");
            Directory.CreateDirectory(outsideRoot);
            outsideSentinel = Path.Join(outsideRoot, "sentinel.json");
            await File.WriteAllTextAsync(outsideSentinel, "outside sentinel", TestContext.Current.CancellationToken);
            await CreateDirectoryLinkAsync(session, destination);
        }
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ResponsePayload) };
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        handler.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
            ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(response);
        using var client = new HttpClient(handler.Object);
        var provider = new DocumentCachingProvider(client, new Mock<ILogger>().Object, temporaryRoot);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => provider.GetDocumentAsync(
                new Uri("https://cache-test.invalid/openapi.yaml"), "generation", "openapi.yaml",
                cancellationToken: TestContext.Current.CancellationToken));
            if (outsideSentinel is not null)
                Assert.Equal("outside sentinel", await File.ReadAllTextAsync(outsideSentinel, TestContext.Current.CancellationToken));
            handler.Protected().Verify("SendAsync", Times.Never(),
                ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
        }
        finally
        {
            if (swapAncestor)
                Directory.Delete(session);
        }
    }

    [Theory]
    [InlineData("cache", false)]
    [InlineData("backup", false)]
    [InlineData("cache", true)]
    [InlineData("backup", true)]
    public async Task CleanupRejectsUnprotectedTemporaryAncestorsAsync(string subtree, bool swapAncestor)
    {
        var shared = Path.Join(temporaryDirectory, "shared");
        var session = Path.Join(shared, "session");
        var temporaryRoot = Path.Join(session, "temp");
        TokenCacheSecurity.EnsureDirectory(Path.Join(temporaryRoot, "kiota"), false);
        var target = Path.Join(temporaryRoot, "kiota", subtree);
        TokenCacheSecurity.EnsureDirectory(target, false);
        var original = Path.Join(target, "sentinel.json");
        await File.WriteAllTextAsync(original, "original sentinel", TestContext.Current.CancellationToken);
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(shared);
            var security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        else
            File.SetUnixFileMode(shared, TokenCacheSecurity.DirectoryMode | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);

        string? outside = null;
        if (swapAncestor)
        {
            var displaced = Path.Join(shared, "displaced");
            Directory.Move(session, displaced);
            original = Path.Join(displaced, "temp", "kiota", subtree, "sentinel.json");
            var destination = Path.Join(temporaryDirectory, "outside");
            var outsideRoot = Path.Join(destination, "temp");
            TokenCacheSecurity.EnsureDirectory(Path.Join(outsideRoot, "kiota"), false);
            var outsideTarget = Path.Join(outsideRoot, "kiota", subtree);
            TokenCacheSecurity.EnsureDirectory(outsideTarget, false);
            outside = Path.Join(outsideTarget, "sentinel.json");
            await File.WriteAllTextAsync(outside, "outside sentinel", TestContext.Current.CancellationToken);
            await CreateDirectoryLinkAsync(session, destination);
        }
        try
        {
            Assert.Throws<IOException>(() => DeleteTemporaryData(temporaryRoot, subtree));
            Assert.Equal("original sentinel", await File.ReadAllTextAsync(original, TestContext.Current.CancellationToken));
            if (outside is not null)
                Assert.Equal("outside sentinel", await File.ReadAllTextAsync(outside, TestContext.Current.CancellationToken));
        }
        finally
        {
            if (swapAncestor)
                Directory.Delete(session);
        }
    }

    [Theory]
    [InlineData("cache", false)]
    [InlineData("backup", false)]
    [InlineData("cache", true)]
    [InlineData("backup", true)]
    public async Task CleanupAcceptsStickyUnixAncestorsAndProtectedAliasesAsync(string subtree, bool alias)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix sticky-directory and protected symbolic-link behavior.");
            return;
        }
        var shared = Path.Join(temporaryDirectory, "shared");
        Directory.CreateDirectory(shared);
        File.SetUnixFileMode(shared, TokenCacheSecurity.DirectoryMode | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute | UnixFileMode.StickyBit);
        var temporaryRoot = Path.Join(shared, "temp");
        var destination = alias ? Path.Join(temporaryDirectory, "real-temp") : temporaryRoot;
        TokenCacheSecurity.EnsureDirectory(Path.Join(destination, "kiota"), false);
        var target = Path.Join(destination, "kiota", subtree);
        TokenCacheSecurity.EnsureDirectory(target, false);
        await File.WriteAllTextAsync(Path.Join(target, "sentinel.json"), "synthetic content", TestContext.Current.CancellationToken);
        if (alias)
            Directory.CreateSymbolicLink(temporaryRoot, destination);
        try
        {
            Assert.True(DeleteTemporaryData(temporaryRoot, subtree));
            Assert.False(Directory.Exists(target));
            Assert.True(Directory.Exists(destination));
        }
        finally
        {
            if (alias)
                Directory.Delete(temporaryRoot);
        }
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("backup")]
    public async Task CleanupRejectsMacAncestorAclMutationGrantsAsync(string subtree)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Skip("Darwin ancestor ACL rename protection.");
            return;
        }
        var temporaryRoot = Path.Join(temporaryDirectory, "temp");
        TokenCacheSecurity.EnsureDirectory(Path.Join(temporaryRoot, "kiota"), false);
        var target = Path.Join(temporaryRoot, "kiota", subtree);
        TokenCacheSecurity.EnsureDirectory(target, false);
        var sentinel = Path.Join(target, "sentinel.json");
        await File.WriteAllTextAsync(sentinel, "synthetic content", TestContext.Current.CancellationToken);
        await AddMacAclAsync(temporaryDirectory, "delete_child");

        Assert.Throws<IOException>(() => DeleteTemporaryData(temporaryRoot, subtree));
        Assert.Equal("synthetic content", await File.ReadAllTextAsync(sentinel, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("cache")]
    [InlineData("backup")]
    public async Task CleanupRejectsUnsafeSymlinkHopAncestorsAsync(string subtree)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix chained symbolic-link behavior.");
            return;
        }
        var shared = Path.Join(temporaryDirectory, "shared");
        Directory.CreateDirectory(shared);
        File.SetUnixFileMode(shared, TokenCacheSecurity.DirectoryMode | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute | UnixFileMode.StickyBit);
        var unsafeParent = Path.Join(temporaryDirectory, "unsafe");
        Directory.CreateDirectory(unsafeParent);
        File.SetUnixFileMode(unsafeParent, TokenCacheSecurity.DirectoryMode | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        var destination = Path.Join(temporaryDirectory, "real-temp");
        TokenCacheSecurity.EnsureDirectory(Path.Join(destination, "kiota"), false);
        var target = Path.Join(destination, "kiota", subtree);
        TokenCacheSecurity.EnsureDirectory(target, false);
        var sentinel = Path.Join(target, "sentinel.json");
        await File.WriteAllTextAsync(sentinel, "outside sentinel", TestContext.Current.CancellationToken);
        var intermediate = Path.Join(unsafeParent, "intermediate");
        Directory.CreateSymbolicLink(intermediate, destination);
        var temporaryRoot = Path.Join(shared, "temp");
        Directory.CreateSymbolicLink(temporaryRoot, intermediate);

        Assert.Throws<IOException>(() => DeleteTemporaryData(temporaryRoot, subtree));
        Assert.Equal("outside sentinel", await File.ReadAllTextAsync(sentinel, TestContext.Current.CancellationToken));
    }

    private static bool DeleteTemporaryData(string temporaryRoot, string subtree) =>
        subtree == "cache"
            ? DocumentCachingProvider.DeleteCache(temporaryRoot, TestContext.Current.CancellationToken)
            : WorkspaceManagementService.DeleteBackups(temporaryRoot, TestContext.Current.CancellationToken);

    [Fact]
    public async Task ReportsInvalidCacheDirectoryInsteadOfSkippingItAsync()
    {
        var kiotaDirectory = Path.Join(temporaryDirectory, "kiota");
        Directory.CreateDirectory(kiotaDirectory);
        var cachePath = Path.Join(kiotaDirectory, "cache");
        await File.WriteAllTextAsync(cachePath, "not a directory", TestContext.Current.CancellationToken);

        Assert.Throws<IOException>(() => DocumentCachingProvider.DeleteCache(temporaryDirectory, TestContext.Current.CancellationToken));
        Assert.Equal("not a directory", await File.ReadAllTextAsync(cachePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReportsCacheDeletionFailureAsync()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Windows read-only files reject deletion even when their parent is writable.");
        var cacheDirectory = Path.Join(temporaryDirectory, "kiota", "cache");
        Directory.CreateDirectory(cacheDirectory);
        var cacheFile = Path.Join(cacheDirectory, "response.json");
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
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RejectsDirectoryLinksAndPreservesWorkspaceAsync(int level)
    {
        var link = level switch
        {
            0 => Path.Join(temporaryDirectory, "kiota"),
            1 => Path.Join(temporaryDirectory, "kiota", "cache"),
            _ => Path.Join(temporaryDirectory, "kiota", "cache", "search"),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var workspace = Path.Join(temporaryDirectory, "workspace");
        Directory.CreateDirectory(workspace);
        var description = Path.Join(workspace, "openapi.yml");
        await File.WriteAllTextAsync(description, ResponsePayload, TestContext.Current.CancellationToken);
        await CreateDirectoryLinkAsync(link, workspace);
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

    private static async Task CreateDirectoryLinkAsync(string link, string destination)
    {
        if (OperatingSystem.IsWindows())
        {
            var startInfo = new ProcessStartInfo(Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add($"New-Item -ItemType Junction -Path '{link.Replace("'", "''", StringComparison.Ordinal)}' -Target '{destination.Replace("'", "''", StringComparison.Ordinal)}' -ErrorAction Stop | Out-Null");
            using var process = Process.Start(startInfo);
            Assert.NotNull(process);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, process.ExitCode);
        }
        else
            Directory.CreateSymbolicLink(link, destination);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("..\\outside")]
    [InlineData("folder/file")]
    [InlineData("folder\\file")]
    [InlineData("/outside")]
    [InlineData("C:\\outside")]
    [InlineData("C:outside")]
    [InlineData("\\\\server\\share")]
    [InlineData("\\\\?\\C:\\outside")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(" ")]
    [InlineData("name.")]
    [InlineData("name ")]
    [InlineData("file.json:stream")]
    [InlineData("CON")]
    [InlineData("NUL.json")]
    [InlineData("COM1.json")]
    [InlineData("LPT\u00B2.txt")]
    [InlineData("CON .json")]
    public async Task RejectsUnsafeComponentsBeforeAnyIoAsync(string component)
    {
        var handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        handler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        using var client = new HttpClient(handler.Object);
        var provider = new DocumentCachingProvider(client, new Mock<ILogger>().Object, temporaryDirectory);
        var uri = new Uri("https://cache-test.invalid/description.json");

        await Assert.ThrowsAsync<ArgumentException>(() => provider.GetDocumentAsync(uri, component, "description.json", cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.GetDocumentAsync(uri, "generation", component, cancellationToken: TestContext.Current.CancellationToken));

        handler.Protected().Verify("SendAsync", Times.Never(), ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>());
        Assert.False(Directory.Exists(temporaryDirectory));
    }

    private async Task<string> PopulateCacheAsync(DocumentCachingProvider provider)
    {
        await using var result = await provider.GetDocumentAsync(new Uri("https://cache-test.invalid/description.json"),
            "generation", "description.json", cancellationToken: TestContext.Current.CancellationToken);
        return Assert.Single(Directory.GetFiles(Path.Join(temporaryDirectory, "kiota", "cache"), "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusesAndRefreshesDiskCacheAsync(bool clearCache)
    {
        var provider = new DocumentCachingProvider(HttpClientInstance.Value, new Mock<ILogger>().Object, temporaryDirectory);
        var target = await PopulateCacheAsync(provider);
        await File.WriteAllTextAsync(target, "cached payload", TestContext.Current.CancellationToken);
        if (OperatingSystem.IsWindows())
        {
            var file = new FileInfo(target);
            var security = file.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.ReadData, AccessControlType.Allow));
            file.SetAccessControl(security);
        }
        else
            File.SetUnixFileMode(target, TokenCacheSecurity.FileMode | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var noNetworkHandler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        noNetworkHandler.Protected().Setup("Dispose", ItExpr.IsAny<bool>());
        using var noNetworkClient = new HttpClient(noNetworkHandler.Object);
        var readerProvider = new DocumentCachingProvider(noNetworkClient, new Mock<ILogger>().Object, temporaryDirectory);
        await using (var cached = await readerProvider.GetDocumentAsync(new Uri("https://cache-test.invalid/description.json"),
            "generation", "description.json", cancellationToken: TestContext.Current.CancellationToken))
        using (var reader = new StreamReader(cached))
            Assert.Equal("cached payload", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));

        provider.ClearCache = clearCache;
        if (!clearCache)
            provider.Duration = TimeSpan.FromSeconds(-1);
        await using var refreshed = await provider.GetDocumentAsync(new Uri("https://cache-test.invalid/description.json"),
            "generation", "description.json", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ResponsePayload, await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(target)!));
        TokenCacheSecurity.ValidateFile(target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturnsDownloadedContentWhenCachedStreamPreventsReplacementAsync(bool clearCache)
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Windows readers without delete sharing prevent cache replacement.");
        var provider = new DocumentCachingProvider(HttpClientInstance.Value, new Mock<ILogger>().Object, temporaryDirectory);
        var target = await PopulateCacheAsync(provider);
        await File.WriteAllTextAsync(target, "cached payload", TestContext.Current.CancellationToken);
        await using var heldStream = await provider.GetDocumentAsync(new Uri("https://cache-test.invalid/description.json"),
            "generation", "description.json", cancellationToken: TestContext.Current.CancellationToken);
        provider.ClearCache = clearCache;
        if (!clearCache)
            provider.Duration = TimeSpan.FromSeconds(-1);

        await using var downloaded = await provider.GetDocumentAsync(new Uri("https://cache-test.invalid/description.json"),
            "generation", "description.json", cancellationToken: TestContext.Current.CancellationToken);
        using var reader = new StreamReader(downloaded);
        Assert.Equal(ResponsePayload, await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        using var heldReader = new StreamReader(heldStream);
        Assert.Equal("cached payload", await heldReader.ReadToEndAsync(TestContext.Current.CancellationToken));
        Assert.Equal("cached payload", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
        Assert.Equal([target], Directory.GetFiles(Path.GetDirectoryName(target)!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllowsReadOnlyMacAclForLegacyCacheButNotCredentialsAsync(bool clearCache)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Skip("Darwin extended ACL compatibility.");
            return;
        }
        var provider = new DocumentCachingProvider(HttpClientInstance.Value, new Mock<ILogger>().Object, temporaryDirectory);
        var target = await PopulateCacheAsync(provider);
        await File.WriteAllTextAsync(target, "cached payload", TestContext.Current.CancellationToken);
        await AddMacAclAsync(target, "read,readattr,readextattr,readsecurity");

        TokenCacheSecurity.ValidateFile(target, privateFile: false);
        Assert.Throws<IOException>(() => TokenCacheSecurity.ValidateFile(target));
        Assert.Throws<IOException>(() =>
        {
            using var stream = TokenCacheSecurity.OpenRead(target);
        });
        await using (var cached = await provider.GetDocumentAsync(new Uri("https://cache-test.invalid/description.json"),
            "generation", "description.json", cancellationToken: TestContext.Current.CancellationToken))
        using (var reader = new StreamReader(cached))
            Assert.Equal("cached payload", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));

        provider.ClearCache = clearCache;
        if (!clearCache)
            provider.Duration = TimeSpan.FromSeconds(-1);
        await using var refreshed = await provider.GetDocumentAsync(new Uri("https://cache-test.invalid/description.json"),
            "generation", "description.json", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponsePayload, await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
        TokenCacheSecurity.ValidateFile(target);
    }

    [Fact]
    public async Task NewlyCreatedMacCacheFileHasNoInheritedAclAsync()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Skip("Darwin extended ACL inheritance.");
            return;
        }
        var directory = Path.Join(temporaryDirectory, "kiota", "cache");
        TokenCacheSecurity.EnsureDirectory(directory, false);
        await AddMacAclAsync(directory, "read,readattr,readextattr,readsecurity,file_inherit");
        var target = Path.Join(directory, "response.json");

        await using (var stream = TokenCacheSecurity.CreateFile(target))
        {
            TokenCacheSecurity.ValidateFile(target);
            await stream.WriteAsync("response payload"u8.ToArray(), TestContext.Current.CancellationToken);
        }
        Assert.Equal("response payload", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("write")]
    [InlineData("append")]
    [InlineData("delete")]
    [InlineData("writeattr")]
    [InlineData("writeextattr")]
    [InlineData("writesecurity")]
    [InlineData("chown")]
    [InlineData("read,write")]
    public async Task RejectsMacAclMutationGrantsOnHttpCacheAsync(string permissions)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Skip("Darwin extended ACL write protection.");
            return;
        }
        var provider = new DocumentCachingProvider(HttpClientInstance.Value, new Mock<ILogger>().Object, temporaryDirectory);
        var target = await PopulateCacheAsync(provider);
        await AddMacAclAsync(target, permissions);

        Assert.Throws<IOException>(() => TokenCacheSecurity.ValidateFile(target, privateFile: false));
        Assert.Throws<IOException>(() =>
        {
            using var stream = TokenCacheSecurity.OpenRead(target, privateFile: false);
        });
        await Assert.ThrowsAsync<IOException>(() => provider.GetDocumentAsync(new Uri("https://cache-test.invalid/description.json"),
            "generation", "description.json", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(ResponsePayload, await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
    }

    [SupportedOSPlatform("macos")]
    private static async Task AddMacAclAsync(string target, string permissions)
    {
        var originalMode = File.GetUnixFileMode(target);
        var startInfo = new ProcessStartInfo("chmod") { UseShellExecute = false };
        startInfo.ArgumentList.Add("+a");
        startInfo.ArgumentList.Add($"everyone allow {permissions}");
        startInfo.ArgumentList.Add(target);
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, process.ExitCode);
        Assert.Equal(originalMode, File.GetUnixFileMode(target));
    }

    [Theory]
    [InlineData(0, "hit")]
    [InlineData(0, "miss")]
    [InlineData(0, "expired")]
    [InlineData(0, "clear")]
    [InlineData(1, "hit")]
    [InlineData(1, "miss")]
    [InlineData(1, "expired")]
    [InlineData(1, "clear")]
    [InlineData(2, "hit")]
    [InlineData(2, "miss")]
    [InlineData(2, "expired")]
    [InlineData(2, "clear")]
    [InlineData(3, "hit")]
    [InlineData(3, "miss")]
    [InlineData(3, "expired")]
    [InlineData(3, "clear")]
    public async Task RejectsLinkedCacheAncestorsForEveryAccessModeAsync(int level, string mode)
    {
        var provider = new DocumentCachingProvider(HttpClientInstance.Value, new Mock<ILogger>().Object, temporaryDirectory);
        var target = await PopulateCacheAsync(provider);
        var link = level switch
        {
            0 => Path.Join(temporaryDirectory, "kiota"),
            1 => Path.Join(temporaryDirectory, "kiota", "cache"),
            2 => Path.GetDirectoryName(Path.GetDirectoryName(target))!,
            _ => Path.GetDirectoryName(target)!,
        };
        var destination = Path.Join(temporaryDirectory, "workspace");
        var relativeFile = Path.GetRelativePath(link, target);
        Directory.Move(link, destination);
        var outsideFile = Path.Join(destination, relativeFile);
        if (mode == "miss")
            File.Delete(outsideFile);
        else
        {
            await File.WriteAllTextAsync(outsideFile, "outside sentinel", TestContext.Current.CancellationToken);
            if (mode == "expired")
                File.SetLastWriteTimeUtc(outsideFile, DateTime.UtcNow.AddHours(-2));
        }
        provider.ClearCache = mode == "clear";
        await CreateDirectoryLinkAsync(link, destination);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => provider.GetDocumentAsync(new Uri("https://cache-test.invalid/description.json"),
                "generation", "description.json", cancellationToken: TestContext.Current.CancellationToken));
            if (mode == "miss")
                Assert.False(File.Exists(outsideFile));
            else
                Assert.Equal("outside sentinel", await File.ReadAllTextAsync(outsideFile, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsFileLinksIncludingDanglingLinksAsync(bool dangling)
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Unix file symlinks; Windows directory-junction coverage exercises all cache ancestors.");
        var provider = new DocumentCachingProvider(HttpClientInstance.Value, new Mock<ILogger>().Object, temporaryDirectory);
        var target = await PopulateCacheAsync(provider);
        File.Delete(target);
        var outsideFile = Path.Join(temporaryDirectory, "outside.json");
        if (!dangling)
            await File.WriteAllTextAsync(outsideFile, "outside sentinel", TestContext.Current.CancellationToken);
        File.CreateSymbolicLink(target, outsideFile);
        try
        {
            foreach (var mode in new[] { "hit", "expired", "clear" })
            {
                provider.ClearCache = mode == "clear";
                provider.Duration = mode == "expired" ? TimeSpan.FromSeconds(-1) : TimeSpan.FromHours(1);
                await Assert.ThrowsAsync<IOException>(() => provider.GetDocumentAsync(new Uri("https://cache-test.invalid/description.json"),
                    "generation", "description.json", cancellationToken: TestContext.Current.CancellationToken));
            }
            Assert.Throws<IOException>(() => DocumentCachingProvider.DeleteCache(temporaryDirectory, TestContext.Current.CancellationToken));
            if (dangling)
                Assert.False(File.Exists(outsideFile));
            else
                Assert.Equal("outside sentinel", await File.ReadAllTextAsync(outsideFile, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsUntrustedWritePermissionsAsync(bool directory)
    {
        var provider = new DocumentCachingProvider(HttpClientInstance.Value, new Mock<ILogger>().Object, temporaryDirectory);
        var target = await PopulateCacheAsync(provider);
        var unsafePath = directory ? Path.Join(temporaryDirectory, "kiota") : target;
        if (OperatingSystem.IsWindows())
        {
            var sid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            if (directory)
            {
                var info = new DirectoryInfo(unsafePath);
                var security = info.GetAccessControl();
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.WriteData, AccessControlType.Allow));
                info.SetAccessControl(security);
            }
            else
            {
                var info = new FileInfo(unsafePath);
                var security = info.GetAccessControl();
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.AppendData, AccessControlType.Allow));
                info.SetAccessControl(security);
            }
        }
        else
            File.SetUnixFileMode(unsafePath, (directory ? TokenCacheSecurity.DirectoryMode : TokenCacheSecurity.FileMode) | UnixFileMode.OtherWrite);

        await Assert.ThrowsAsync<IOException>(() => provider.GetDocumentAsync(new Uri("https://cache-test.invalid/description.json"),
            "generation", "description.json", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(ResponsePayload, await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
        if (directory)
            Assert.Throws<IOException>(() => DocumentCachingProvider.DeleteCache(temporaryDirectory, TestContext.Current.CancellationToken));
        else
            Assert.True(DocumentCachingProvider.DeleteCache(temporaryDirectory, TestContext.Current.CancellationToken));
    }
}
