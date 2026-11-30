using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Kiota.Builder.Configuration;
using Kiota.Builder.OpenApiExtensions;
using Kiota.Builder.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.OpenApi;
using Xunit;

namespace Kiota.Builder.Tests.Plugins;

public sealed class PluginAdaptiveCardSecurityTests : IDisposable
{
    private readonly string workingDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public void Dispose()
    {
        if (Directory.Exists(workingDirectory))
            Directory.Delete(workingDirectory, true);
    }

    [Theory]
    [InlineData("/widgets", "widgets_get")]
    [InlineData("/widgets/{id}", "widgets_item_get")]
    [InlineData("/..\\..\\escaped\\kiotacanary", "_escaped_kiotacanary_get")]
    [InlineData("/../../escaped/kiotacanary", "____escaped_kiotacanary_get")]
    [InlineData("/widgets\"'\n\r\t\\$name", "widgets_name_get")]
    public async Task GeneratesContainedAdaptiveCardForMissingOperationIdAsync(string path, string expectedOperationId)
    {
        Directory.CreateDirectory(Path.Combine(workingDirectory, "escaped"));
        var canaryPath = Path.Combine(workingDirectory, "escaped", "kiotacanary_get.json");
        var cancellationToken = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(canaryPath, "preserve", cancellationToken);
        var descriptionPath = Path.Combine(workingDirectory, "description.json");
        var description = $$"""
        {
          "openapi": "3.0.0",
          "info": { "title": "test", "version": "1.0" },
          "servers": [{ "url": "https://localhost/" }],
          "paths": {
            {{JsonSerializer.Serialize(path)}}: {
              "get": {
                "responses": {
                  "200": {
                    "description": "test",
                    "content": { "application/json": { "schema": { "type": "object" } } }
                  }
                }
              }
            }
          }
        }
        """;
        await File.WriteAllTextAsync(descriptionPath, description, cancellationToken);
        var configuration = CreateConfiguration();
        configuration.OpenAPIFilePath = descriptionPath;
        configuration.NoWorkspace = true;
        using var httpClient = new HttpClient();
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, configuration, httpClient, useKiotaConfig: true);

