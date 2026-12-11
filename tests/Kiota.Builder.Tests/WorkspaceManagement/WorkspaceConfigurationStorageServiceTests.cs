using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Kiota.Builder.Configuration;
using Kiota.Builder.SearchProviders.GitHub.Authentication;
using Kiota.Builder.WorkspaceManagement;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kiota.Builder.Tests.WorkspaceManagement;

[Collection(nameof(WorkspaceConfigurationStorageServiceTestsCollection))]
public sealed class WorkspaceConfigurationStorageServiceTests : IDisposable
{
    [Fact]
    public async Task IgnoresTypeMetadataWhenLoadingWorkspaceAsync()
    {
        await WriteWorkspaceConfigurationAsync("""
        {
          "$type": "Unexpected.Workspace, Unavailable.Assembly",
          "version": "1.0.0",
          "clients": {
            "SafeClient": {
              "$type": "Unexpected.Client, Unavailable.Assembly",
              "outputPath": "./client"
            }
          },
          "plugins": {
            "SafePlugin": {
              "$type": "Unexpected.Plugin, Unavailable.Assembly",
              "outputPath": "./plugin"
            }
          }
        }
        """);

        var (configuration, manifest) = await new WorkspaceConfigurationStorageService(tempPath).GetWorkspaceConfigurationAsync(TestContext.Current.CancellationToken);

        Assert.IsType<WorkspaceConfiguration>(configuration);
        Assert.Equal("./client", Assert.IsType<ApiClientConfiguration>(Assert.Single(configuration.Clients).Value).OutputPath);
        Assert.Equal("./plugin", Assert.IsType<ApiPluginConfiguration>(Assert.Single(configuration.Plugins).Value).OutputPath);
        Assert.Null(manifest);
    }

