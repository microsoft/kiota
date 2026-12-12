using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using kiota.Handlers;
using Kiota.Builder.SearchProviders.GitHub.Authentication;
using Moq;
using Xunit;

namespace Kiota.Tests;

public class GitHubLogoutTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearsOtherCredentialWhenOneStoreFailsAsync(bool deviceFails)
    {
        var device = new Mock<ITokenStorageService>();
        var pat = new Mock<ITokenStorageService>();
        var failing = deviceFails ? device : pat;
        var working = deviceFails ? pat : device;
        failing.Setup(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>())).Throws(new IOException("Unsafe cache."));
        working.Setup(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await Assert.ThrowsAsync<IOException>(() => KiotaGitHubLogoutCommandHandler.DeleteTokensAsync(device.Object, pat.Object, TestContext.Current.CancellationToken));
        device.Verify(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>()), Times.Once);
        pat.Verify(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task ReportsWhetherAnyCredentialWasClearedAsync(bool deviceDeleted, bool patDeleted, bool expected)
    {
        var device = new Mock<ITokenStorageService>();
        var pat = new Mock<ITokenStorageService>();
        device.Setup(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(deviceDeleted);
        pat.Setup(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(patDeleted);
        Assert.Equal(expected, await KiotaGitHubLogoutCommandHandler.LogoutAsync(
            device.Object, pat.Object, _ => false, _ => false, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearsCacheAndBackupsEvenWhenCredentialDeletionFailsAsync(bool deviceFails)
    {
        var device = new Mock<ITokenStorageService>();
        var pat = new Mock<ITokenStorageService>();
        var failing = deviceFails ? device : pat;
        var working = deviceFails ? pat : device;
        failing.Setup(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>())).Throws(new IOException("Credential deletion failed."));
        working.Setup(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var cache = new Mock<Func<CancellationToken, bool>>();
        cache.Setup(x => x(It.IsAny<CancellationToken>())).Returns(true);
        var backups = new Mock<Func<CancellationToken, bool>>();
        backups.Setup(x => x(It.IsAny<CancellationToken>())).Returns(true);

        await Assert.ThrowsAsync<IOException>(() => KiotaGitHubLogoutCommandHandler.LogoutAsync(
            device.Object, pat.Object, cache.Object, backups.Object, TestContext.Current.CancellationToken));

        cache.Verify(x => x(TestContext.Current.CancellationToken), Times.Once);
        backups.Verify(x => x(TestContext.Current.CancellationToken), Times.Once);
        working.Verify(x => x.DeleteTokenAsync(TestContext.Current.CancellationToken), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AttemptsAllCleanupAndReportsTemporaryDataDeletionFailureAsync(bool backupFails)
    {
        var device = new Mock<ITokenStorageService>();
        var pat = new Mock<ITokenStorageService>();
        device.Setup(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        pat.Setup(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var cache = new Mock<Func<CancellationToken, bool>>();
        var backups = new Mock<Func<CancellationToken, bool>>();
        var failing = backupFails ? backups : cache;
        var working = backupFails ? cache : backups;
        failing.Setup(x => x(It.IsAny<CancellationToken>())).Throws(new IOException("Temporary data deletion failed."));
        working.Setup(x => x(It.IsAny<CancellationToken>())).Returns(true);

        await Assert.ThrowsAsync<IOException>(() => KiotaGitHubLogoutCommandHandler.LogoutAsync(
            device.Object, pat.Object, cache.Object, backups.Object, TestContext.Current.CancellationToken));

        device.Verify(x => x.DeleteTokenAsync(TestContext.Current.CancellationToken), Times.Once);
        pat.Verify(x => x.DeleteTokenAsync(TestContext.Current.CancellationToken), Times.Once);
        cache.Verify(x => x(TestContext.Current.CancellationToken), Times.Once);
        backups.Verify(x => x(TestContext.Current.CancellationToken), Times.Once);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task ClearsTemporaryDataWhenAlreadyLoggedOutAsync(bool cacheDeleted, bool backupsDeleted, bool expected)
    {
        var device = new Mock<ITokenStorageService>();
        var pat = new Mock<ITokenStorageService>();
        device.Setup(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        pat.Setup(x => x.DeleteTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var cache = new Mock<Func<CancellationToken, bool>>();
        cache.Setup(x => x(It.IsAny<CancellationToken>())).Returns(cacheDeleted);
        var backups = new Mock<Func<CancellationToken, bool>>();
        backups.Setup(x => x(It.IsAny<CancellationToken>())).Returns(backupsDeleted);

        Assert.Equal(expected, await KiotaGitHubLogoutCommandHandler.LogoutAsync(
            device.Object, pat.Object, cache.Object, backups.Object, TestContext.Current.CancellationToken));

        cache.Verify(x => x(TestContext.Current.CancellationToken), Times.Once);
        backups.Verify(x => x(TestContext.Current.CancellationToken), Times.Once);
    }
}