        Assert.True(await builder.GeneratePluginAsync(cancellationToken));

        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(configuration.OutputPath, "client-apiplugin.json"), cancellationToken));
        var function = Assert.Single(manifest.RootElement.GetProperty("functions").EnumerateArray());
        Assert.Equal(expectedOperationId, function.GetProperty("name").GetString());
        var reference = function.GetProperty("capabilities").GetProperty("response_semantics").GetProperty("static_template").GetProperty("file").GetString();
        Assert.Equal($"./adaptiveCards/{expectedOperationId}.json", reference);
        Assert.True(ExtensionResponseSemanticsStaticTemplate.IsSafeFileReference(reference));
        var cardPath = Path.Combine(configuration.OutputPath, "adaptiveCards", expectedOperationId + ".json");
        using var card = JsonDocument.Parse(await File.ReadAllTextAsync(cardPath, cancellationToken));
        Assert.Equal("AdaptiveCard", card.RootElement.GetProperty("type").GetString());
        Assert.Equal("preserve", await File.ReadAllTextAsync(canaryPath, cancellationToken));
        Assert.Single(Directory.GetFiles(configuration.OutputPath, "*.json", SearchOption.AllDirectories),
            file => file == cardPath);
        Assert.Equal(5, Directory.GetFiles(workingDirectory, "*", SearchOption.AllDirectories).Length);
    }

    [Theory]
    [InlineData("../../escaped/kiotacanary_get")]
    [InlineData("..\\..\\escaped\\kiotacanary_get")]
    [InlineData("%2e%2e/%2e%2e/escaped/kiotacanary_get")]
    [InlineData(".. /.. /escaped/kiotacanary_get")]
    [InlineData("canary\n")]
    public async Task RejectsUnsafeGeneratedReferenceWithoutOperationIdCleanupAsync(string operationId)
    {
        Directory.CreateDirectory(Path.Combine(workingDirectory, "escaped"));
        var canaryPath = Path.Combine(workingDirectory, "escaped", "kiotacanary_get.json");
        var cancellationToken = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(canaryPath, "preserve", cancellationToken);
        var service = CreateService(operationId, CreateConfiguration());

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GenerateManifestAsync(cancellationToken));

        Assert.Equal("preserve", await File.ReadAllTextAsync(canaryPath, cancellationToken));
        Assert.False(Directory.Exists(Path.Combine(workingDirectory, "output", "adaptiveCards")));
    }

    [Fact]
    public async Task RejectsRootedAdaptiveCardDestinationAsync()
    {
        Directory.CreateDirectory(Path.Combine(workingDirectory, "escaped"));
        var operationId = Path.Combine(workingDirectory, "escaped", "kiotacanary_get");
        var canaryPath = operationId + ".json";
        var cancellationToken = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(canaryPath, "preserve", cancellationToken);
        var service = CreateService(operationId, CreateConfiguration());

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GenerateManifestAsync(cancellationToken));

        Assert.Equal("preserve", await File.ReadAllTextAsync(canaryPath, cancellationToken));
        Assert.False(Directory.Exists(Path.Combine(workingDirectory, "output", "adaptiveCards")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsAdaptiveCardLinkOutsideOutputAsync(bool linkFile)
    {
        var configuration = CreateConfiguration();
        Directory.CreateDirectory(configuration.OutputPath);
        var outside = Directory.CreateDirectory(Path.Combine(workingDirectory, "outside")).FullName;
        var cancellationToken = TestContext.Current.CancellationToken;
        var canaryPath = Path.Combine(outside, "widgets_get.json");
        await File.WriteAllTextAsync(canaryPath, "preserve", cancellationToken);
        var cardDirectory = Path.Combine(configuration.OutputPath, "adaptiveCards");
        var link = linkFile ? Path.Combine(cardDirectory, "widgets_get.json") : cardDirectory;
        try
        {
            if (linkFile)
            {
                Directory.CreateDirectory(cardDirectory);
                File.CreateSymbolicLink(link, canaryPath);
            }
            else
            {
                Directory.CreateSymbolicLink(link, outside);
            }
        }
        catch (UnauthorizedAccessException)
        {
            Assert.Skip("Creating symbolic links requires additional privileges on this system.");
        }
        try
        {
            var service = CreateService("widgets_get", configuration);

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.GenerateManifestAsync(cancellationToken));

            Assert.Equal("preserve", await File.ReadAllTextAsync(canaryPath, cancellationToken));
            Assert.Single(Directory.GetFiles(outside));
        }
        finally
        {
            if (linkFile)
                File.Delete(link);
            else
                Directory.Delete(link);
        }
    }

    private GenerationConfiguration CreateConfiguration() => new()
    {
        OutputPath = Path.Combine(workingDirectory, "output"),
        PluginTypes = [PluginType.APIPlugin],
        ClientClassName = "client",
        ApiRootUrl = "https://localhost/",
    };

    private PluginsGenerationService CreateService(string operationId, GenerationConfiguration configuration)
    {
        var document = new OpenApiDocument
        {
            Info = new OpenApiInfo { Title = "test", Version = "1.0" },
            Servers = [new OpenApiServer { Url = "https://localhost/" }],
            Paths = new OpenApiPaths
            {
                ["/widgets"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [HttpMethod.Get] = new OpenApiOperation
                        {
                            OperationId = operationId,
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Description = "test",
                                    Content = new Dictionary<string, IOpenApiMediaType>
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema { Type = JsonSchemaType.Object },
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
            },
        };
        return new PluginsGenerationService(document, OpenApiUrlTreeNode.Create(document, Constants.DefaultOpenApiLabel),
            configuration, workingDirectory, NullLogger<KiotaBuilder>.Instance);
    }
}
