using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Kiota.Builder.Configuration;
using Kiota.Builder.OpenApiExtensions;
using Kiota.Builder.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;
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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DisambiguatesDerivedOperationIdsAcrossPluginOutputsAsync(bool reversePaths, bool reserveBaseId)
    {
        var expectedIds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/widgets-archived"] = reserveBaseId ? "widgets_archived_get_3" : "widgets_archived_get",
            ["/widgets_archived"] = reserveBaseId ? "widgets_archived_get_4" : "widgets_archived_get_3",
            ["/reserved-suffix"] = "Widgets_Archived_Get_2",
        };
        var suppliedIds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/reserved-suffix"] = "Widgets.Archived.Get.2",
        };
        if (reserveBaseId)
        {
            expectedIds.Add("/reserved-base", "Widgets_Archived_Get");
            suppliedIds.Add("/reserved-base", "Widgets.Archived.Get");
        }
        var paths = reversePaths ? expectedIds.Keys.Reverse() : expectedIds.Keys.AsEnumerable();
        var responses = new Dictionary<string, object>
        {
            ["200"] = new
            {
                description = "test",
                content = new Dictionary<string, object> { ["application/json"] = new { schema = new { type = "object" } } },
            },
        };
        var description = JsonSerializer.Serialize(new
        {
            openapi = "3.0.0",
            info = new
            {
                title = "test",
                version = "1.0"
            },
            servers = new[] { new { url = "https://localhost/" } },
            paths = paths.ToDictionary(static path => path,
                path => new { get = new { operationId = suppliedIds.GetValueOrDefault(path), summary = path, responses } },
                StringComparer.Ordinal),
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
        Directory.CreateDirectory(workingDirectory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var configuration = CreateConfiguration();
        configuration.OpenAPIFilePath = Path.Combine(workingDirectory, "description.json");
        configuration.NoWorkspace = true;
        await File.WriteAllTextAsync(configuration.OpenAPIFilePath, description, cancellationToken);
        using var httpClient = new HttpClient();
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, configuration, httpClient, useKiotaConfig: true);

        Assert.True(await builder.GeneratePluginAsync(cancellationToken));

        using var outputDescription = File.OpenRead(Path.Combine(configuration.OutputPath, "client-openapi.yml"));
        var settings = new OpenApiReaderSettings();
        settings.AddYamlReader();
        var output = await OpenApiDocument.LoadAsync(outputDescription, "yaml", settings, cancellationToken: cancellationToken);
        Assert.Empty(output.Diagnostic.Errors);
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(configuration.OutputPath, "client-apiplugin.json"), cancellationToken));
        var functions = manifest.RootElement.GetProperty("functions").EnumerateArray().ToDictionary(
            static function => function.GetProperty("name").GetString()!, StringComparer.Ordinal);
        var runtime = Assert.Single(manifest.RootElement.GetProperty("runtimes").EnumerateArray());
        var runtimeIds = runtime.GetProperty("run_for_functions").EnumerateArray().Select(static id => id.GetString()).ToArray();
        var cards = Directory.GetFiles(Path.Combine(configuration.OutputPath, "adaptiveCards"), "*.json");
        Assert.Equal(expectedIds.Count, functions.Count);
        Assert.Equal(expectedIds.Count, runtimeIds.Length);
        Assert.Equal(expectedIds.Count, cards.Length);
        foreach (var (path, id) in expectedIds)
        {
            Assert.Equal(id, output.Document!.Paths[path].Operations![HttpMethod.Get].OperationId);
            Assert.Contains(id, runtimeIds);
            var function = functions[id];
            Assert.Equal(path, function.GetProperty("description").GetString());
            var reference = function.GetProperty("capabilities").GetProperty("response_semantics").GetProperty("static_template").GetProperty("file").GetString();
            Assert.Equal($"./adaptiveCards/{id}.json", reference);
            Assert.Contains(Path.Combine(configuration.OutputPath, "adaptiveCards", $"{id}.json"), cards);
        }
    }

    [Theory]
    [InlineData("Widgets.Archived", "Widgets_Archived")]
    [InlineData("Widgets_Archived", "widgets_archived")]
    public void ReportsBothOperationsWhenSuppliedIdsConflict(string firstId, string secondId)
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["/first"] = new OpenApiPathItem { Operations = new() { [HttpMethod.Get] = new OpenApiOperation { OperationId = firstId } } },
                ["/second"] = new OpenApiPathItem { Operations = new() { [HttpMethod.Post] = new OpenApiOperation { OperationId = secondId } } },
            },
        };

        var error = Assert.Throws<InvalidOperationException>(() => KiotaBuilder.CleanupOperationIdForPlugins(document));

        Assert.Contains($"'{firstId}' (GET /first)", error.Message);
        Assert.Contains($"'{secondId}' (POST /second)", error.Message);
        Assert.Contains("Specify distinct operation IDs", error.Message);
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
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) == 1314)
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacesOnlySingleLinkAdaptiveCardDestinationsAsync(bool hardLinked)
    {
        var configuration = CreateConfiguration();
        var directory = Directory.CreateDirectory(Path.Combine(configuration.OutputPath, "adaptiveCards")).FullName;
        var destination = Path.Combine(directory, "widgets_get.json");
        var original = Path.Combine(workingDirectory, "original.json");
        var cancellationToken = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(hardLinked ? original : destination, "original content", cancellationToken);
        if (hardLinked)
            await CreateHardLinkAsync(destination, original);

        var service = CreateService("widgets_get", configuration);
        if (hardLinked)
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GenerateManifestAsync(cancellationToken));
            Assert.Contains("hard-linked", exception.Message, StringComparison.Ordinal);
            Assert.Equal("original content", await File.ReadAllTextAsync(original, cancellationToken));
            Assert.Equal("original content", await File.ReadAllTextAsync(destination, cancellationToken));
        }
        else
        {
            await service.GenerateManifestAsync(cancellationToken);
            using var card = JsonDocument.Parse(await File.ReadAllTextAsync(destination, cancellationToken));
            Assert.Equal("AdaptiveCard", card.RootElement.GetProperty("type").GetString());
        }
        Assert.Equal(destination, Assert.Single(Directory.GetFiles(directory)));
    }

    private static async Task CreateHardLinkAsync(string destination, string original)
    {
        var startInfo = new ProcessStartInfo { UseShellExecute = false };
        if (OperatingSystem.IsWindows())
        {
            startInfo.FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add($"New-Item -ItemType HardLink -Path '{destination.Replace("'", "''", StringComparison.Ordinal)}' -Target '{original.Replace("'", "''", StringComparison.Ordinal)}' -ErrorAction Stop | Out-Null");
        }
        else
        {
            startInfo.FileName = "ln";
            startInfo.ArgumentList.Add(original);
            startInfo.ArgumentList.Add(destination);
        }
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, process.ExitCode);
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
