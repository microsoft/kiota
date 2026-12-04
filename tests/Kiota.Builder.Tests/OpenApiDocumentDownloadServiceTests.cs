using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using kiota.Rpc;
using Kiota.Builder;
using Kiota.Builder.Configuration;
using Kiota.Builder.Extensions;
using Microsoft.OpenApi;
using Xunit;

namespace Kiota.Builder.Tests.OpenApiExtensions;

public sealed class OpenApiDocumentDownloadServiceTests : IDisposable
{
    private readonly HttpClient _httpClient = new();
    private const string DocumentContentWithNoServer = @"openapi: 3.0.0
info:
  title: Graph Users
  version: 0.0.0
tags: []
paths:
  /users:
    get:
      operationId: getUsers
      parameters: []
      responses:
        '200':
          description: The request has succeeded.
          content:
            application/json:
              schema:
                type: object";

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    [Fact]
    public async Task GetDocumentFromStreamAsyncTest_IncludeKiotaValidationRulesInConfig()
    {
        var generationConfig = new GenerationConfiguration
        {
            PluginTypes = [PluginType.APIPlugin],
            IncludeKiotaValidationRules = true
        };
        var fakeLogger = new FakeLogger<OpenApiDocumentDownloadService>();

        using var inputDocumentStream = CreateMemoryStreamFromString(DocumentContentWithNoServer);
        var documentDownloadService = new OpenApiDocumentDownloadService(_httpClient, fakeLogger);
        var document = await documentDownloadService.GetDocumentFromStreamAsync(inputDocumentStream, generationConfig, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(document);
        //There should be a log entry for the no server rule
        var logEntryForNoServerRule = fakeLogger.LogEntries
            .Where(l => l.message.StartsWith("OpenAPI warning: #/ - A servers entry (v3) or host + basePath + schemes properties (v2) was not present in the OpenAPI description"));
        Assert.Single(logEntryForNoServerRule);
    }

    [Fact]
    public async Task GetDocumentFromStreamAsyncTest_No_IncludeKiotaValidationRulesInConfig()
    {
        var generationConfig = new GenerationConfiguration
        {
            PluginTypes = [PluginType.APIPlugin],
            IncludeKiotaValidationRules = false
        };
        var fakeLogger = new FakeLogger<OpenApiDocumentDownloadService>();

        using var inputDocumentStream = CreateMemoryStreamFromString(DocumentContentWithNoServer);
        var documentDownloadService = new OpenApiDocumentDownloadService(_httpClient, fakeLogger);
        var document = await documentDownloadService.GetDocumentFromStreamAsync(inputDocumentStream, generationConfig, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(document);
        //There should be no log entry for the no server rule
        var logEntryForNoServerRule = fakeLogger.LogEntries
            .Where(l => l.message.StartsWith("OpenAPI warning: #/ - A servers entry (v3) or host + basePath + schemes properties (v2) was not present in the OpenAPI description"));
        Assert.Empty(logEntryForNoServerRule);
    }

    [Fact]
    public async Task GetDocumentFromStreamAsync_LogsSpecificationPathWhenParsingThrows()
    {
        const string brokenDocument = """
{
  "openapi": "3.0.1",
  "info": {
    "title": "Repro API",
    "version": "1.0.0"
  },
  "paths": {},
  "components": {
    "schemas": {
      "ItemStatus": {
        "type": "string",
        "enum": [
          "Active",
          "Archived"
        ],
        "x-ms-enum-flags": []
      }
    }
  }
}
""";

        var generationConfig = new GenerationConfiguration
        {
            OpenAPIFilePath = "repro-broken.json"
        };
        var fakeLogger = new FakeLogger<OpenApiDocumentDownloadService>();

        using var inputDocumentStream = CreateMemoryStreamFromString(brokenDocument);
        var documentDownloadService = new OpenApiDocumentDownloadService(_httpClient, fakeLogger);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            documentDownloadService.GetDocumentFromStreamAsync(inputDocumentStream, generationConfig, cancellationToken: TestContext.Current.CancellationToken));

        var parsingLogEntry = fakeLogger.LogEntries
            .Where(l => l.message.Contains("Error parsing specification", StringComparison.OrdinalIgnoreCase));

        var logEntry = Assert.Single(parsingLogEntry);
        Assert.Contains("repro-broken.json", logEntry.message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetDocumentFromStreamAsyncTest_Default_IncludeKiotaValidationRulesInConfig()
    {
        var generationConfig = new GenerationConfiguration
        {
            PluginTypes = [PluginType.APIPlugin],
        };
        var fakeLogger = new FakeLogger<OpenApiDocumentDownloadService>();

        using var inputDocumentStream = CreateMemoryStreamFromString(DocumentContentWithNoServer);
        var documentDownloadService = new OpenApiDocumentDownloadService(_httpClient, fakeLogger);
        var document = await documentDownloadService.GetDocumentFromStreamAsync(inputDocumentStream, generationConfig, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(document);
        //There should be no log entry for the no server rule
        var logEntryForNoServerRule = fakeLogger.LogEntries
            .Where(l => l.message.StartsWith("OpenAPI warning: #/ - A servers entry (v3) or host + basePath + schemes properties (v2) was not present in the OpenAPI description"));
        Assert.Empty(logEntryForNoServerRule);
    }

    [Fact]
    public async Task DoesNotLoadExternalReferencesByDefault()
    {
        var generationConfig = new GenerationConfiguration
        {
            OpenAPIFilePath = "https://example.com/openapi.yaml",
        };
        var fakeLogger = new FakeLogger<OpenApiDocumentDownloadService>();

        using var inputDocumentStream = CreateMemoryStreamFromString("""
openapi: 3.0.0
info:
  title: External refs
  version: 0.0.0
paths: {}
components:
  schemas:
    Pet:
      $ref: 'https://contoso.com/schemas/pet.yaml#/components/schemas/Pet'
""");
        var documentDownloadService = new OpenApiDocumentDownloadService(_httpClient, fakeLogger);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            documentDownloadService.GetDocumentFromStreamAsync(inputDocumentStream, generationConfig, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AllowedExternalOriginsLoadMatchingReferences()
    {
        var generationConfig = new GenerationConfiguration
        {
            OpenAPIFilePath = "https://example.com/openapi.yaml",
            AllowedExternalOrigins = ["https://contoso.com/schemas/*"],
        };
        var fakeLogger = new FakeLogger<OpenApiDocumentDownloadService>();

        using var inputDocumentStream = CreateMemoryStreamFromString("""
openapi: 3.0.0
info:
  title: External refs
  version: 0.0.0
paths: {}
components:
  schemas:
    Pet:
      $ref: 'https://contoso.com/schemas/pet.yaml#/components/schemas/Pet'
""");
        using var handler = new ResponseHandler();
        var documentDownloadService = new OpenApiDocumentDownloadService(_httpClient, fakeLogger) { ExternalReferencesHandler = handler };

        var document = await documentDownloadService.GetDocumentFromStreamAsync(inputDocumentStream, generationConfig, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(document);
    }

    [Fact]
    public async Task AllowedExternalOriginsDoNotFollowRedirectsToOtherOrigins()
    {
        var generationConfig = new GenerationConfiguration
        {
            OpenAPIFilePath = "https://example.com/openapi.yaml",
            AllowedExternalOrigins = ["https://contoso.com/schemas/*"],
        };
        using var inputDocumentStream = CreateMemoryStreamFromString("""
openapi: 3.0.0
info:
  title: External refs
  version: 0.0.0
paths: {}
components:
  schemas:
    Pet:
      $ref: 'https://contoso.com/schemas/pet.yaml#/components/schemas/Pet'
""");
        using var handler = new ResponseHandler(new() { ["https://contoso.com/schemas/pet.yaml"] = "https://fabrikam.com/pet.yaml" });
        var documentDownloadService = new OpenApiDocumentDownloadService(_httpClient, new FakeLogger<OpenApiDocumentDownloadService>()) { ExternalReferencesHandler = handler };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            documentDownloadService.GetDocumentFromStreamAsync(inputDocumentStream, generationConfig, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(["https://contoso.com/schemas/pet.yaml"], handler.RequestedUris);
    }

    [Theory]
    [InlineData("https://fabrikam.com/pet.yaml")]
    [InlineData("https://contoso.com/other/pet.yaml")]
    [InlineData("http://contoso.com/schemas/pet.yaml")]
    [InlineData("file:///schemas/pet.yaml")]
    [InlineData("https://contoso.com/schemas/../private/pet.yaml")]
    [InlineData("https://contoso.com:443/schemas/../private/pet.yaml")]
    public async Task AllowedExternalOriginsStreamLoaderRejectsRedirects(string redirectTarget)
    {
        using var handler = new ResponseHandler(new() { ["https://contoso.com/schemas/pet.yaml"] = redirectTarget });
        using var httpClient = new HttpClient(handler);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["https://contoso.com/schemas/*", "https://contoso.com:443/schemas/*", "http://contoso.com/schemas/*", "file:///schemas/*"]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri("https://contoso.com/schemas/pet.yaml"),
            TestContext.Current.CancellationToken));
        Assert.Equal(["https://contoso.com/schemas/pet.yaml"], handler.RequestedUris);
    }

    [Theory]
    [InlineData("https://contoso.com:443/schemas/*", "https://contoso.com:443/schemas/v2/pet.yaml")]
    [InlineData("https://contoso.com:443/schemas/*", "https://contoso.com/schemas/v2/pet.yaml")]
    [InlineData("https://contoso.com", "https://contoso.com")]
    [InlineData("https://contoso.com?version=*", "https://contoso.com?version=2")]
    public async Task AllowedExternalOriginsStreamLoaderFollowsRedirectsMatchingEquivalentOrigins(string allowedOrigin, string redirectTarget)
    {
        using var handler = new ResponseHandler(new() { ["https://contoso.com/schemas/pet.yaml"] = redirectTarget });
        using var httpClient = new HttpClient(handler);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["https://contoso.com/schemas/pet.yaml", allowedOrigin]);

        await using var stream = await loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri("https://contoso.com/schemas/pet.yaml"),
            TestContext.Current.CancellationToken);

        Assert.NotNull(stream);
        Assert.Equal(2, handler.RequestedUris.Count);
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderAppliesTimeoutToAllRedirects()
    {
        using var handler = new ResponseHandler(new()
        {
            ["https://contoso.com/schemas/pet.yaml"] = "https://contoso.com/schemas/1.yaml",
            ["https://contoso.com/schemas/1.yaml"] = "https://contoso.com/schemas/2.yaml",
            ["https://contoso.com/schemas/2.yaml"] = "https://contoso.com/schemas/3.yaml",
            ["https://contoso.com/schemas/3.yaml"] = "https://contoso.com/schemas/4.yaml",
        }, TimeSpan.FromMilliseconds(300));
        using var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(700) };
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["https://contoso.com/schemas/*"]);

        await Assert.ThrowsAsync<TaskCanceledException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri("https://contoso.com/schemas/pet.yaml"),
            TestContext.Current.CancellationToken));
        Assert.True(handler.RequestedUris.Count < 5);
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderAppliesTimeoutToResponseBody()
    {
        using var handler = new StalledBodyHandler();
        using var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(500) };
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["https://contoso.com/schemas/*"]);

        await Assert.ThrowsAsync<TaskCanceledException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri("https://contoso.com/schemas/pet.yaml"),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderFollowsAllowedRedirects()
    {
        using var handler = new ResponseHandler(new()
        {
            ["https://contoso.com/schemas/pet.yaml"] = "https://zap.contoso.com/schemas/pet.yaml",
            ["https://zap.contoso.com/schemas/pet.yaml"] = "v2/pet.yaml",
        });
        using var httpClient = new HttpClient(handler);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["https://contoso.com/schemas/*", "https://*.contoso.com/schemas/*"]);

        await using var stream = await loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri("https://contoso.com/schemas/pet.yaml"),
            TestContext.Current.CancellationToken);

