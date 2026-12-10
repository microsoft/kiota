using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Kiota.Builder.Lock;
using Xunit;

namespace Kiota.Builder.Tests.Lock;

public class LockManagementServiceTests
{
    [Fact]
    public async Task IgnoresTypeMetadataWhenLoadingLockAsync()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("""
        {
          "$type": "Unexpected.Lock, Unavailable.Assembly",
          "clientClassName": "SafeClient",
          "language": "CSharp",
          "includePatterns": ["/users"],
          "unknown": { "$type": "Unexpected.Nested, Unavailable.Assembly" }
        }
        """));

        var result = await new LockManagementService().GetLockFromStreamAsync(stream, TestContext.Current.CancellationToken);

        Assert.IsType<KiotaLock>(result);
        Assert.Equal("SafeClient", result.ClientClassName);
        Assert.Equal("CSharp", result.Language.ToString());
        Assert.Equal("/users", Assert.Single(result.IncludePatterns));
    }

    [Theory]
    [InlineData("""{"clientClassName":{"$type":"Unexpected.Type, Unavailable.Assembly"}}""")]
    [InlineData("""{"includePatterns":{"$type":"Unexpected.Type, Unavailable.Assembly","$values":["/users"]}}""")]
    [InlineData("[]")]
    public async Task RejectsIncompatibleLockShapesAsync(string payload)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(payload));

        await Assert.ThrowsAsync<JsonException>(() => new LockManagementService().GetLockFromStreamAsync(stream, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DefensiveProgrammingAsync()
    {
        var lockManagementService = new LockManagementService();
        Assert.Throws<ArgumentNullException>(() => lockManagementService.GetDirectoriesContainingLockFile(null));
        await Assert.ThrowsAsync<ArgumentNullException>(() => lockManagementService.GetLockFromDirectoryAsync(null, cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentNullException>(() => lockManagementService.GetLockFromStreamAsync(null, cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentNullException>(() => lockManagementService.WriteLockFileAsync(null, new KiotaLock(), cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentNullException>(() => lockManagementService.WriteLockFileAsync("path", null, cancellationToken: TestContext.Current.CancellationToken));
    }
    [Fact]
    public async Task IdentityAsync()
    {
        var lockManagementService = new LockManagementService();
        var descriptionPath = Path.Combine(Path.GetTempPath(), "description.yml");
        var lockFile = new KiotaLock
        {
            ClientClassName = "foo",
            ClientNamespaceName = "bar",
            DescriptionLocation = descriptionPath,
            AllowedExternalOrigins = ["https://contoso.com/*"],
        };
        var path = Path.GetTempPath();
        await lockManagementService.WriteLockFileAsync(path, lockFile, cancellationToken: TestContext.Current.CancellationToken);
        lockFile.DescriptionLocation = Path.GetFullPath(descriptionPath); // expected since we write the relative path but read to the full path
        var result = await lockManagementService.GetLockFromDirectoryAsync(path, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(lockFile, result, new KiotaLockComparer());
    }
    [Fact]
    public async Task UsesRelativePathsAsync()
    {
        var tmpPath = Path.Combine(Path.GetTempPath(), "tests", "kiota");
        var lockManagementService = new LockManagementService();
        var descriptionPath = Path.Combine(tmpPath, "information", "description.yml");
        var descriptionDirectory = Path.GetDirectoryName(descriptionPath);
        Directory.CreateDirectory(descriptionDirectory);
        var lockFile = new KiotaLock
        {
            DescriptionLocation = descriptionPath,
        };
        var outputDirectory = Path.Combine(tmpPath, "output");
        Directory.CreateDirectory(outputDirectory);
        await lockManagementService.WriteLockFileAsync(outputDirectory, lockFile, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("../information/description.yml", lockFile.DescriptionLocation, StringComparer.OrdinalIgnoreCase);
    }
    [Fact]
    public async Task DeletesALockAsync()
    {
        var lockManagementService = new LockManagementService();
        var descriptionPath = Path.Combine(Path.GetTempPath(), "description.yml");
        var lockFile = new KiotaLock
        {
            ClientClassName = "foo",
            ClientNamespaceName = "bar",
            DescriptionLocation = descriptionPath,
        };
        var path = Path.GetTempPath();
        await lockManagementService.WriteLockFileAsync(path, lockFile, cancellationToken: TestContext.Current.CancellationToken);
        lockManagementService.DeleteLockFile(path);
        Assert.Null(await lockManagementService.GetLockFromDirectoryAsync(path, cancellationToken: TestContext.Current.CancellationToken));
    }
}
