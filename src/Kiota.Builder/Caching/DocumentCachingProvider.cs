using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AsyncKeyedLock;
using Kiota.Builder.SearchProviders.GitHub.Authentication;
using Microsoft.Extensions.Logging;

namespace Kiota.Builder.Caching;

public partial class DocumentCachingProvider
{
    private static readonly ThreadLocal<HashAlgorithm> HashAlgorithm = new(SHA256.Create);
    public bool ClearCache
    {
        get; set;
    }
    private readonly HttpClient HttpClient;
    private readonly ILogger Logger;
    private readonly string temporaryDirectory;
    public TimeSpan Duration { get; set; } = TimeSpan.FromHours(1);
    public DocumentCachingProvider(HttpClient client, ILogger logger) : this(client, logger, Path.GetTempPath())
    {
    }
    internal DocumentCachingProvider(HttpClient client, ILogger logger, string temporaryDirectory)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrEmpty(temporaryDirectory);
        if (!Path.IsPathFullyQualified(temporaryDirectory))
            throw new ArgumentException("The cache temporary directory must be fully qualified.", nameof(temporaryDirectory));
        HttpClient = client;
        Logger = logger;
        this.temporaryDirectory = Path.GetFullPath(temporaryDirectory);
    }
    private static string GetCacheDirectory(string temporaryDirectory) => Path.Combine(temporaryDirectory, Constants.TempDirectoryName, "cache");

    public static bool DeleteCache(CancellationToken cancellationToken = default)
    {
        try
        {
            return DeleteCache(Path.GetTempPath(), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Could not clear the temporary HTTP response cache: {ex.Message}", ex);
        }
    }

    internal static bool DeleteCache(string temporaryDirectory, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var kiotaDirectory = Path.Combine(temporaryDirectory, Constants.TempDirectoryName);
        // A system temp directory can be shared. Refuse unsafe ownership, permissions and links.
        if (!TokenCacheSecurity.EnsureDirectory(kiotaDirectory, false, false))
            return false;
        return DeleteDirectory(GetCacheDirectory(temporaryDirectory));

        bool DeleteDirectory(string path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TokenCacheSecurity.EnsureDirectory(path, false, false))
                return false;
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Cannot clear the HTTP response cache because it contains a symbolic link or junction.");
                if (entry is DirectoryInfo)
                    DeleteDirectory(entry.FullName);
                else
                    File.Delete(entry.FullName);
            }
            Directory.Delete(path);
            return true;
        }
    }
    public Task<Stream> GetDocumentAsync(Uri documentUri, string intermediateFolderName, string fileName, string? accept = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentUri);
        ValidatePathComponent(intermediateFolderName, nameof(intermediateFolderName));
        ValidatePathComponent(fileName, nameof(fileName));
        return GetDocumentInternalAsync(documentUri, intermediateFolderName, fileName, false, accept, cancellationToken);
    }
    private static void ValidatePathComponent(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrEmpty(value, parameterName);
        var deviceName = value.Split('.')[0].TrimEnd(' ');
        var reserved = deviceName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Length == 4 &&
            (deviceName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || deviceName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            (deviceName[3] is >= '1' and <= '9' or '\u00B9' or '\u00B2' or '\u00B3');
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || Path.IsPathRooted(value) ||
            value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            value.IndexOfAny(['/', '\\', ':', '<', '>', '"', '|', '?', '*']) >= 0 ||
            value.EndsWith('.') || value.EndsWith(' ') || reserved)
            throw new ArgumentException("Cache paths must use a single safe filename component.", parameterName);
    }

    private void EnsureCacheDirectories(string intermediateFolderName, string hashedUrl)
    {
        var current = temporaryDirectory;
        foreach (var segment in new[] { Constants.TempDirectoryName, "cache", intermediateFolderName, hashedUrl })
        {
            current = Path.Combine(current, segment);
            if (!TokenCacheSecurity.EnsureDirectory(current, false, false))
                TokenCacheSecurity.EnsureDirectory(current, false);
        }
    }

    private static bool ValidateExistingCacheFile(string target)
    {
        try
        {
            TokenCacheSecurity.ValidateFile(target, privateFile: false);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private async Task<Stream> GetDocumentInternalAsync(Uri documentUri, string intermediateFolderName, string fileName, bool couldNotDelete, string? accept, CancellationToken token)
    {
        var hashedUrl = Convert.ToHexString((HashAlgorithm.Value ?? throw new InvalidOperationException("unable to get hash algorithm")).ComputeHash(Encoding.UTF8.GetBytes(documentUri.ToString()))).Replace("-", string.Empty, StringComparison.OrdinalIgnoreCase);
        var cacheDirectory = Path.GetFullPath(GetCacheDirectory(temporaryDirectory));
        var target = Path.GetFullPath(Path.Combine(cacheDirectory, intermediateFolderName, hashedUrl, fileName));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!target.StartsWith(cacheDirectory + Path.DirectorySeparatorChar, comparison))
            throw new InvalidOperationException("The document cache path resolves outside the cache directory.");
        using (await _locks.LockAsync(target, token).ConfigureAwait(false))
        {// if multiple clients are being updated for the same description, we'll have concurrent download of the file without the lock
            EnsureCacheDirectories(intermediateFolderName, hashedUrl);
            if (!ValidateExistingCacheFile(target) || couldNotDelete)
                return await DownloadDocumentFromSourceAsync(documentUri, target, accept, token).ConfigureAwait(false);

            var lastModificationDate = File.GetLastWriteTime(target);
            if (lastModificationDate.Add(Duration) > DateTime.Now && !ClearCache)
            {
                LogCacheFileUpToDate(target, ClearCache);
                return TokenCacheSecurity.OpenRead(target, privateFile: false);
            }
            else
            {
                LogCacheFileOutOfDate(target, documentUri);
                try
                {
                    File.Delete(target);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    couldNotDelete = true;
                    LogCouldNotDeleteCache(target, ex.Message);
                }
            }
        }
        return await GetDocumentInternalAsync(documentUri, intermediateFolderName, fileName, couldNotDelete, accept, token).ConfigureAwait(false);
    }
    private static readonly AsyncKeyedLocker<string> _locks = new(o =>
    {
        o.PoolSize = 20;
        o.PoolInitialFill = 1;
    });
    private async Task<Stream> DownloadDocumentFromSourceAsync(Uri documentUri, string target, string? accept, CancellationToken token)
    {
        LogCacheFileNotFound(target, documentUri);
        var directory = Path.GetDirectoryName(target);
        Stream content = Stream.Null;
        try
        {
            using var requestMessage = new HttpRequestMessage(HttpMethod.Get, documentUri);
            if (!string.IsNullOrEmpty(accept))
                requestMessage.Headers.Add("Accept", accept);
            using var responseMessage = await HttpClient.SendAsync(requestMessage, token).ConfigureAwait(false);
            responseMessage.EnsureSuccessStatusCode();
            content = new MemoryStream();
            await responseMessage.Content.CopyToAsync(content, token).ConfigureAwait(false);
            if (documentUri.IsLoopback)
            {
                LogSkippingCacheWrite(documentUri);
            }
            else
            {
                var temporaryPath = Path.Combine(directory!, Path.GetRandomFileName());
                var created = false;
                try
                {
                    var fileStream = TokenCacheSecurity.CreateFile(temporaryPath);
                    created = true;
                    await using (fileStream.ConfigureAwait(false))
                    {
                        content.Position = 0;
                        await content.CopyToAsync(fileStream, token).ConfigureAwait(false);
                        await fileStream.FlushAsync(token).ConfigureAwait(false);
                    }
                    TokenCacheSecurity.ValidateFile(temporaryPath);
                    token.ThrowIfCancellationRequested();
                    ValidateExistingCacheFile(target);
                    try
                    {
                        File.Move(temporaryPath, target, true);
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        LogCouldNotWriteCache(target, ex.Message);
                    }
                }
                finally
                {
                    if (created)
                        File.Delete(temporaryPath);
                }
            }
            content.Position = 0;
            return content;
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"Could not download the file at {documentUri}, reason: {ex.Message}", ex);
        }
        catch (IOException ex)
        {
            LogCouldNotWriteCache(target, ex.Message);
            content.Position = 0;
            return content;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "cache file {CacheFile} is up to date and clearCache is {ClearCache}, using it")]
    private partial void LogCacheFileUpToDate(string cacheFile, bool clearCache);

    [LoggerMessage(Level = LogLevel.Debug, Message = "cache file {CacheFile} is out of date, downloading from {Url}")]
    private partial void LogCacheFileOutOfDate(string cacheFile, Uri url);

    [LoggerMessage(Level = LogLevel.Warning, Message = "could not delete cache file {CacheFile}, reason: {Reason}")]
    private partial void LogCouldNotDeleteCache(string cacheFile, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "cache file {CacheFile} not found, downloading from {Url}")]
    private partial void LogCacheFileNotFound(string cacheFile, Uri url);

    [LoggerMessage(Level = LogLevel.Information, Message = "skipping cache write for URI {Uri} as it is a loopback address")]
    private partial void LogSkippingCacheWrite(Uri uri);

    [LoggerMessage(Level = LogLevel.Warning, Message = "could not write to cache file {CacheFile}, reason: {Reason}")]
    private partial void LogCouldNotWriteCache(string cacheFile, string reason);
}
