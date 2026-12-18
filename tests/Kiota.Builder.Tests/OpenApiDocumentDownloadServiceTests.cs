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
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Xunit;

namespace Kiota.Builder.Tests.OpenApiExtensions;

public sealed class OpenApiDocumentDownloadServiceTests : IDisposable
{
    [Theory]
    [InlineData("""
    {
      "openapi": "3.0.0",
      "info": { "title": "Typed input", "version": "1.0.0" },
      "paths": {},
      "components": { "schemas": { "Item": { "type": "object" } } },
      "x-untrusted": { "$type": "Unexpected.Type, Unavailable.Assembly", "value": "inert" }
    }
    """)]
    [InlineData("""
    openapi: 3.0.0
    info:
      title: Typed input
      version: 1.0.0
    paths: {}
    components:
      schemas:
        Item:
          type: object
    x-untrusted: !Unexpected.Type
      $type: Unexpected.Type, Unavailable.Assembly
      value: inert
    """)]
    public async Task LoadsTypeMetadataAsExtensionDataAsync(string payload)
    {
        using var stream = CreateMemoryStreamFromString(payload);
        var service = new OpenApiDocumentDownloadService(_httpClient, new FakeLogger<OpenApiDocumentDownloadService>());

        var result = await service.GetDocumentWithResultFromStreamAsync(stream, new GenerationConfiguration(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Empty(result.Diagnostic.Errors);
        var document = Assert.IsType<OpenApiDocument>(result.Document);
        Assert.Equal("Typed input", document.Info.Title);
        Assert.IsType<OpenApiSchema>(document.Components.Schemas["Item"]);
        var extension = Assert.IsType<JsonNodeExtension>(document.Extensions["x-untrusted"]);
        Assert.Equal("Unexpected.Type, Unavailable.Assembly", extension.Node["$type"].GetValue<string>());
        Assert.Equal("inert", extension.Node["value"].GetValue<string>());
    }

    [Theory]
    [InlineData("""{"openapi":"3.0.0","info":[{"$type":"Unexpected.Type, Unavailable.Assembly"}],"paths":{}}""")]
    [InlineData("""
    openapi: 3.0.0
    info:
      - $type: Unexpected.Type, Unavailable.Assembly
    paths: {}
    """)]
    public async Task ReportsIncompatibleOpenApiShapesAsync(string payload)
    {
        using var stream = CreateMemoryStreamFromString(payload);
        var service = new OpenApiDocumentDownloadService(_httpClient, new FakeLogger<OpenApiDocumentDownloadService>());

        var result = await service.GetDocumentWithResultFromStreamAsync(stream, new GenerationConfiguration(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Diagnostic.Errors);
    }

    private readonly HttpClient _httpClient = new();
    private const string ExternalReferenceWithSecrets = "https://synthetic-user:synthetic-password@contoso.com/schemas/pet.yaml?sig=synthetic-query#synthetic-fragment";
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

    [Theory]
    [InlineData("openapi:v1")]
    [InlineData("openapi*.json")]
    [InlineData("CON")]
    [InlineData("NUL.json")]
    public async Task LoadStreamAsyncDownloadsUrlsWithNonPortableFileNames(string fileName)
    {
        var uri = new Uri($"http://127.0.0.1:19873/{fileName}");
        using var handler = new ResponseHandler();
        using var client = new HttpClient(handler);
        var service = new OpenApiDocumentDownloadService(client, new FakeLogger<OpenApiDocumentDownloadService>());
        for (var index = 0; index < 2; index++)
        {
            var (stream, _) = await service.LoadStreamAsync(uri.AbsoluteUri, new GenerationConfiguration(),
                cancellationToken: TestContext.Current.CancellationToken);
            await using var responseStream = stream;
            using var reader = new StreamReader(responseStream);
            Assert.Contains("openapi: 3.0.0", await reader.ReadToEndAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        }
        Assert.Equal(Enumerable.Repeat(uri.AbsoluteUri, 2), handler.RequestedUris);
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

    [Theory]
    [InlineData("repro-broken.json", "repro-broken.json", false)]
    [InlineData("https://synthetic-user:synthetic-password@example.com/openapi.yaml?sig=synthetic-query#synthetic-fragment", "https://example.com/openapi.yaml", false)]
    [InlineData("https://synthetic-user:synthetic-password@example.com/openapi.yaml?sig=synthetic-query#synthetic-fragment", "https://example.com/openapi.yaml", true)]
    public async Task GetDocumentFromStreamAsync_LogsSpecificationPathWhenParsingThrows(string location, string expectedLocation, bool allowAnyOrigin)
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
            OpenAPIFilePath = location,
            AllowedExternalOrigins = allowAnyOrigin ? ["*"] : [],
        };
        var fakeLogger = new FakeLogger<OpenApiDocumentDownloadService>();

        using var inputDocumentStream = CreateMemoryStreamFromString(brokenDocument);
        var documentDownloadService = new OpenApiDocumentDownloadService(_httpClient, fakeLogger);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            documentDownloadService.GetDocumentFromStreamAsync(inputDocumentStream, generationConfig, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains(nameof(ArgumentOutOfRangeException), exception.Message, StringComparison.Ordinal);
        Assert.Contains(expectedLocation, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-", exception.ToString(), StringComparison.Ordinal);
        Assert.Null(exception.InnerException);

        var parsingLogEntry = fakeLogger.LogEntries
            .Where(l => l.message.Contains("Error parsing specification", StringComparison.OrdinalIgnoreCase));

        var logEntry = Assert.Single(parsingLogEntry);
        Assert.Contains(expectedLocation, logEntry.message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("synthetic-", logEntry.message, StringComparison.Ordinal);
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

        await Assert.ThrowsAsync<ExternalReferenceLoadException>(() =>
            documentDownloadService.GetDocumentFromStreamAsync(inputDocumentStream, generationConfig, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalReferenceRejectionRedactsLoggedAndPropagatedExceptions(bool generating)
    {
        var logger = new ExceptionCapturingLogger();
        var service = new OpenApiDocumentDownloadService(_httpClient, logger);
        using var input = CreateExternalReferenceDocument(ExternalReferenceWithSecrets.Replace("#synthetic-fragment", "#/components/schemas/Pet", StringComparison.Ordinal));

        var exception = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            service.GetDocumentFromStreamAsync(input, new GenerationConfiguration
            {
                OpenAPIFilePath = "https://example.com/openapi.yaml",
            }, generating: generating, cancellationToken: TestContext.Current.CancellationToken));

        if (generating)
        {
            // Generation validation fails before the loader, so its exception remains untrusted.
            Assert.Contains("Could not parse specification https://example.com/openapi.yaml (", exception.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.IsType<ExternalReferenceLoadException>(exception);
            Assert.Contains("https://contoso.com/schemas/pet.yaml", exception.Message, StringComparison.Ordinal);
            Assert.Contains("--allowed-external-origins", exception.Message, StringComparison.Ordinal);
        }
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain("synthetic-", exception.ToString(), StringComparison.Ordinal);
        Assert.Contains(logger.Diagnostics, diagnostic => diagnostic.Contains(exception.Message, StringComparison.Ordinal));
        Assert.DoesNotContain("synthetic-", string.Join(Environment.NewLine, logger.Diagnostics), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExternalReferenceHttpFailuresRedactLoggedAndPropagatedExceptionChains()
    {
        const string allowedOrigin = "https://synthetic-user:synthetic-password@contoso.com/schemas/*";
        using var handler = new CallbackHandler((request, _) =>
        {
            Assert.Equal(new Uri(ExternalReferenceWithSecrets).GetLeftPart(UriPartial.Query), request.RequestUri!.GetLeftPart(UriPartial.Query));
            throw new HttpRequestException(HttpRequestError.ConnectionError, "synthetic-transport",
                new InvalidOperationException("synthetic-inner"), HttpStatusCode.ServiceUnavailable);
        });
        var logger = new ExceptionCapturingLogger();
        var service = new OpenApiDocumentDownloadService(_httpClient, logger) { ExternalReferencesHandler = handler };
        using var input = CreateExternalReferenceDocument();

        using var client = new HttpClient(handler, false);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(client, [allowedOrigin]);
        var httpException = await Assert.ThrowsAsync<ExternalReferenceLoadException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"), new Uri(ExternalReferenceWithSecrets), TestContext.Current.CancellationToken));
        Assert.Contains("https://contoso.com/schemas/pet.yaml", httpException.Message, StringComparison.Ordinal);
        Assert.Contains("HTTP 503", httpException.Message, StringComparison.Ordinal);
        Assert.Null(httpException.InnerException);
        Assert.DoesNotContain("synthetic-", httpException.ToString(), StringComparison.Ordinal);

        var exception = await Assert.ThrowsAsync<ExternalReferenceLoadException>(() =>
            service.GetDocumentFromStreamAsync(input, new GenerationConfiguration
            {
                OpenAPIFilePath = "https://example.com/openapi.yaml",
                AllowedExternalOrigins = [allowedOrigin],
            }, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(httpException.Message, exception.Message);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain("synthetic-", exception.ToString(), StringComparison.Ordinal);
        Assert.Contains(logger.Diagnostics, diagnostic => diagnostic.Contains(exception.Message, StringComparison.Ordinal));
        Assert.DoesNotContain("synthetic-", string.Join(Environment.NewLine, logger.Diagnostics), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://synthetic-redirect-user:synthetic-redirect-password@fabrikam.com/pet.yaml?sig=synthetic-redirect-query#synthetic-redirect-fragment", false, "not allowed")]
    [InlineData("http://synthetic-redirect-user:synthetic-redirect-password@fabrikam.com/pet.yaml?sig=synthetic-redirect-query#synthetic-redirect-fragment", false, "not supported")]
    [InlineData("ftp://synthetic-user:synthetic-password@fabrikam.com/pet.yaml?sig=synthetic-query", false, "not supported")]
    [InlineData("https://synthetic-redirect-user:synthetic-redirect-password@fabrikam.com/pet.yaml?sig=synthetic-redirect-query#synthetic-redirect-fragment", true, "served from")]
    public async Task ExternalReferenceRedirectFailuresRedactBothLocations(string destination, bool respondingUri, string expectedReason)
    {
        using var respondingRequest = new HttpRequestMessage(HttpMethod.Get, destination);
        using var response = new HttpResponseMessage(respondingUri ? HttpStatusCode.OK : HttpStatusCode.Found);
        if (respondingUri)
            response.RequestMessage = respondingRequest;
        else
            response.Headers.Location = new Uri(destination);
        using var handler = new CallbackHandler((request, _) =>
        {
            Assert.Equal(ExternalReferenceWithSecrets, request.RequestUri!.AbsoluteUri);
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(client, ["https://synthetic-user:synthetic-password@contoso.com/schemas/*"]);

        var exception = await Assert.ThrowsAsync<ExternalReferenceLoadException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"), new Uri(ExternalReferenceWithSecrets), TestContext.Current.CancellationToken));

        Assert.Contains("https://contoso.com/schemas/pet.yaml", exception.Message, StringComparison.Ordinal);
        Assert.Contains(destination.StartsWith("ftp:", StringComparison.Ordinal) ? "[REDACTED URL]" : "fabrikam.com/pet.yaml", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expectedReason, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-", exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalReferenceCancellationRedactsInnerExceptionsAndPreservesCallerToken(bool throughParser)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var handler = new CallbackHandler((_, token) =>
        {
            cancellation.Cancel();
            return Task.FromException<HttpResponseMessage>(new TaskCanceledException("synthetic-cancellation",
                new InvalidOperationException("synthetic-inner"), token));
        });
        using var client = new HttpClient(handler);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(client, ["*"]);
        var logger = new ExceptionCapturingLogger();
        var service = new OpenApiDocumentDownloadService(client, logger) { ExternalReferencesHandler = handler };
        using var input = CreateExternalReferenceDocument();
        Func<Task> load = throughParser
            ? () => service.GetDocumentFromStreamAsync(input, new GenerationConfiguration
            {
                OpenAPIFilePath = "https://example.com/openapi.yaml",
                AllowedExternalOrigins = ["https://synthetic-user:synthetic-password@contoso.com/schemas/*"],
            }, cancellationToken: cancellation.Token)
            : () => loader.LoadAsync(new Uri("https://example.com/openapi.yaml"), new Uri(ExternalReferenceWithSecrets), cancellation.Token);

        var exception = await Assert.ThrowsAsync<TaskCanceledException>(load);

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Contains(throughParser ? "https://example.com/openapi.yaml" : "https://contoso.com/schemas/pet.yaml", exception.Message, StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
        Assert.DoesNotContain("synthetic-", exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-", string.Join(Environment.NewLine, logger.Diagnostics), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pattern")]
    [InlineData("wildcard")]
    [InlineData("mixed")]
    public async Task AllowedExternalOriginsLoadMatchingReferences(string originKind)
    {
        var generationConfig = new GenerationConfiguration
        {
            OpenAPIFilePath = "https://example.com/openapi.yaml",
            AllowedExternalOrigins = originKind switch
            {
                "wildcard" => ["*"],
                "mixed" => ["https://example.com/schemas/*", "*"],
                _ => ["https://contoso.com/schemas/*"],
            },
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

        await Assert.ThrowsAsync<ExternalReferenceLoadException>(() =>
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

        await Assert.ThrowsAsync<ExternalReferenceLoadException>(() => loader.LoadAsync(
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
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["*"]);

        var exception = await Assert.ThrowsAsync<TaskCanceledException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri(ExternalReferenceWithSecrets),
            TestContext.Current.CancellationToken));
        Assert.Contains("https://contoso.com/schemas/pet.yaml", exception.Message, StringComparison.Ordinal);
        Assert.Contains("0.5 seconds", exception.Message, StringComparison.Ordinal);
        Assert.IsType<TimeoutException>(exception.InnerException);
        Assert.DoesNotContain("synthetic-", exception.ToString(), StringComparison.Ordinal);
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
        using var handler = new ResponseHandler(new() { [ExternalReferenceWithSecrets] = ExternalReferenceWithSecrets });
        using var httpClient = new HttpClient(handler);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["*"]);

        var exception = await Assert.ThrowsAsync<ExternalReferenceLoadException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri(ExternalReferenceWithSecrets),
            TestContext.Current.CancellationToken));
        Assert.Equal(11, handler.RequestedUris.Count);
        Assert.Contains("https://contoso.com/schemas/pet.yaml", exception.Message, StringComparison.Ordinal);
        Assert.Contains("maximum number of redirects (10)", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-", exception.ToString(), StringComparison.Ordinal);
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

        await Assert.ThrowsAsync<ExternalReferenceLoadException>(() => loader.LoadAsync(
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

        await Assert.ThrowsAsync<ExternalReferenceLoadException>(() => loader.LoadAsync(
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
        var tempDirectory = Path.Join(Directory.GetCurrentDirectory(), Path.GetFileName(Path.GetRandomFileName()));
        var schemaPath = Path.Combine(tempDirectory, "schemas", "pet.yaml");
        try
        {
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
        var tempDirectory = Path.Join(Directory.GetCurrentDirectory(), Path.GetRandomFileName());
        var schemaPath = Path.Join(tempDirectory, "schemas", "pet.yaml");
        try
        {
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
                new Uri($"{new Uri(allowedDirectory).AbsoluteUri}/{referencePath}?sig=synthetic-query#synthetic-fragment") :
                new Uri($"{relativeDirectory}/safe/{referencePath}?sig=synthetic-query#synthetic-fragment", UriKind.Relative);
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [allowedOrigin]);

            var exception = await Assert.ThrowsAsync<ExternalReferenceLoadException>(async () =>
            {
                await using var stream = await loader.LoadAsync(
                    new Uri(new Uri(Path.Join(Directory.GetCurrentDirectory(), "openapi.yaml")).AbsoluteUri),
                    reference,
                    TestContext.Current.CancellationToken);
            });
            Assert.Contains(Path.Join(tempDirectory, "outside.yaml"), exception.Message, StringComparison.Ordinal);
            Assert.Contains("--allowed-external-origins", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-", exception.Message, StringComparison.Ordinal);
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
        var tempDirectory = Path.Join(Directory.GetCurrentDirectory(), Path.GetRandomFileName());
        var allowedDirectory = Path.Join(tempDirectory, "safe");
        try
        {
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
    public async Task AllowedExternalOriginsStreamLoaderRejectsMissingLocalFiles()
    {
        var schemaPath = Path.Join(Directory.GetCurrentDirectory(), $"{Guid.NewGuid():N}.yaml");
        using var httpClient = new HttpClient(new ResponseHandler());
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [schemaPath]);

        await Assert.ThrowsAsync<FileNotFoundException>(() => loader.LoadAsync(
            new Uri(Path.Join(Directory.GetCurrentDirectory(), "openapi.yaml")),
            new Uri(schemaPath),
            TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("exact", "outside")]
    [InlineData("path", "outside")]
    [InlineData("uri", "outside")]
    [InlineData("relative", "outside")]
    [InlineData("*", "outside")]
    [InlineData("path", "inside")]
    [InlineData("path", "dangling")]
    [InlineData("path", "chained")]
    public async Task AllowedExternalOriginsStreamLoaderRejectsFileLinks(string originKind, string targetKind)
    {
        var relativeDirectory = Path.GetRandomFileName();
        var tempDirectory = Path.Join(Directory.GetCurrentDirectory(), relativeDirectory);
        var allowedDirectory = Path.Join(tempDirectory, "safe");
        var link = Path.Join(allowedDirectory, "pet.yaml");
        try
        {
            Directory.CreateDirectory(allowedDirectory);
            var target = Path.Join(targetKind == "inside" ? allowedDirectory : tempDirectory, "target.yaml");
            if (targetKind != "dangling")
                await File.WriteAllTextAsync(target, "type: object", TestContext.Current.CancellationToken);
            try
            {
                if (targetKind == "chained")
                {
                    var intermediate = Path.Join(allowedDirectory, "intermediate.yaml");
                    File.CreateSymbolicLink(intermediate, Path.GetRelativePath(allowedDirectory, target));
                    target = intermediate;
                }
                File.CreateSymbolicLink(link, Path.GetRelativePath(allowedDirectory, target));
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
            {
                Assert.Skip("Windows file symlinks require Developer Mode or the symbolic-link privilege.");
            }
            var allowedOrigin = originKind switch
            {
                "exact" => link,
                "path" => Path.Join(allowedDirectory, "*"),
                "uri" => new Uri(Path.Join(allowedDirectory, "*")).AbsoluteUri,
                "relative" => Path.Join(relativeDirectory, "safe", "*"),
                _ => "*",
            };
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [allowedOrigin]);

            var exception = await Assert.ThrowsAsync<ExternalReferenceLoadException>(() => loader.LoadAsync(
                new Uri(new Uri(Path.Join(tempDirectory, "openapi.yaml")).AbsoluteUri),
                new Uri("safe/pet.yaml?sig=synthetic-query#synthetic-fragment", UriKind.Relative),
                TestContext.Current.CancellationToken));

            Assert.Contains("symbolic link or reparse point", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AllowedExternalOriginsStreamLoaderRejectsDirectoryLinks(bool linkedAncestor, bool dangling)
    {
        var tempDirectory = Path.Join(Directory.GetCurrentDirectory(), Path.GetRandomFileName());
        var target = Path.Join(tempDirectory, "outside");
        var link = Path.Join(tempDirectory, "safe");
        var linkCreated = false;
        try
        {
            Directory.CreateDirectory(Path.Join(target, "nested"));
            await File.WriteAllTextAsync(Path.Join(target, "nested", "pet.yaml"), "type: object", TestContext.Current.CancellationToken);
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
                startInfo.ArgumentList.Add($"New-Item -ItemType Junction -Path '{link.Replace("'", "''", StringComparison.Ordinal)}' -Target '{target.Replace("'", "''", StringComparison.Ordinal)}' -ErrorAction Stop | Out-Null");
                using var process = Process.Start(startInfo);
                Assert.NotNull(process);
                await process.WaitForExitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(0, process.ExitCode);
            }
            else
                Directory.CreateSymbolicLink(link, "outside");
            linkCreated = true;
            if (dangling)
                Directory.Delete(target, true);
            var allowedDirectory = linkedAncestor ? Path.Join(link, "nested") : link;
            using var httpClient = new HttpClient(new ResponseHandler());
            var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, [Path.Join(allowedDirectory, "*")]);

            var exception = await Assert.ThrowsAsync<ExternalReferenceLoadException>(() => loader.LoadAsync(
                new Uri(Path.Join(tempDirectory, "openapi.yaml")),
                new Uri(Path.Join(link, "nested", "pet.yaml")),
                TestContext.Current.CancellationToken));

            Assert.Contains("symbolic link or reparse point", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (linkCreated)
            {
                if (OperatingSystem.IsWindows())
                    Directory.Delete(link);
                else
                    File.Delete(link);
            }
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData(false, "file")]
    [InlineData(true, "file")]
    [InlineData(false, "file-link")]
    [InlineData(true, "file-link")]
    [InlineData(false, "directory-link")]
    [InlineData(true, "directory-link")]
    public async Task AllowedExternalOriginsWildcardValidatesLocalReferencesDuringDocumentLoading(bool mixedOrigins, string kind)
    {
        var tempDirectory = Path.Join(Directory.GetCurrentDirectory(), Path.GetRandomFileName());
        var safeDirectory = Path.Join(tempDirectory, "safe");
        var targetDirectory = Path.Join(tempDirectory, "outside");
        var directoryLinkCreated = false;
        try
        {
            Directory.CreateDirectory(targetDirectory);
            var target = Path.Join(targetDirectory, "pet.yaml");
            await File.WriteAllTextAsync(target, """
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
            var reference = Path.Join(safeDirectory, "pet.yaml");
            if (kind == "directory-link")
            {
                try
                {
                    Directory.CreateSymbolicLink(safeDirectory, "outside");
                    directoryLinkCreated = true;
                }
                catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
                {
                    Assert.Skip("Windows directory symlinks require Developer Mode or the symbolic-link privilege.");
                }
            }
            else
            {
                Directory.CreateDirectory(safeDirectory);
                if (kind == "file-link")
                {
                    try
                    {
                        File.CreateSymbolicLink(reference, Path.Join("..", "outside", "pet.yaml"));
                    }
                    catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
                    {
                        Assert.Skip("Windows file symlinks require Developer Mode or the symbolic-link privilege.");
                    }
                }
                else
                    File.Copy(target, reference);
            }
            using var input = CreateExternalReferenceDocument($"{new Uri(reference).AbsoluteUri}#/components/schemas/Pet");
            var config = new GenerationConfiguration
            {
                OpenAPIFilePath = "openapi.yaml",
                AllowedExternalOrigins = mixedOrigins ? ["https://example.com/schemas/*", "*"] : ["*"],
            };
            var service = new OpenApiDocumentDownloadService(_httpClient, new FakeLogger<OpenApiDocumentDownloadService>());
            if (kind == "file")
            {
                var document = await service.GetDocumentFromStreamAsync(input, config, cancellationToken: TestContext.Current.CancellationToken);
                Assert.NotNull(document?.Components?.Schemas?["Pet"].Properties?["marker"]);
            }
            else
            {
                var exception = await Assert.ThrowsAsync<ExternalReferenceLoadException>(() =>
                    service.GetDocumentFromStreamAsync(input, config, cancellationToken: TestContext.Current.CancellationToken));
                Assert.Contains("symbolic link or reparse point", exception.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (directoryLinkCreated)
            {
                if (OperatingSystem.IsWindows())
                    Directory.Delete(safeDirectory);
                else
                    File.Delete(safeDirectory);
            }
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

            await Assert.ThrowsAsync<ExternalReferenceLoadException>(async () =>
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

    [Fact]
    public async Task AllowedExternalOriginsStreamLoaderDoesNotAuthorizeHttpReferencesWithLocalPathPatterns()
    {
        using var handler = new ResponseHandler();
        using var httpClient = new HttpClient(handler);
        var loader = (IStreamLoader)new AllowedExternalOriginsStreamLoader(httpClient, ["schemas/*"]);

        await Assert.ThrowsAsync<ExternalReferenceLoadException>(() => loader.LoadAsync(
            new Uri("https://example.com/openapi.yaml"),
            new Uri("schemas/pet.yaml", UriKind.Relative),
            TestContext.Current.CancellationToken));
        Assert.Empty(handler.RequestedUris);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllowedExternalOriginsValidateLocalReferencesDuringDocumentLoading(bool traversal)
    {
        var relativeDirectory = Path.GetRandomFileName();
        var tempDirectory = Path.Join(Directory.GetCurrentDirectory(), relativeDirectory);
        try
        {
            Directory.CreateDirectory(Path.Join(tempDirectory, "safe"));
            var referencePath = traversal ? "safe/%2e%2e/outside.yaml" : "safe/pet.yaml";
            var schemaPath = traversal ? Path.Join(tempDirectory, "outside.yaml") : Path.Join(tempDirectory, "safe", "pet.yaml");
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
            if (traversal)
            {
                await Assert.ThrowsAsync<ExternalReferenceLoadException>(() => service.GetDocumentFromStreamAsync(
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
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData("absolute", false, false)]
    [InlineData("absolute", false, true)]
    [InlineData("absolute", true, false)]
    [InlineData("absolute", true, true)]
    [InlineData("relative", false, false)]
    [InlineData("relative", false, true)]
    [InlineData("relative", true, false)]
    [InlineData("relative", true, true)]
    [InlineData("uri", false, false)]
    [InlineData("uri", false, true)]
    [InlineData("uri", true, false)]
    [InlineData("uri", true, true)]
    public async Task ResolvesLocalExternalReferencesRelativeToDocument(string pathKind, bool nested, bool allowAll)
    {
        var tempDirectory = Path.Join(Directory.GetCurrentDirectory(), $"external refs {Path.GetRandomFileName()}");
        var referencePath = nested ? "schemas/pet.json" : "pet.json";
        var schemaPath = Path.Join(tempDirectory, referencePath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(schemaPath)!);
            await File.WriteAllTextAsync(schemaPath, """
{
  "openapi": "3.0.0",
  "info": { "title": "External schema", "version": "1.0.0" },
  "paths": {},
  "components": { "schemas": { "Pet": {
    "type": "object", "properties": { "marker": { "type": "string" } }
  } } }
}
""", TestContext.Current.CancellationToken);
            var descriptionPath = Path.Join(tempDirectory, "openapi.json");
            var config = new GenerationConfiguration
            {
                OpenAPIFilePath = pathKind switch
                {
                    "relative" => Path.GetRelativePath(Directory.GetCurrentDirectory(), descriptionPath),
                    "uri" => new Uri(descriptionPath).AbsoluteUri,
                    _ => descriptionPath,
                },
                AllowedExternalOrigins = [allowAll ? "*" : schemaPath],
            };
            using var input = CreateMemoryStreamFromString($$"""
{
  "openapi": "3.0.0",
  "info": { "title": "Local references", "version": "1.0.0" },
  "paths": {},
  "components": { "schemas": { "Pet": {
    "$ref": "./{{referencePath}}#/components/schemas/Pet"
  } } }
}
""");
            var service = new OpenApiDocumentDownloadService(_httpClient, new FakeLogger<OpenApiDocumentDownloadService>());

            var document = await service.GetDocumentFromStreamAsync(input, config, cancellationToken: TestContext.Current.CancellationToken);

            Assert.NotNull(document?.Components?.Schemas?["Pet"].Properties?["marker"]);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, true);
        }
    }

    [Theory]
    [InlineData("pet.yaml")]
    [InlineData("safe/../pet.yaml")]
    public async Task RejectsRelativeExternalReferencesOutsideAllowedDirectory(string referencePath)
    {
        var directory = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
        var config = new GenerationConfiguration
        {
            OpenAPIFilePath = Path.Join(directory, "openapi.yaml"),
            AllowedExternalOrigins = [Path.Join(directory, "safe", "*")],
        };
        using var input = CreateMemoryStreamFromString($$"""
openapi: 3.0.0
info:
  title: Restricted references
  version: 1.0.0
paths: {}
components:
  schemas:
    Pet:
      $ref: '{{referencePath}}#/components/schemas/Pet'
""");
        var service = new OpenApiDocumentDownloadService(_httpClient, new FakeLogger<OpenApiDocumentDownloadService>());

        var error = await Assert.ThrowsAsync<ExternalReferenceLoadException>(() => service.GetDocumentFromStreamAsync(
            input, config, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains(Path.GetFullPath(Path.Join(directory, "pet.yaml")), error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://contoso.com/specs/openapi.yaml")]
    [InlineData("https://contoso.com/specs/openapi.yaml?download=/latest")]
    public async Task ResolvesRemoteExternalReferencesRelativeToDocument(string descriptionPath)
    {
        var config = new GenerationConfiguration
        {
            OpenAPIFilePath = descriptionPath,
            AllowedExternalOrigins = ["https://contoso.com/specs/pet.yaml"],
        };
        using var input = CreateMemoryStreamFromString("""
openapi: 3.0.0
info:
  title: Remote references
  version: 1.0.0
paths: {}
components:
  schemas:
    Pet:
      $ref: './pet.yaml#/components/schemas/Pet'
""");
        using var handler = new ResponseHandler();
        var service = new OpenApiDocumentDownloadService(_httpClient, new FakeLogger<OpenApiDocumentDownloadService>()) { ExternalReferencesHandler = handler };

        var document = await service.GetDocumentFromStreamAsync(input, config, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(JsonSchemaType.Object, document?.Components?.Schemas?["Pet"].Type);
        Assert.Equal(["https://contoso.com/specs/pet.yaml"], handler.RequestedUris);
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

    private static Stream CreateExternalReferenceDocument(string reference = ExternalReferenceWithSecrets) => CreateMemoryStreamFromString($$"""
openapi: 3.0.0
info:
  title: External refs
  version: 1.0.0
paths: {}
components:
  schemas:
    Pet:
      $ref: '{{reference}}'
""");

    private sealed class ExceptionCapturingLogger : ILogger
    {
        public List<string> Diagnostics { get; } = [];
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            Diagnostics.Add(formatter(state, exception));
            if (exception is not null)
                Diagnostics.Add(exception.ToString());
        }
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            sendAsync(request, cancellationToken);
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
