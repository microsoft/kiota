using System;
using System.IO;
using Kiota.Builder.Logging;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kiota.Builder.Tests.Logging;

public sealed class FileLoggerTests : IDisposable
{
    private readonly string _logDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    public FileLoggerTests()
    {
        Directory.CreateDirectory(_logDirectory);
    }
    [Fact]
    public void CleansUpFileWhenNoLogs()
    {
        using (var logger = new FileLogLogger(_logDirectory, LogLevel.Warning, "test"))
        { //using this format intentionally to ensure the dispose is called before the assert
            logger.LogInformation("test");
        }
        Assert.False(File.Exists(Path.Combine(_logDirectory, FileLogLogger.LogFileName)));
    }
    [Fact]
    public void KeepsLogFileWhenLogs()
    {
        using (var logger = new FileLogLogger(_logDirectory, LogLevel.Warning, "test"))
        { //using this format intentionally to ensure the dispose is called before the assert
            logger.LogWarning("test");
        }
        Assert.True(File.Exists(Path.Combine(_logDirectory, FileLogLogger.LogFileName)));
    }

    [Theory]
    [InlineData("https://user:password@example.com:8443/openapi%20file.yaml?sig=secret#fragment", "https://example.com:8443/openapi%20file.yaml")]
    [InlineData("https://us%65r:pass%3Aword@example.com/openapi.yaml?token=secret%20suffix", "https://example.com/openapi.yaml")]
    [InlineData("http://[::1]:8080/openapi.yaml?redirect=https%3A%2F%2Fother.example%2F%3Ftoken%3Dsecret#fragment", "http://[::1]:8080/openapi.yaml")]
    [InlineData("https://example.com/openapi.yaml", "https://example.com/openapi.yaml")]
    [InlineData("C:\\workspace\\openapi.yaml", "C:\\workspace\\openapi.yaml")]
    [InlineData("https://user:password@", "[REDACTED URL]")]
    [InlineData("  HTTPS://user:password@ ", "[REDACTED URL]")]
    [InlineData("https:user:password@", "[REDACTED URL]")]
    public void RemovesSensitiveUrlComponentsWithoutChangingLocalPaths(string location, string expected)
    {
        Assert.Equal(expected, DiagnosticFormatter.FormatLocation(location));
    }

    public void Dispose()
    {
        if (Directory.Exists(_logDirectory))
            Directory.Delete(_logDirectory, true);
    }
}