        Assert.NotNull(stream);
        Assert.Equal(["https://contoso.com/schemas/pet.yaml", "https://zap.contoso.com/schemas/pet.yaml", "https://zap.contoso.com/schemas/v2/pet.yaml"], handler.RequestedUris);
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderFollowsAllowedRedirectsWithoutBaseUrl()
    {
        using var handler = new ResponseHandler(new() { ["https://contoso.com/schemas/pet.yaml"] = "https://contoso.com/schemas/v2/pet.yaml" });
        using var httpClient = new HttpClient(handler);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["https://contoso.com/schemas/*"]);

        await using var stream = await loader.LoadAsync(
            new Uri(OpenApiConstants.BaseRegistryUri),
            new Uri("https://contoso.com/schemas/pet.yaml"),
            TestContext.Current.CancellationToken);

        Assert.NotNull(stream);
        Assert.Equal(["https://contoso.com/schemas/pet.yaml", "https://contoso.com/schemas/v2/pet.yaml"], handler.RequestedUris);
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderLimitsRedirects()
    {
        using var handler = new ResponseHandler(new() { ["https://contoso.com/schemas/pet.yaml"] = "https://contoso.com/schemas/pet.yaml" });
        using var httpClient = new HttpClient(handler);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["https://contoso.com/schemas/*"]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri("https://contoso.com/schemas/pet.yaml"),
            TestContext.Current.CancellationToken));
        Assert.Equal(11, handler.RequestedUris.Count);
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderImplementsOpenApiLoader()
    {
        using var httpClient = new HttpClient(new ResponseHandler());
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["https://contoso.com/schemas/*"]);

        await using var stream = await loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri("https://contoso.com/schemas/pet.yaml"),
            TestContext.Current.CancellationToken);
        Assert.NotNull(stream);
    }

    [Theory]
    // a wildcard placed before the path must not consume the delimiters that end the authority, otherwise it
    // completes the match with text taken from a later URI component and hosts outside the intended set are allowed.
    [InlineData("https://*.contoso.com/*", "https://evil.attacker.com/x/.contoso.com/y.json")]
    [InlineData("https://*.contoso.com/*", "https://evil.attacker.com/x/.contoso.com/")]
    [InlineData("http://*.contoso.com/*", "http://127.0.0.1:8080/x/.contoso.com/y")]
    [InlineData("http://*.contoso.com/*", "http://169.254.169.254/x/.contoso.com/")]
    [InlineData("https://contoso.com/schemas/*", "https://evil.attacker.com/https://contoso.com/schemas/pet.yaml")]
    // a wildcard scheme must not reach into the path either
    [InlineData("*://contoso.com/*", "https://evil.attacker.com/x://contoso.com/y")]
    // credentials in the authority must not disguise the real host
    [InlineData("https://*.contoso.com/*", "https://zap.contoso.com@evil.attacker.com/schemas/pet.yaml")]
    // the wildcard must not cross the scheme or the port
    [InlineData("https://*.contoso.com/*", "http://zap.contoso.com/schemas/pet.yaml")]
    [InlineData("https://*.contoso.com/*", "https://zap.contoso.com:8443/schemas/pet.yaml")]
    // the authority is delimited the same way whatever the case of the scheme
    [InlineData("HTTPS://*.contoso.com/*", "https://evil.attacker.com/x/.contoso.com/y.json")]
    // a host pattern without a scheme is not a URI pattern and matches nothing
    [InlineData("*.contoso.com", "https://zap.contoso.com/schemas/pet.yaml")]
    [InlineData("*.contoso.com", "https://evil.attacker.com/x/.contoso.com")]
    public async Task AllowedExternalOriginsStreamLoaderRejectsAuthorityBypass(string allowedOrigin, string externalReference)
    {
        using var httpClient = new HttpClient(new ResponseHandler());
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [allowedOrigin]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri(externalReference),
            TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("https://contoso.com/schemas/*", "https://contoso.com/schemas/../private/pet.yaml")]
    [InlineData("https://contoso.com/schemas/*", "https://contoso.com/schemas/%2e%2e/private/pet.yaml")]
    [InlineData("https://contoso.com:443/schemas/*", "https://contoso.com/schemas/../private/pet.yaml")]
    [InlineData("https://contoso.com:443/schemas/*", "https://contoso.com:443/schemas/../private/pet.yaml")]
    [InlineData("https://contoso.com/my schemas/*", "https://contoso.com/my schemas/../private/pet.yaml")]
    [InlineData("https://contoso.com/schemas/%2E%2E/*", "https://contoso.com/private/pet.yaml")]
    [InlineData("*://contoso.com/schemas/*", "https://contoso.com/schemas/../private/pet.yaml")]
    [InlineData("https://contoso.com:*/schemas/*", "https://contoso.com:443/schemas/../private/pet.yaml")]
    public async Task AllowedExternalOriginsStreamLoaderRejectsReferencesLeavingAllowedPath(string allowedOrigin, string externalReference)
    {
        using var handler = new ResponseHandler();
        using var httpClient = new HttpClient(handler);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [allowedOrigin]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri(externalReference),
            TestContext.Current.CancellationToken));
        Assert.Empty(handler.RequestedUris);
    }

    [Theory]
    [InlineData("https://*.contoso.com/*", "https://zap.contoso.com/schemas/pet.yaml")]
    [InlineData("https://*.contoso.com/*", "https://zap.nested.contoso.com/schemas/pet.yaml")]
    [InlineData("HTTPS://*.contoso.com/*", "https://zap.contoso.com/schemas/pet.yaml")]
    [InlineData("https://*/schemas/*", "https://anything.example.com/schemas/pet.yaml")]
    [InlineData("https://contoso.com/schemas/*", "https://contoso.com/schemas/pet.yaml")]
    [InlineData("https://contoso.com/schemas/*", "https://contoso.com/schemas/nested/pet.yaml")]
    [InlineData("https://contoso.com/schemas/*", "https://contoso.com/schemas/v1/../v2/pet.yaml")]
    // exact entries match the resolved reference
    [InlineData("https://contoso.com/schemas/v1/../v2/pet.yaml", "https://contoso.com/schemas/v1/../v2/pet.yaml")]
    [InlineData("https://contoso.com/schemas/pet model.yaml", "https://contoso.com/schemas/pet model.yaml")]
    [InlineData("https://contoso.com/schemas/pét.yaml", "https://contoso.com/schemas/pét.yaml")]
    // wildcard entries match the resolved reference too
    [InlineData("https://contoso.com/my schemas/*", "https://contoso.com/my schemas/pet.yaml")]
    [InlineData("https://contoso.com/pét/*", "https://contoso.com/pét/pet.yaml")]
    [InlineData("https://*.contoso.com/my schemas/*", "https://zap.contoso.com/my schemas/pet.yaml")]
    [InlineData("https://contoso.com:8443/schemas/*", "https://contoso.com:8443/schemas/pet.yaml")]
    // encoded unreserved characters are decoded like in the resolved reference
    [InlineData("https://contoso.com/%73chemas/*", "https://contoso.com/%73chemas/pet.yaml")]
    [InlineData("https://contoso.com/%73chemas/*", "https://contoso.com/schemas/pet.yaml")]
    [InlineData("https://contoso.com/schemas/pet%2E*", "https://contoso.com/schemas/pet.yaml")]
    [InlineData("https://contoso.com/%7Euser/*", "https://contoso.com/~user/pet.yaml")]
    // a port wildcard also matches the default port, which the resolved reference drops
    [InlineData("https://contoso.com:*/schemas/*", "https://contoso.com:443/schemas/pet.yaml")]
    [InlineData("https://contoso.com:*/schemas/*", "https://contoso.com/schemas/pet.yaml")]
    [InlineData("http://contoso.com:*/schemas/*", "http://contoso.com:80/schemas/pet.yaml")]
    [InlineData("https://contoso.com:*/schemas/*", "https://contoso.com:8443/schemas/pet.yaml")]
    // a scheme wildcard is written like an http or https pattern
    [InlineData("*://contoso.com/my schemas/*", "https://contoso.com/my schemas/pet.yaml")]
    [InlineData("*://contoso.com/%73chemas/*", "http://contoso.com/schemas/pet.yaml")]
    [InlineData("http*://contoso.com/my schemas/*", "https://contoso.com/my schemas/pet.yaml")]
    [InlineData("*://contoso.com", "https://contoso.com")]
    // wildcards from the path onwards keep matching any character, the destination is already pinned by then
    [InlineData("https://*.contoso.com/schemas/pet.yaml?version=*", "https://zap.contoso.com/schemas/pet.yaml?version=2")]
    // a query or a fragment can follow the authority without a path, and its wildcard is not bounded either
    [InlineData("https://contoso.com?next=*", "https://contoso.com?next=schemas/pet.yaml")]
    [InlineData("https://*.contoso.com#*", "https://zap.contoso.com#schemas/pet.yaml")]
    [InlineData("https://user1@contoso.com/schemas/*", "https://user1@contoso.com/schemas/pet.yaml")]
    public async Task AllowedExternalOriginsStreamLoaderAllowsMatchingOrigins(string allowedOrigin, string externalReference)
    {
        using var httpClient = new HttpClient(new ResponseHandler());
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [allowedOrigin]);

        await using var stream = await loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri(externalReference),
            TestContext.Current.CancellationToken);

        Assert.NotNull(stream);
    }

    [Fact]
    public async Task AllowedExternalOriginsWildcardAllowsAnyExternalReference()
    {
        using var httpClient = new HttpClient(new ResponseHandler());
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["*"]);

        await using var stream = await loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri("https://contoso.com/schemas/pet.yaml"),
            TestContext.Current.CancellationToken);

        Assert.NotNull(stream);
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderAllowsFullLocalPaths()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDirectory);
            tempDirectory = FileSystemPathExtensions.ResolveFinalPath(tempDirectory);
            var schemaPath = Path.Combine(tempDirectory, "schemas", "pet.yaml");
            Directory.CreateDirectory(Path.GetDirectoryName(schemaPath)!);
            await File.WriteAllTextAsync(schemaPath, "type: object", TestContext.Current.CancellationToken);
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [schemaPath]);

            await using var stream = await loader.LoadAsync(
                new Uri(Path.Combine(tempDirectory, "openapi.yaml")),
                new Uri(schemaPath),
                TestContext.Current.CancellationToken);

            Assert.NotNull(stream);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderAllowsWildcardFileUris()
    {
        var tempDirectory = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDirectory);
            tempDirectory = FileSystemPathExtensions.ResolveFinalPath(tempDirectory);
            var schemaPath = Path.Join(tempDirectory, "schemas", "pet.yaml");
            Directory.CreateDirectory(Path.GetDirectoryName(schemaPath)!);
            await File.WriteAllTextAsync(schemaPath, "type: object", TestContext.Current.CancellationToken);
            using var httpClient = new HttpClient(new ResponseHandler());
            var allowedOrigin = new Uri(Path.Join(tempDirectory, "schemas", "*")).AbsoluteUri;
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [allowedOrigin]);

            await using var stream = await loader.LoadAsync(
                new Uri(Path.Join(tempDirectory, "openapi.yaml")),
                new Uri(schemaPath),
                TestContext.Current.CancellationToken);

            Assert.NotNull(stream);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderAllowsRelativePathPatterns()
    {
        var relativeDirectory = Path.GetRandomFileName();
        var schemaPath = Path.Combine(Directory.GetCurrentDirectory(), relativeDirectory, "schemas", "pet.yaml");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(schemaPath)!);
            await File.WriteAllTextAsync(schemaPath, "type: object", TestContext.Current.CancellationToken);
            using var httpClient = new HttpClient(new ResponseHandler());
            var allowedOrigin = Path.Combine(relativeDirectory, "schemas", "*");
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [allowedOrigin]);

            await using var stream = await loader.LoadAsync(
                new Uri(Path.Combine(Directory.GetCurrentDirectory(), "openapi.yaml")),
                new Uri($"{relativeDirectory}/schemas/pet.yaml", UriKind.Relative),
                TestContext.Current.CancellationToken);

            Assert.NotNull(stream);
        }
        finally
        {
            var tempDirectory = Path.Combine(Directory.GetCurrentDirectory(), relativeDirectory);
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData("relative", false, "%2e%2e/outside.yaml")]
    [InlineData("relative", false, "%2E%2E/outside.yaml")]
    [InlineData("relative", false, ".%2e/outside.yaml")]
    [InlineData("relative", false, "%2e./outside.yaml")]
    [InlineData("relative", false, "%2e%2e%2foutside.yaml")]
    [InlineData("relative", false, "%2e%2e%5coutside.yaml")]
    [InlineData("relative", false, "../outside.yaml")]
    [InlineData("absolute", false, "%2e%2e/outside.yaml")]
    [InlineData("absolute", true, "%2e%2e/outside.yaml")]
    [InlineData("uri", false, "%2e%2e/outside.yaml")]
    [InlineData("uri", true, "%2e%2e/outside.yaml")]
    [InlineData("uri", true, "../outside.yaml")]
    public async Task AllowedExternalOriginsStreamLoaderRejectsLocalTraversal(string allowedOriginKind, bool absoluteReference, string referencePath)
    {
        var relativeDirectory = Path.GetRandomFileName();
        var tempDirectory = Path.Join(Directory.GetCurrentDirectory(), relativeDirectory);
        var allowedDirectory = Path.Join(tempDirectory, "safe");
        try
        {
            Directory.CreateDirectory(allowedDirectory);
            await File.WriteAllTextAsync(Path.Join(tempDirectory, "outside.yaml"), "type: object", TestContext.Current.CancellationToken);
            var allowedOrigin = allowedOriginKind switch
            {
                "absolute" => Path.Join(allowedDirectory, "*"),
                "uri" => new Uri(Path.Join(allowedDirectory, "*")).AbsoluteUri,
                _ => Path.Join(relativeDirectory, "safe", "*"),
            };
            var reference = absoluteReference ?
                new Uri($"{new Uri(allowedDirectory).AbsoluteUri}/{referencePath}") :
                new Uri($"{relativeDirectory}/safe/{referencePath}", UriKind.Relative);
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [allowedOrigin]);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await using var stream = await loader.LoadAsync(
                    new Uri(new Uri(Path.Join(Directory.GetCurrentDirectory(), "openapi.yaml")).AbsoluteUri),
                    reference,
                    TestContext.Current.CancellationToken);
            });
            Assert.Contains("not allowed", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData("pet%20model.yaml", "pet model.yaml")]
    [InlineData("pet%252ename.yaml", "pet%2ename.yaml")]
    [InlineData("nested/%2e%2e/pet.yaml", "pet.yaml")]
    public async Task AllowedExternalOriginsStreamLoaderLoadsCanonicalLocalPaths(string referencePath, string fileName)
    {
        var tempDirectory = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDirectory);
            tempDirectory = FileSystemPathExtensions.ResolveFinalPath(tempDirectory);
            var allowedDirectory = Path.Join(tempDirectory, "safe");
            Directory.CreateDirectory(allowedDirectory);
            var schemaPath = Path.Join(allowedDirectory, fileName);
            await File.WriteAllTextAsync(schemaPath, "type: object", TestContext.Current.CancellationToken);
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [schemaPath]);

            await using var stream = await loader.LoadAsync(
                new Uri(new Uri(Path.Join(tempDirectory, "openapi.yaml")).AbsoluteUri),
                new Uri($"safe/{referencePath}#/components/schemas/Pet", UriKind.Relative),
                TestContext.Current.CancellationToken);
            using var reader = new StreamReader(stream);
            Assert.Equal("type: object", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderDoesNotAuthorizeRelativePathsAgainstAnotherBaseDirectory()
    {
        var relativeDirectory = Path.GetRandomFileName();
        var tempDirectory = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        var schemaPath = Path.Join(tempDirectory, relativeDirectory, "pet.yaml");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(schemaPath)!);
            await File.WriteAllTextAsync(schemaPath, "type: object", TestContext.Current.CancellationToken);
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [Path.Join(relativeDirectory, "*")]);

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await using var stream = await loader.LoadAsync(
                    new Uri(Path.Join(tempDirectory, "openapi.yaml")),
                    new Uri($"{relativeDirectory}/pet.yaml", UriKind.Relative),
                    TestContext.Current.CancellationToken);
            });
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData("file", false, false)]
    [InlineData("directory", false, false)]
    [InlineData("junction", false, false)]
    [InlineData("file", false, true)]
    [InlineData("directory", false, true)]
    [InlineData("junction", false, true)]
    [InlineData("file", true, false)]
    [InlineData("directory", true, false)]
    [InlineData("junction", true, false)]
    public async Task AllowedExternalOriginsStreamLoaderValidatesLinkTargets(string linkKind, bool targetIsAllowed, bool useFileUriPattern)
    {
        var tempDirectory = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        FileSystemInfo link = null;
        try
        {
            Directory.CreateDirectory(tempDirectory);
            tempDirectory = FileSystemPathExtensions.ResolveFinalPath(tempDirectory);
            var allowedDirectory = Path.Join(tempDirectory, "safe");
            var targetDirectory = Path.Join(tempDirectory, targetIsAllowed ? "safe" : "outside");
            Directory.CreateDirectory(allowedDirectory);
            Directory.CreateDirectory(Path.Join(targetDirectory, "models"));
            var targetPath = Path.Join(targetDirectory, "models", "pet.yaml");
            await File.WriteAllTextAsync(targetPath, "type: object", TestContext.Current.CancellationToken);
            var linkPath = Path.Join(allowedDirectory, linkKind == "file" ? "linked.yaml" : "linked");
            link = CreateReferenceLink(linkPath, linkKind == "file" ? targetPath : Path.GetDirectoryName(targetPath)!, linkKind);
            var referencePath = linkKind == "file" ? linkPath : Path.Join(linkPath, "pet.yaml");
            var pattern = Path.Join(allowedDirectory, "*");
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient,
                ["https://example.com/*", useFileUriPattern ? new Uri(pattern).AbsoluteUri : pattern]);

            if (targetIsAllowed)
            {
                await using var stream = await loader.LoadAsync(
                    new Uri(Path.Join(tempDirectory, "openapi.yaml")), new Uri(referencePath), TestContext.Current.CancellationToken);
                using var reader = new StreamReader(stream);
                Assert.Equal("type: object", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
            }
            else
            {
                var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                {
                    await using var stream = await loader.LoadAsync(
                        new Uri(Path.Join(tempDirectory, "openapi.yaml")), new Uri(referencePath), TestContext.Current.CancellationToken);
                });
                Assert.Contains("not allowed", exception.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            link?.Delete();
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllowedExternalOriginsStreamLoaderRequiresExplicitFileLinkTargetAllowance(bool allowTarget)
    {
        var tempDirectory = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        FileSystemInfo link = null;
        try
        {
            Directory.CreateDirectory(tempDirectory);
            tempDirectory = FileSystemPathExtensions.ResolveFinalPath(tempDirectory);
            var targetPath = Path.Join(tempDirectory, "pet.yaml");
            var linkPath = Path.Join(tempDirectory, "linked.yaml");
            await File.WriteAllTextAsync(targetPath, "type: object", TestContext.Current.CancellationToken);
            link = CreateReferenceLink(linkPath, targetPath, "file");
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient,
                allowTarget ? [linkPath, targetPath] : [linkPath]);

            if (allowTarget)
            {
                await using var stream = await loader.LoadAsync(
                    new Uri(Path.Join(tempDirectory, "openapi.yaml")), new Uri(linkPath), TestContext.Current.CancellationToken);
                using var reader = new StreamReader(stream);
                Assert.Equal("type: object", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                {
                    await using var stream = await loader.LoadAsync(
                        new Uri(Path.Join(tempDirectory, "openapi.yaml")), new Uri(linkPath), TestContext.Current.CancellationToken);
                });
            }
        }
        finally
        {
            link?.Delete();
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData("directory", false)]
    [InlineData("directory", true)]
    [InlineData("junction", false)]
    [InlineData("junction", true)]
    public async Task AllowedExternalOriginsStreamLoaderRequiresExplicitDirectoryLinkTargetAllowance(string linkKind, bool allowTarget)
    {
        var tempDirectory = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        FileSystemInfo link = null;
        try
        {
            Directory.CreateDirectory(tempDirectory);
            tempDirectory = FileSystemPathExtensions.ResolveFinalPath(tempDirectory);
            var targetDirectory = Path.Join(tempDirectory, "outside");
            Directory.CreateDirectory(targetDirectory);
            await File.WriteAllTextAsync(Path.Join(targetDirectory, "pet.yaml"), "type: object", TestContext.Current.CancellationToken);
            var linkDirectory = Path.Join(tempDirectory, "schemas");
            link = CreateReferenceLink(linkDirectory, targetDirectory, linkKind);
            var pattern = Path.Join(linkDirectory, "*");
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient,
                allowTarget ? [pattern, Path.Join(targetDirectory, "*")] : [pattern]);
            var referenceUri = new Uri(Path.Join(linkDirectory, "pet.yaml"));
            var baseUri = new Uri(Path.Join(tempDirectory, "openapi.yaml"));

            if (allowTarget)
            {
                await using var stream = await loader.LoadAsync(baseUri, referenceUri, TestContext.Current.CancellationToken);
                using var reader = new StreamReader(stream);
                Assert.Equal("type: object", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
            }
            else
            {
                var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                {
                    await using var stream = await loader.LoadAsync(baseUri, referenceUri, TestContext.Current.CancellationToken);
                });
                Assert.Contains("not allowed", exception.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            link?.Delete();
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task OpenedExternalReferencePathDoesNotFollowARetargetedLink()
    {
        var tempDirectory = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        FileSystemInfo link = null;
        try
        {
            Directory.CreateDirectory(tempDirectory);
            var originalPath = Path.Join(tempDirectory, "original.yaml");
            var replacementPath = Path.Join(tempDirectory, "replacement.yaml");
            var linkPath = Path.Join(tempDirectory, "linked.yaml");
            await File.WriteAllTextAsync(originalPath, "type: object", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(replacementPath, "type: string", TestContext.Current.CancellationToken);
            link = CreateReferenceLink(linkPath, originalPath, "file");
            await using var stream = File.OpenRead(linkPath);
            link.Delete();
            link = CreateReferenceLink(linkPath, replacementPath, "file");

            Assert.Equal(FileSystemPathExtensions.ResolveFinalPath(replacementPath),
                FileSystemPathExtensions.ResolveFinalPath(stream.Name));
            Assert.Equal(FileSystemPathExtensions.ResolveFinalPath(originalPath),
                FileSystemPathExtensions.GetOpenedFilePath(stream.SafeFileHandle));
            using var reader = new StreamReader(stream);
            Assert.Equal("type: object", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            link?.Delete();
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenedExternalReferencePathPreservesUnicodeAndLongPaths(bool useLongPath)
    {
        var tempDirectory = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            var targetDirectory = tempDirectory;
            if (useLongPath)
                for (var i = 0; i < 7; i++)
                    targetDirectory = Path.Join(targetDirectory, new string('a', 80));
            Directory.CreateDirectory(targetDirectory);
            var path = Path.Join(targetDirectory, "pet-\u732b.yaml");
            await File.WriteAllTextAsync(path, "type: object", TestContext.Current.CancellationToken);
            await using var stream = File.OpenRead(path);

            Assert.Equal(FileSystemPathExtensions.ResolveFinalPath(path),
                FileSystemPathExtensions.GetOpenedFilePath(stream.SafeFileHandle));
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllowedExternalOriginsStreamLoaderMatchesLocalPathsIgnoringCase(bool useWildcard)
    {
        var tempDirectory = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Directory.CreateDirectory(tempDirectory);
            tempDirectory = FileSystemPathExtensions.ResolveFinalPath(tempDirectory);
            var schemaDirectory = Path.Join(tempDirectory, "schemas");
            Directory.CreateDirectory(schemaDirectory);
            var path = Path.Join(schemaDirectory, "pet.yaml");
            await File.WriteAllTextAsync(path, "type: object", TestContext.Current.CancellationToken);
            var pattern = Path.Join(tempDirectory, "SCHEMAS", useWildcard ? "*" : "PET.YAML");
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [pattern]);

            await using var stream = await loader.LoadAsync(null, new Uri(path), TestContext.Current.CancellationToken);
            using var reader = new StreamReader(stream);
            Assert.Equal("type: object", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderMatchesLinkTargetsIgnoringCase()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("This test requires a case-sensitive file system.");
        var tempDirectory = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        FileSystemInfo link = null;
        try
        {
            var allowedDirectory = Path.Join(tempDirectory, "safe");
            var targetDirectory = Path.Join(tempDirectory, "SAFE");
            Directory.CreateDirectory(allowedDirectory);
            if (Directory.Exists(targetDirectory))
                Assert.Skip("This test requires a case-sensitive file system.");
            Directory.CreateDirectory(targetDirectory);
            var targetPath = Path.Join(targetDirectory, "pet.yaml");
            var linkPath = Path.Join(allowedDirectory, "linked.yaml");
            await File.WriteAllTextAsync(targetPath, "type: object", TestContext.Current.CancellationToken);
            link = CreateReferenceLink(linkPath, targetPath, "file");
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [Path.Join(allowedDirectory, "*")]);

            await using var stream = await loader.LoadAsync(
                new Uri(Path.Join(tempDirectory, "openapi.yaml")), new Uri(linkPath), TestContext.Current.CancellationToken);
            using var reader = new StreamReader(stream);
            Assert.Equal("type: object", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            link?.Delete();
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    private static FileSystemInfo CreateReferenceLink(string linkPath, string targetPath, string linkKind)
    {
        if (linkKind == "junction")
        {
            if (!OperatingSystem.IsWindows())
                Assert.Skip("Directory junctions are only supported on Windows.");
            var startInfo = new ProcessStartInfo("cmd.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("mklink");
            startInfo.ArgumentList.Add("/J");
            startInfo.ArgumentList.Add(linkPath);
            startInfo.ArgumentList.Add(targetPath);
            using var process = Process.Start(startInfo);
            Assert.NotNull(process);
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"Junction creation failed: {output}{error}");
            return new DirectoryInfo(linkPath);
        }
        try
        {
            var relativeTarget = Path.GetRelativePath(Path.GetDirectoryName(linkPath)!, targetPath);
            return linkKind == "file" ?
                File.CreateSymbolicLink(linkPath, relativeTarget) :
                Directory.CreateSymbolicLink(linkPath, relativeTarget);
        }
        catch (UnauthorizedAccessException ex) when (OperatingSystem.IsWindows())
        {
            Assert.Skip($"Symbolic link creation is not permitted: {ex.Message}");
            throw;
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) == 1314)
        {
            Assert.Skip($"Symbolic link creation requires a privilege not held by this process: {ex.Message}");
            throw;
        }
    }

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderDoesNotAuthorizeHttpReferencesWithLocalPathPatterns()
    {
        using var handler = new ResponseHandler();
        using var httpClient = new HttpClient(handler);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["schemas/*"]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri("schemas/pet.yaml", UriKind.Relative),
            TestContext.Current.CancellationToken));
        Assert.Empty(handler.RequestedUris);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("traversal")]
    [InlineData("file")]
    [InlineData("directory")]
    public async Task AllowedExternalOriginsValidateLocalReferencesDuringDocumentLoading(string referenceKind)
    {
        var relativeDirectory = Path.GetRandomFileName();
        var tempDirectory = Path.Join(Directory.GetCurrentDirectory(), relativeDirectory);
        FileSystemInfo link = null;
        try
        {
            Directory.CreateDirectory(Path.Join(tempDirectory, "safe"));
            Directory.CreateDirectory(Path.Join(tempDirectory, "outside"));
            var referencePath = referenceKind switch
            {
                "traversal" => "safe/%2e%2e/outside/pet.yaml",
                "directory" => "safe/linked/pet.yaml",
                _ => "safe/pet.yaml",
            };
            var schemaPath = referenceKind == "plain" ?
                Path.Join(tempDirectory, "safe", "pet.yaml") : Path.Join(tempDirectory, "outside", "pet.yaml");
            await File.WriteAllTextAsync(schemaPath, """
openapi: 3.0.0
info:
  title: External schema
  version: 1.0.0
paths: {}
components:
  schemas:
    Pet:
      type: object
      properties:
        marker:
          type: string
""", TestContext.Current.CancellationToken);
            if (referenceKind == "file")
                link = CreateReferenceLink(Path.Join(tempDirectory, "safe", "pet.yaml"), schemaPath, "file");
            else if (referenceKind == "directory")
                link = CreateReferenceLink(Path.Join(tempDirectory, "safe", "linked"), Path.GetDirectoryName(schemaPath)!,
                    OperatingSystem.IsWindows() ? "junction" : "directory");
            var config = new GenerationConfiguration
            {
                OpenAPIFilePath = "openapi.yaml",
                AllowedExternalOrigins = [Path.Join(relativeDirectory, "safe", "*")],
            };
            using var input = CreateMemoryStreamFromString($$"""
openapi: 3.0.0
info:
  title: Local references
  version: 1.0.0
paths: {}
components:
  schemas:
    Pet:
      $ref: '{{relativeDirectory}}/{{referencePath}}#/components/schemas/Pet'
""");
            var service = new OpenApiDocumentDownloadService(_httpClient, new FakeLogger<OpenApiDocumentDownloadService>());
            if (referenceKind != "plain")
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetDocumentFromStreamAsync(
                    input, config, cancellationToken: TestContext.Current.CancellationToken));
            }
            else
            {
                var document = await service.GetDocumentFromStreamAsync(input, config, cancellationToken: TestContext.Current.CancellationToken);
                Assert.NotNull(document?.Components?.Schemas?["Pet"].Properties?["marker"]);
            }
        }
        finally
        {
            link?.Delete();
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Fact]
    public async Task GetDocumentFromStreamAsyncSupportsLargeYamlScalars()
    {
        var largeDescription = new string('a', 100000);
        var generationConfig = new GenerationConfiguration();
        var fakeLogger = new FakeLogger<OpenApiDocumentDownloadService>();

        using var inputDocumentStream = CreateMemoryStreamFromString($$"""
openapi: 3.0.0
info:
  title: Large scalars
  version: 0.0.0
  description: {{largeDescription}}
paths: {}
""");
        var documentDownloadService = new OpenApiDocumentDownloadService(_httpClient, fakeLogger);
        var document = await documentDownloadService.GetDocumentFromStreamAsync(inputDocumentStream, generationConfig, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(document);
        Assert.Equal(largeDescription, document.Info?.Description);
    }

    private static Stream CreateMemoryStreamFromString(string s)
    {
        var stream = new MemoryStream();
        var writer = new StreamWriter(stream);
        writer.Write(s);
        writer.Flush();
        stream.Position = 0;
        return stream;
    }

    private sealed class StalledBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(CreateStalledResponse());

        private static HttpResponseMessage CreateStalledResponse() => new(HttpStatusCode.OK) { Content = new StalledContent() };

        private sealed class StalledContent : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
                SerializeToStreamAsync(stream, context, CancellationToken.None);
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken cancellationToken) =>
                Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }
    }

    private sealed class ResponseHandler(Dictionary<string, string> redirects = null, TimeSpan delay = default) : HttpMessageHandler
    {
        public List<string> RequestedUris { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var requestUri = request.RequestUri!.AbsoluteUri;
            RequestedUris.Add(requestUri);
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken);
            if (redirects?.TryGetValue(requestUri, out var location) == true)
                return CreateRedirectResponse(location);
            return CreateOkResponse();
        }

        private static HttpResponseMessage CreateRedirectResponse(string location) => new(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) },
        };

        private static HttpResponseMessage CreateOkResponse() => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""
openapi: 3.0.0
info:
  title: External ref
  version: 0.0.0
paths: {}
components:
  schemas:
    Pet:
      type: object
"""),
        };
    }
}
