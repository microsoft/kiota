using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Kiota.Builder.SearchProviders.GitHub.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Kiota.Builder.Plugins
{

    internal partial class AdaptiveCardTemplate
    {
        private readonly ILogger<KiotaBuilder> Logger;
        private readonly string? AdaptiveCard;

        public AdaptiveCardTemplate(ILogger<KiotaBuilder> logger)
        {
            Logger = logger;
            AdaptiveCard = LoadEmbeddedResource("Kiota.Builder.Resources.AdaptiveCardTemplate.json");
        }

        private string? LoadEmbeddedResource(string resourceName)
        {
            var assembly = typeof(AdaptiveCardTemplate).Assembly;
            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream != null)
            {
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            LogFailedToLoadEmbeddedResource(resourceName);
            return null;
        }

        [LoggerMessage(Level = LogLevel.Critical, Message = "Failed to load embedded resource: {ResourceName}")]
        private partial void LogFailedToLoadEmbeddedResource(string resourceName);

        public void Write(string filePath)
        {
            try
            {
                if (AdaptiveCard is null)
                {
                    throw new IOException("Failed to load the adaptive card from the embedded resource");
                }

                string? directoryPath = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(directoryPath))
                {
                    Directory.CreateDirectory(directoryPath);
                }
                var temporaryPath = Path.Combine(directoryPath ?? string.Empty, Path.GetRandomFileName());
                bool created = false;
                try
                {
                    using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        created = true;
                        using var writer = new StreamWriter(stream);
                        writer.Write(AdaptiveCard);
                    }

                    RejectHardLinkedDestination(filePath);
                    // Replace the directory entry rather than writing through a destination that could change after validation.
                    File.Move(temporaryPath, filePath, overwrite: true);
                    created = false;
                }
                finally
                {
                    if (created)
                        File.Delete(temporaryPath);
                }
            }
            catch (IOException e)
            {
                throw new IOException($"Failed to write to file {filePath}", e);
            }
        }

        private static void RejectHardLinkedDestination(string filePath)
        {
            try
            {
                if ((File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0)
                    return; // A validated symbolic link is replaced, not followed.
                var linkCount = OperatingSystem.IsWindows()
                    ? GetWindowsLinkCount(filePath)
                    : TokenCacheSecurity.GetUnixFileLinkCount(filePath);
                if (linkCount > 1)
                    throw new InvalidOperationException("The generated adaptive card template must not overwrite a hard-linked file.");
            }
            catch (FileNotFoundException)
            {
                // There is no existing destination to validate.
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException("The generated adaptive card template destination links could not be validated.", ex);
            }
        }

        [SupportedOSPlatform("windows")]
        private static uint GetWindowsLinkCount(string path)
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int fileStandardInfo = 1;
            if (!GetFileInformationByHandleEx(handle, fileStandardInfo, out var information, (uint)Marshal.SizeOf<FileStandardInformation>()))
                throw new IOException("Unable to validate adaptive card destination links.", new Win32Exception(Marshal.GetLastPInvokeError()));
            return information.NumberOfLinks;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct FileStandardInformation
        {
            [FieldOffset(16)] internal uint NumberOfLinks;
        }

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, out FileStandardInformation information, uint bufferSize);
    }
}