    [Theory]
    [InlineData("""{"clients":[]}""")]
    [InlineData("""{"clients":{"SafeClient":{"outputPath":{"$type":"Unexpected.Type, Unavailable.Assembly"}}}}""")]
    [InlineData("""{"plugins":{"SafePlugin":[]}}""")]
    public async Task RejectsIncompatibleWorkspaceShapesAsync(string payload)
    {
        await WriteWorkspaceConfigurationAsync(payload);

        await Assert.ThrowsAsync<JsonException>(() => new WorkspaceConfigurationStorageService(tempPath).GetWorkspaceConfigurationAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DefensiveProgrammingAsync()
    {
        Assert.Throws<ArgumentException>(() => new WorkspaceConfigurationStorageService(string.Empty));
        var service = new WorkspaceConfigurationStorageService(Directory.GetCurrentDirectory());
        await Assert.ThrowsAsync<ArgumentNullException>(() => service.UpdateWorkspaceConfigurationAsync(null, null, cancellationToken: TestContext.Current.CancellationToken));
    }
    private readonly string tempPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    private readonly string workspace;
    private readonly string outside;
    private readonly List<string> directoryLinks = [];
    public WorkspaceConfigurationStorageServiceTests()
    {
        workspace = Path.Join(tempPath, "workspace");
        outside = Path.Join(tempPath, "outside");
    }
    [Fact]
    public async Task InitializesAsync()
    {
        var service = new WorkspaceConfigurationStorageService(tempPath);
        await service.InitializeAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(File.Exists(Path.Combine(tempPath, WorkspaceConfigurationStorageService.KiotaDirectorySegment, WorkspaceConfigurationStorageService.ConfigurationFileName)));
    }
    [Fact]
    public async Task FailsOnDoubleInitAsync()
    {
        var service = new WorkspaceConfigurationStorageService(tempPath);
        await service.InitializeAsync(cancellationToken: TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.InitializeAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
    [Fact]
    public async Task ReturnsNullOnNonInitializedAsync()
    {
        var service = new WorkspaceConfigurationStorageService(tempPath);
        var (config, manifest) = await service.GetWorkspaceConfigurationAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(config);
        Assert.Null(manifest);
    }
    [Fact]
    public async Task ReturnsConfigurationWhenInitializedAsync()
    {
        var service = new WorkspaceConfigurationStorageService(tempPath);
        await service.InitializeAsync(cancellationToken: TestContext.Current.CancellationToken);
        var (result, manifest) = await service.GetWorkspaceConfigurationAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Null(manifest);
    }
    [Fact]
    public async Task ReturnsIsInitializedAsync()
    {
        var service = new WorkspaceConfigurationStorageService(tempPath);
        await service.InitializeAsync(cancellationToken: TestContext.Current.CancellationToken);
        var result = await service.IsInitializedAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result);
    }
    [Fact]
    public async Task DoesNotReturnIsInitializedAsync()
    {
        var service = new WorkspaceConfigurationStorageService(tempPath);
        var result = await service.IsInitializedAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(result);
    }
    [Fact]
    public async Task BackupsAndRestoresAsync()
    {
        var service = new WorkspaceConfigurationStorageService(tempPath);
        await service.InitializeAsync(cancellationToken: TestContext.Current.CancellationToken);
        await service.BackupConfigAsync(cancellationToken: TestContext.Current.CancellationToken);
        var targetConfigFile = Path.Combine(tempPath, WorkspaceConfigurationStorageService.KiotaDirectorySegment, WorkspaceConfigurationStorageService.ConfigurationFileName);
        File.Delete(targetConfigFile);
        Assert.False(File.Exists(targetConfigFile));
        await service.RestoreConfigAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(File.Exists(targetConfigFile));
    }
    [Fact]
    public async Task BackupCleanupDeletesOnlyTemporarySnapshotsAsync()
    {
        var backupDirectory = Path.Join(tempPath, "kiota", "backup");
        var backups = new[]
        {
            Path.Join(backupDirectory, "workspace-hash", "workspace.json"),
            Path.Join(backupDirectory, "workspace-hash", "apimanifest.json"),
            Path.Join(backupDirectory, "output-hash", "kiota-lock.json"),
        };
        var preserved = new[]
        {
            Path.Join(workspace, ".kiota", "workspace.json"),
            Path.Join(workspace, ".kiota", "apimanifest.json"),
            Path.Join(workspace, ".kiota", "documents", "client", "openapi.yml"),
            Path.Join(workspace, "output", "kiota-lock.json"),
            Path.Join(workspace, "output", "client.cs"),
            Path.Join(tempPath, "download", "openapi.yml"),
            Path.Join(tempPath, "kiota", "cache", "response.json"),
            Path.Join(tempPath, "kiota", "other", "keep.txt"),
        };
        foreach (var file in backups.Concat(preserved))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "synthetic content", TestContext.Current.CancellationToken);
        }

        Assert.True(WorkspaceManagementService.DeleteBackups(tempPath, TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(backupDirectory));
        foreach (var file in preserved)
            Assert.Equal("synthetic content", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.False(WorkspaceManagementService.DeleteBackups(tempPath, TestContext.Current.CancellationToken));
    }
    [Fact]
    public void BackupCleanupDoesNotCreateMissingDirectory()
    {
        Assert.False(WorkspaceManagementService.DeleteBackups(tempPath, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(tempPath));
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task BackupCleanupRejectsDirectoryLinksAsync(int level)
    {
        var link = level switch
        {
            0 => Path.Join(tempPath, "kiota"),
            1 => Path.Join(tempPath, "kiota", "backup"),
            _ => Path.Join(tempPath, "kiota", "backup", "snapshot"),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Directory.CreateDirectory(outside);
        var sentinel = Path.Join(outside, "keep.txt");
        await File.WriteAllTextAsync(sentinel, "outside sentinel", TestContext.Current.CancellationToken);
        CreateDirectoryLink(link, outside, useJunction: OperatingSystem.IsWindows());

        Assert.Throws<IOException>(() => WorkspaceManagementService.DeleteBackups(tempPath, TestContext.Current.CancellationToken));
        Assert.Equal("outside sentinel", await File.ReadAllTextAsync(sentinel, TestContext.Current.CancellationToken));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupCleanupRejectsFileLinksAsync(bool dangling)
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Unix file symlinks; Windows junctions cover every backup directory level.");
        var backupDirectory = Path.Join(tempPath, "kiota", "backup");
        Directory.CreateDirectory(backupDirectory);
        var sentinel = Path.Join(tempPath, "outside.json");
        if (!dangling)
            await File.WriteAllTextAsync(sentinel, "outside sentinel", TestContext.Current.CancellationToken);
        var link = Path.Join(backupDirectory, "workspace.json");
        File.CreateSymbolicLink(link, sentinel);
        try
        {
            Assert.Throws<IOException>(() => WorkspaceManagementService.DeleteBackups(tempPath, TestContext.Current.CancellationToken));
            if (dangling)
                Assert.False(File.Exists(sentinel));
            else
                Assert.Equal("outside sentinel", await File.ReadAllTextAsync(sentinel, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(link);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupCleanupRejectsUnsafeDirectoryPermissionsAsync(bool parent)
    {
        var directory = Path.Join(tempPath, "kiota", "backup", "snapshot");
        Directory.CreateDirectory(directory);
        var backup = Path.Join(directory, "workspace.json");
        await File.WriteAllTextAsync(backup, "synthetic content", TestContext.Current.CancellationToken);
        var unsafePath = parent ? Path.Join(tempPath, "kiota") : directory;
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(unsafePath);
            var security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.WriteData, AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        else
            File.SetUnixFileMode(unsafePath, TokenCacheSecurity.DirectoryMode | UnixFileMode.OtherWrite);

        Assert.Throws<IOException>(() => WorkspaceManagementService.DeleteBackups(tempPath, TestContext.Current.CancellationToken));
        Assert.Equal("synthetic content", await File.ReadAllTextAsync(backup, TestContext.Current.CancellationToken));
    }
    [Fact]
    public async Task BackupCleanupRejectsNonDirectoryAsync()
    {
        var directory = Path.Join(tempPath, "kiota");
        Directory.CreateDirectory(directory);
        var backupPath = Path.Join(directory, "backup");
        await File.WriteAllTextAsync(backupPath, "not a directory", TestContext.Current.CancellationToken);

        Assert.Throws<IOException>(() => WorkspaceManagementService.DeleteBackups(tempPath, TestContext.Current.CancellationToken));
        Assert.Equal("not a directory", await File.ReadAllTextAsync(backupPath, TestContext.Current.CancellationToken));
    }
    [Fact]
    public async Task BackupCleanupReportsDeletionFailureAsync()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("Windows read-only files reject deletion even when their parent is writable.");
        var directory = Path.Join(tempPath, "kiota", "backup");
        Directory.CreateDirectory(directory);
        var backup = Path.Join(directory, "workspace.json");
        await File.WriteAllTextAsync(backup, "synthetic content", TestContext.Current.CancellationToken);
        File.SetAttributes(backup, FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => WorkspaceManagementService.DeleteBackups(tempPath, TestContext.Current.CancellationToken));
            Assert.Equal("synthetic content", await File.ReadAllTextAsync(backup, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.SetAttributes(backup, FileAttributes.Normal);
        }
    }
    [Fact]
    public async Task BackupCleanupHonorsCancellationAsync()
    {
        var directory = Path.Join(tempPath, "kiota", "backup");
        Directory.CreateDirectory(directory);
        var backup = Path.Join(directory, "workspace.json");
        await File.WriteAllTextAsync(backup, "synthetic content", TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => WorkspaceManagementService.DeleteBackups(tempPath, cancellation.Token));
        Assert.Equal("synthetic content", await File.ReadAllTextAsync(backup, TestContext.Current.CancellationToken));
    }
    [InlineData("../outside")]
    [InlineData("client/../outside")]
    [InlineData(".")]
    [Theory]
    public async Task RejectsClientOutputPathOutsideWorkspaceAsync(string outputPath)
    {
        var service = new WorkspaceConfigurationStorageService(tempPath);
        await WriteWorkspaceConfigurationAsync($$"""
        {
          "version": "1.0.0",
          "clients": {
            "GraphClient": {
              "outputPath": "{{outputPath}}"
            }
          },
          "plugins": {}
        }
        """);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetWorkspaceConfigurationAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
    [Fact]
    public async Task RejectsPluginRootedOutputPathAsync()
    {
        var service = new WorkspaceConfigurationStorageService(tempPath);
        await WriteWorkspaceConfigurationAsync($$"""
        {
          "version": "1.0.0",
          "clients": {},
          "plugins": {
            "GraphPlugin": {
              "outputPath": "{{Path.GetFullPath(Path.Combine(tempPath, "plugin")).Replace('\\', '/')}}"
            }
          }
        }
        """);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetWorkspaceConfigurationAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
    [InlineData("../Victim")]
    [InlineData("junk/../Victim")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [Theory]
    public async Task RejectsClientNameWithTraversalKeyAsync(string clientName)
    {
        var service = new WorkspaceConfigurationStorageService(tempPath);
        await WriteWorkspaceConfigurationAsync($$"""
        {
          "version": "1.0.0",
          "clients": {
            "{{clientName.Replace("\\", "\\\\", StringComparison.Ordinal)}}": {
              "outputPath": "./client"
            }
          },
          "plugins": {}
        }
        """);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetWorkspaceConfigurationAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
    [InlineData("../Victim")]
    [InlineData("junk/../Victim")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [Theory]
    public async Task RejectsPluginNameWithTraversalKeyAsync(string pluginName)
    {
        var service = new WorkspaceConfigurationStorageService(tempPath);
        await WriteWorkspaceConfigurationAsync($$"""
        {
          "version": "1.0.0",
          "clients": {},
          "plugins": {
            "{{pluginName.Replace("\\", "\\\\", StringComparison.Ordinal)}}": {
              "outputPath": "./plugin"
            }
          }
        }
        """);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetWorkspaceConfigurationAsync(cancellationToken: TestContext.Current.CancellationToken));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidateOutputPathRejectsDirectoryLinkEscapingWorkspace(bool useJunction)
    {
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(Path.Join(outside, "client"));
        CreateDirectoryLink(Path.Join(workspace, "link"), outside, useJunction);
        Assert.Throws<InvalidOperationException>(() => BaseApiConsumerConfiguration.ValidateOutputPath("link", workspace));
        Assert.Throws<InvalidOperationException>(() => BaseApiConsumerConfiguration.ValidateOutputPath("link/client", workspace));
        Assert.Throws<InvalidOperationException>(() => BaseApiConsumerConfiguration.ValidateOutputPath("link/new/client", workspace));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidateOutputPathAcceptsDirectoryLinkInsideWorkspace(bool useJunction)
    {
        var inside = Path.Join(workspace, "real");
        Directory.CreateDirectory(inside);
        CreateDirectoryLink(Path.Join(workspace, "link"), inside, useJunction);
        BaseApiConsumerConfiguration.ValidateOutputPath("link", workspace);
        BaseApiConsumerConfiguration.ValidateOutputPath("link/new/client", workspace);
    }
    [Fact]
    public void ValidateOutputPathAcceptsPlainSubdirectory()
    {
        Directory.CreateDirectory(workspace);
        BaseApiConsumerConfiguration.ValidateOutputPath("src/client", workspace);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidateOutputPathRejectsDirectoryLinkToWorkspaceRoot(bool useJunction)
    {
        Directory.CreateDirectory(workspace);
        CreateDirectoryLink(Path.Join(workspace, "link"), workspace, useJunction);
        Assert.Throws<InvalidOperationException>(() => BaseApiConsumerConfiguration.ValidateOutputPath("link", workspace));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidateOutputPathAcceptsDescendantThroughWorkspaceRootLink(bool useJunction)
    {
        Directory.CreateDirectory(Path.Join(workspace, "client"));
        CreateDirectoryLink(Path.Join(workspace, "link"), workspace, useJunction);
        BaseApiConsumerConfiguration.ValidateOutputPath("link/client", workspace);
        BaseApiConsumerConfiguration.ValidateOutputPath("link/new/client", workspace);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidateOutputPathRejectsLinkTargetWithLinkedParent(bool useJunction)
    {
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(Path.Join(outside, "client"));
        CreateDirectoryLink(Path.Join(workspace, "escape"), outside, useJunction);
        CreateDirectoryLink(Path.Join(workspace, "output"), Path.Join(workspace, "escape", "client"), useJunction);
        Assert.Throws<InvalidOperationException>(() => BaseApiConsumerConfiguration.ValidateOutputPath("output", workspace));
        Assert.Throws<InvalidOperationException>(() => BaseApiConsumerConfiguration.ValidateOutputPath("output/new/client", workspace));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidateOutputPathAcceptsWorkspaceWithLinkedAncestor(bool useJunction)
    {
        var inside = Path.Join(workspace, "real");
        Directory.CreateDirectory(inside);
        CreateDirectoryLink(Path.Join(tempPath, "alias"), tempPath, useJunction);
        CreateDirectoryLink(Path.Join(workspace, "link"), inside, useJunction);
        var aliasedWorkspace = Path.Join(tempPath, "alias", "workspace");
        BaseApiConsumerConfiguration.ValidateOutputPath("link", aliasedWorkspace);
        BaseApiConsumerConfiguration.ValidateOutputPath("link/new/client", aliasedWorkspace);
        BaseApiConsumerConfiguration.ValidateOutputPath("new/client", aliasedWorkspace);
    }
    [Fact]
    public void ValidateOutputPathAcceptsLinkTargetWithDifferentCasing()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Path comparisons already ignore casing on Windows.");
        var inside = Path.Join(workspace, "real");
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(outside);
        if (!Directory.Exists(inside.ToUpperInvariant()))
            Assert.Skip("This test requires a case-insensitive file system.");
        var workspaceDifferentCasing = Path.Join(tempPath, "WorkSpace");
        CreateDirectoryLink(Path.Join(workspace, "link"), Path.Join(workspaceDifferentCasing, "REAL"), useJunction: false);
        CreateDirectoryLink(Path.Join(workspace, "other"), Path.Join(tempPath, "OUTSIDE"), useJunction: false);
        BaseApiConsumerConfiguration.ValidateOutputPath("link", workspace);
        BaseApiConsumerConfiguration.ValidateOutputPath("link/new/client", workspace);
        Assert.Throws<InvalidOperationException>(() => BaseApiConsumerConfiguration.ValidateOutputPath("other", workspace));
    }
    [Fact]
    public void ValidateWorkspaceOutputPathRejectsSiblingWithDifferentCasing()
    {
        var sibling = Path.Join(tempPath, "WORKSPACE");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(sibling);
        if (Directory.GetDirectories(tempPath).Length < 2)
            Assert.Skip("This test requires a case-sensitive file system.");
        KiotaBuilder.ValidateWorkspaceOutputPath(Path.Join(workspace, "client"), workspace);
        Assert.Throws<InvalidOperationException>(() => KiotaBuilder.ValidateWorkspaceOutputPath(Path.Join(sibling, "client"), workspace));
        Assert.Throws<InvalidOperationException>(() => new ApiClientConfiguration { OutputPath = Path.Join(sibling, "client") }.NormalizeOutputPath(workspace));
    }
    [Fact]
    public void ValidateWorkspaceOutputPathAcceptsWorkspaceWithDifferentCasing()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Path comparisons already ignore casing on Windows.");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outside);
        if (!Directory.Exists(workspace.ToUpperInvariant()))
            Assert.Skip("This test requires a case-insensitive file system.");
        KiotaBuilder.ValidateWorkspaceOutputPath(Path.Join(tempPath, "WorkSpace", "client"), workspace);
        Assert.Throws<InvalidOperationException>(() => KiotaBuilder.ValidateWorkspaceOutputPath(Path.Join(tempPath, "OUTSIDE", "client"), workspace));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ValidateOutputPathRejectsDirectoryLinkCycle(bool useJunction)
    {
        Directory.CreateDirectory(workspace);
        var first = Path.Join(workspace, "first");
        var second = Path.Join(workspace, "second");
        Directory.CreateDirectory(second);
        CreateDirectoryLink(first, second, useJunction);
        Directory.Delete(second);
        CreateDirectoryLink(second, first, useJunction);
        Assert.Throws<InvalidOperationException>(() => BaseApiConsumerConfiguration.ValidateOutputPath("first", workspace));
    }
    [Theory]
    [InlineData("real", true)]
    [InlineData("../outside", false)]
    [InlineData(".", false)]
    public void ValidateOutputPathHandlesRelativeSymbolicLinkTargets(string target, bool isAllowed)
    {
        Directory.CreateDirectory(Path.Join(workspace, "real"));
        Directory.CreateDirectory(outside);
        CreateDirectoryLink(Path.Join(workspace, "link"), target, useJunction: false);
        if (isAllowed)
            BaseApiConsumerConfiguration.ValidateOutputPath("link", workspace);
        else
            Assert.Throws<InvalidOperationException>(() => BaseApiConsumerConfiguration.ValidateOutputPath("link", workspace));
    }
    [Fact]
    public void ValidateOutputPathRejectsRelativeTargetTraversingLinkedParentOnUnix()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("This test exercises Unix symbolic link parent traversal.");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(Path.Join(outside, "child"));
        Directory.CreateDirectory(Path.Join(outside, "client"));
        CreateDirectoryLink(Path.Join(workspace, "redirect"), Path.Join(outside, "child"), useJunction: false);
        CreateDirectoryLink(Path.Join(workspace, "output"), "redirect/../client", useJunction: false);
        Assert.Throws<InvalidOperationException>(() => BaseApiConsumerConfiguration.ValidateOutputPath("output", workspace));
    }
    [Theory]
    [InlineData(false, "external", false)]
    [InlineData(true, "external", false)]
    [InlineData(false, "workspace", false)]
    [InlineData(true, "workspace", false)]
    [InlineData(false, "indirect", false)]
    [InlineData(true, "indirect", false)]
    [InlineData(false, "workspace", true)]
    [InlineData(true, "workspace", true)]
    public async Task GenerateClientPreservesFilesWhenOutputLinkLeavesWorkspaceAsync(bool useJunction, string targetKind, bool changeWorkingDirectory)
    {
        Directory.CreateDirectory(workspace);
        var originalDirectory = Directory.GetCurrentDirectory();
        var outputPath = Path.Join(workspace, "output");
        var targetPath = targetKind switch
        {
            "external" => outside,
            "workspace" => workspace,
            "indirect" => Path.Join(outside, "client"),
            _ => throw new ArgumentOutOfRangeException(nameof(targetKind)),
        };
        var nestedDirectory = Directory.CreateDirectory(Path.Join(targetPath, "data")).FullName;
        var looseFile = Path.Join(targetPath, "keep.txt");
        var nestedFile = Path.Join(nestedDirectory, "keep.txt");
        var cancellationToken = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(looseFile, "loose file", cancellationToken);
        await File.WriteAllTextAsync(nestedFile, "nested file", cancellationToken);
        using var httpClient = new HttpClient();
        try
        {
            Directory.SetCurrentDirectory(workspace);
            var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration
            {
                OutputPath = outputPath,
                OpenAPIFilePath = Path.Join(tempPath, "missing.yaml"),
                CleanOutput = true,
                NoWorkspace = false,
            }, httpClient, useKiotaConfig: true);
            Directory.CreateDirectory(outputPath);
            BaseApiConsumerConfiguration.ValidateOutputPath("output", workspace);
            Directory.Delete(outputPath);
            if (targetKind == "indirect")
            {
                CreateDirectoryLink(Path.Join(workspace, "escape"), outside, useJunction);
                targetPath = Path.Join(workspace, "escape", "client");
            }
            CreateDirectoryLink(outputPath, targetPath, useJunction);
            if (changeWorkingDirectory)
                Directory.SetCurrentDirectory(tempPath);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => builder.GenerateClientAsync(cancellationToken));

            var validationException = Assert.IsType<InvalidOperationException>(exception.InnerException);
            Assert.Contains("subdirectory of the workspace", validationException.Message, StringComparison.Ordinal);
            Assert.Equal("loose file", await File.ReadAllTextAsync(looseFile, cancellationToken));
            Assert.Equal("nested file", await File.ReadAllTextAsync(nestedFile, cancellationToken));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
            if (Directory.Exists(outputPath) || new DirectoryInfo(outputPath).LinkTarget is not null)
                Directory.Delete(outputPath);
        }
    }
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task GenerateClientRejectsNewOutputUnderLinkLeavingWorkspaceAsync(bool useJunction, bool cleanOutput)
    {
        var inside = Path.Join(workspace, "real");
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(outside);
        var linkPath = Path.Join(workspace, "link");
        var outputPath = Path.Join(linkPath, "new-client");
        var descriptionPath = Path.Join(tempPath, "description.yaml");
        var cancellationToken = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(descriptionPath, """
        openapi: 3.0.4
        info:
          title: Test API
          version: 1.0.0
        servers:
          - url: https://example.org
        paths:
          /items:
            get:
              operationId: getItems
              responses:
                '200':
                  description: Success
        """, cancellationToken);
        CreateDirectoryLink(linkPath, inside, useJunction);
        BaseApiConsumerConfiguration.ValidateOutputPath("link/new-client", workspace);
        Directory.Delete(linkPath);
        CreateDirectoryLink(linkPath, outside, useJunction);
        using var httpClient = new HttpClient();
        var originalDirectory = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(workspace);
            var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration
            {
                OutputPath = outputPath,
                OpenAPIFilePath = descriptionPath,
                ClientClassName = "TestClient",
                CleanOutput = cleanOutput,
                NoWorkspace = false,
            }, httpClient, useKiotaConfig: true);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => builder.GenerateClientAsync(cancellationToken));

            var validationException = Assert.IsType<InvalidOperationException>(exception.InnerException);
            Assert.Contains("subdirectory of the workspace", validationException.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Join(outside, "new-client")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratesOutsideWorkspaceWithCleanOutputWhenWorkspaceDisabledAsync(bool generatePlugin)
    {
        Directory.CreateDirectory(workspace);
        var nestedDirectory = Directory.CreateDirectory(Path.Join(outside, "data")).FullName;
        var looseFile = Path.Join(outside, "old.txt");
        var nestedFile = Path.Join(nestedDirectory, "old.txt");
        var descriptionPath = Path.Join(tempPath, "description.yaml");
        var cancellationToken = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(looseFile, "old file", cancellationToken);
        await File.WriteAllTextAsync(nestedFile, "old nested file", cancellationToken);
        await File.WriteAllTextAsync(descriptionPath, """
        openapi: 3.0.4
        info:
          title: Test API
          version: 1.0.0
        servers:
          - url: https://example.org
        paths:
          /items:
            get:
              operationId: getItems
              responses:
                '200':
                  description: Success
        """, cancellationToken);
        using var httpClient = new HttpClient();
        var originalDirectory = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(workspace);
            var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration
            {
                OutputPath = outside,
                OpenAPIFilePath = descriptionPath,
                ClientClassName = "TestClient",
                PluginTypes = generatePlugin ? [PluginType.APIPlugin] : [],
                CleanOutput = true,
                NoWorkspace = true,
            }, httpClient, useKiotaConfig: true);

            var generated = generatePlugin
                ? await builder.GeneratePluginAsync(cancellationToken)
                : await builder.GenerateClientAsync(cancellationToken);

            Assert.True(generated);
            Assert.False(File.Exists(looseFile));
            Assert.False(Directory.Exists(nestedDirectory));
            Assert.True(File.Exists(Path.Join(outside, generatePlugin ? "testclient-apiplugin.json" : "TestClient.cs")));
            Assert.False(Directory.Exists(Path.Join(workspace, WorkspaceConfigurationStorageService.KiotaDirectorySegment)));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
        }
    }
    private void CreateDirectoryLink(string linkPath, string targetPath, bool useJunction)
    {
        if (useJunction)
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
            directoryLinks.Add(linkPath);
            Assert.NotNull(new DirectoryInfo(linkPath).LinkTarget);
            return;
        }
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            directoryLinks.Add(linkPath);
        }
        catch (UnauthorizedAccessException ex) when (OperatingSystem.IsWindows())
        {
            Assert.Skip($"Symbolic link creation is not permitted: {ex.Message}");
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xFFFF) == 1314)
        {
            Assert.Skip($"Symbolic link creation requires a privilege not held by this process: {ex.Message}");
        }
    }
    private async Task WriteWorkspaceConfigurationAsync(string content)
    {
        var configurationDirectory = Path.Combine(tempPath, WorkspaceConfigurationStorageService.KiotaDirectorySegment);
        Directory.CreateDirectory(configurationDirectory);
        await File.WriteAllTextAsync(Path.Combine(configurationDirectory, WorkspaceConfigurationStorageService.ConfigurationFileName), content, TestContext.Current.CancellationToken);
    }
    public void Dispose()
    {
        foreach (var link in directoryLinks.Where(static link => new DirectoryInfo(link).LinkTarget is not null))
        {
            if (OperatingSystem.IsWindows())
                Directory.Delete(link);
            else
                File.Delete(link);
        }
        if (Directory.Exists(tempPath))
            Directory.Delete(tempPath, true);
        GC.SuppressFinalize(this);
    }

    [CollectionDefinition(nameof(WorkspaceConfigurationStorageServiceTestsCollection), DisableParallelization = true)]
    public sealed class WorkspaceConfigurationStorageServiceTestsCollection
    {
    }
}
