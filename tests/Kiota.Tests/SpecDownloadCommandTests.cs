using System;
using System.Collections.Generic;
using System.CommandLine;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using kiota;
using kiota.Handlers;
using Kiota.Builder.SearchProviders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kiota.Tests;

public class SpecDownloadCommandTests
{
    [Theory]
    [InlineData(false, "y\n", false, false)]
    [InlineData(true, "YES\n", false, false)]
    [InlineData(false, "", true, true)]
    [InlineData(true, "", true, true)]
    public async Task AcceptanceFetchesTheDisplayedExactResultAsync(bool download, string input, bool redirected, bool assumeYes)
    {
        using var fixture = new CommandFixture(input, redirected);
        var root = fixture.CreateRoot(download);
        var arguments = fixture.Arguments(download);
        if (assumeYes)
            arguments.Add("--yes");
        Assert.Equal(0, await root.Parse(arguments.ToArray()).InvokeAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, fixture.SearchCount);
        Assert.Equal([fixture.Destination], fixture.Requests);
        Assert.Contains(fixture.Destination.AbsoluteUri, fixture.Error.ToString());
        Assert.DoesNotContain("wrong.example", fixture.Error.ToString());
        if (download)
            Assert.Equal(CommandFixture.Specification, await File.ReadAllTextAsync(fixture.OutputPath, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("y\n", false, false, true)]
    [InlineData("n\n", false, false, false)]
    [InlineData("", true, false, false)]
    [InlineData("", true, true, true)]
    public async Task ShowConfirmsRewrittenApisGuruDestinationAsync(string input, bool redirected, bool assumeYes, bool accepted)
    {
        var path = $"{Guid.NewGuid():N}/openapi.json";
        using var fixture = new CommandFixture(input, redirected)
        {
            SearchKey = "github::test/repo",
            SearchDescriptionUrl = new Uri($"https://api.apis.guru/{path}"),
            Destination = new Uri($"https://raw.githubusercontent.com/APIs-guru/openapi-directory/gh-pages/{path}"),
        };
        var root = fixture.CreateRoot(false);
        var arguments = fixture.Arguments(false);
        if (assumeYes)
            arguments.Add("--yes");
        Assert.Equal(accepted ? 0 : 1, await root.Parse(arguments.ToArray()).InvokeAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, fixture.SearchCount);
        Assert.Contains(fixture.Destination.AbsoluteUri, fixture.Error.ToString());
        Assert.DoesNotContain("https://api.apis.guru/", fixture.Error.ToString());
        if (accepted)
            Assert.Equal([fixture.Destination], fixture.Requests);
        else
            Assert.Empty(fixture.Requests);
    }

    [Theory]
    [InlineData(false, "n\n", false)]
    [InlineData(true, "n\n", false)]
    [InlineData(false, "", false)]
    [InlineData(true, "", false)]
    [InlineData(false, "y\n", true)]
    [InlineData(true, "y\n", true)]
    public async Task RefusalNeverFetchesOrCreatesOutputAsync(bool download, string input, bool redirected)
    {
        using var fixture = new CommandFixture(input, redirected);
        var root = fixture.CreateRoot(download);
        Assert.Equal(1, await root.Parse(fixture.Arguments(download).ToArray()).InvokeAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, fixture.SearchCount);
        Assert.Empty(fixture.Requests);
        Assert.False(Directory.Exists(fixture.OutputDirectory));
        Assert.Contains("Download cancelled", fixture.Error.ToString());
    }

    [Fact]
    public async Task RefusalPreservesExistingOutputWithCleanOutputAsync()
    {
        using var fixture = new CommandFixture("n\n", false);
        Directory.CreateDirectory(fixture.OutputDirectory);
        await File.WriteAllTextAsync(fixture.OutputPath, "existing output", TestContext.Current.CancellationToken);
        var root = fixture.CreateRoot(true);
        var arguments = fixture.Arguments(true);
        arguments.Add("--clean-output");
        Assert.Equal(1, await root.Parse(arguments.ToArray()).InvokeAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(fixture.Requests);
        Assert.Equal("existing output", await File.ReadAllTextAsync(fixture.OutputPath, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CancellationDoesNotFetchOrCreateOutputAsync(bool download, bool assumeYes)
    {
        using var fixture = new CommandFixture("y\n", false);
        var root = fixture.CreateRoot(download);
        var arguments = fixture.Arguments(download);
        if (assumeYes)
            arguments.Add("--yes");
        var parseResult = root.Parse(arguments.ToArray());
        var handler = (BaseKiotaCommandHandler)root.Subcommands.Single(x => x.Name == (download ? "download" : "show")).Action;
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        Assert.Equal(1, await handler.InvokeAsync(parseResult, cts.Token));
        Assert.Empty(fixture.Requests);
        Assert.False(Directory.Exists(fixture.OutputDirectory));
        Assert.Contains("Download cancelled", fixture.Error.ToString());
    }

    [Fact]
    public async Task ShowShortSearchKeyAlsoRequiresConfirmationAsync()
    {
        using var fixture = new CommandFixture("n\n", false);
        var root = fixture.CreateRoot(false);
        Assert.Equal(1, await root.Parse(["show", "-k", "test::selected"])
            .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, fixture.SearchCount);
        Assert.Empty(fixture.Requests);
        Assert.Contains("[y/N]", fixture.Error.ToString());
    }

    [Fact]
    public async Task DirectShowInputDoesNotPromptOrSearchAsync()
    {
        using var fixture = new CommandFixture("n\n", true);
        var root = fixture.CreateRoot(false);
        Assert.Equal(0, await root.Parse(["show", "--openapi", fixture.Destination.AbsoluteUri, "--clear-cache"])
            .InvokeAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, fixture.SearchCount);
        Assert.Equal([fixture.Destination], fixture.Requests);
        Assert.Empty(fixture.Error.ToString());
    }

    [Theory]
    [InlineData("show")]
    [InlineData("download")]
    [InlineData("search")]
    [InlineData("info")]
    public void YesFlagIsScopedToAffectedCommands(string commandName)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var root = KiotaHost.GetRootCommand(services);
        var command = root.Subcommands.Single(x => x.Name == commandName);
        Assert.Equal(commandName is "show" or "download", command.Options.Any(x => x.Name == "--yes"));
        Assert.DoesNotContain(command.Options.SelectMany(x => x.Aliases), x => x == "-y");
    }

    private sealed class CommandFixture : IDisposable
    {
        internal const string Specification = """
            {"openapi":"3.0.3","info":{"title":"Consent Test","version":"1.0"},"paths":{"/pets":{"get":{"responses":{"200":{"description":"OK"}}}}}}
            """;
        internal Uri Destination { get; init; } = new($"https://spec.example/{Guid.NewGuid():N}/openapi.json");
        internal Uri SearchDescriptionUrl
        {
            get; init;
        }
        internal string SearchKey { get; init; } = "test::selected";
        internal string OutputDirectory { get; } = Path.Combine(Path.GetTempPath(), $"kiota-consent-{Guid.NewGuid():N}");
        internal string OutputPath => Path.Combine(OutputDirectory, "openapi.json");
        internal StringWriter Error { get; } = new(CultureInfo.InvariantCulture);
        internal List<Uri> Requests { get; } = [];
        internal int SearchCount
        {
            get; private set;
        }
        private readonly StringReader _input;
        private readonly bool _redirected;
        private readonly HttpClient _client;
        private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
        private readonly List<IDisposable> _handlers = [];

        internal CommandFixture(string input, bool redirected)
        {
            _input = new(input);
            _redirected = redirected;
            _client = new HttpClient(new RecordingHandler(this));
        }

        internal List<string> Arguments(bool download) => download
            ? ["download", SearchKey, "--output", OutputPath]
            : ["show", "--search-key", SearchKey, "--clear-cache"];

        internal RootCommand CreateRoot(bool download)
        {
            var root = KiotaHost.GetRootCommand(_services);
            foreach (var handler in root.Subcommands.Select(x => x.Action).OfType<IDisposable>())
                _handlers.Add(handler);
            var command = root.Subcommands.Single(x => x.Name == (download ? "download" : "show"));
            var confirmation = new SpecDownloadConfirmation { Input = _input, Error = Error, IsInputRedirected = () => _redirected };
            if (download)
            {
                var original = (KiotaDownloadCommandHandler)command.Action;
                var handler = new DownloadHandler(this)
                {
                    YesOption = original.YesOption,
                    DownloadConfirmation = confirmation,
                    SearchTermArgument = original.SearchTermArgument,
                    VersionOption = original.VersionOption,
                    OutputPathOption = original.OutputPathOption,
                    ClearCacheOption = original.ClearCacheOption,
                    CleanOutputOption = original.CleanOutputOption,
                    DisableSSLValidationOption = original.DisableSSLValidationOption,
                    LogLevelOption = original.LogLevelOption,
                    ServiceProvider = _services,
                };
                command.Action = handler;
                _handlers.Add(handler);
            }
            else
            {
                var original = (KiotaShowCommandHandler)command.Action;
                var handler = new ShowHandler(this)
                {
                    YesOption = original.YesOption,
                    DownloadConfirmation = confirmation,
                    DescriptionOption = original.DescriptionOption,
                    SearchTermOption = original.SearchTermOption,
                    VersionOption = original.VersionOption,
                    MaxDepthOption = original.MaxDepthOption,
                    IncludePatternsOption = original.IncludePatternsOption,
                    ExcludePatternsOption = original.ExcludePatternsOption,
                    ClearCacheOption = original.ClearCacheOption,
                    ManifestOption = original.ManifestOption,
                    DisableSSLValidationOption = original.DisableSSLValidationOption,
                    AllowedExternalOriginsOption = original.AllowedExternalOriginsOption,
                    LogLevelOption = original.LogLevelOption,
                    ServiceProvider = _services,
                };
                command.Action = handler;
                _handlers.Add(handler);
            }
            return root;
        }

        private Task<IDictionary<string, SearchResult>> SearchAsync()
        {
            SearchCount++;
            return Task.FromResult<IDictionary<string, SearchResult>>(new Dictionary<string, SearchResult>
            {
                ["test::other"] = new("Wrong result", "", null, new Uri("https://wrong.example/openapi.json"), []),
                [SearchKey] = new("Selected result", "", new Uri("https://service.example"), SearchDescriptionUrl ?? Destination, []),
            });
        }

        public void Dispose()
        {
            foreach (var handler in _handlers)
                handler.Dispose();
            _client.Dispose();
            _input.Dispose();
            Error.Dispose();
            _services.Dispose();
            if (Directory.Exists(OutputDirectory))
                Directory.Delete(OutputDirectory, true);
            var cacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Destination.ToString())));
            foreach (var category in new[] { "download", "generation" })
            {
                var cacheDirectory = Path.Combine(Path.GetTempPath(), "kiota", "cache", category, cacheKey);
                if (Directory.Exists(cacheDirectory))
                    Directory.Delete(cacheDirectory, true);
            }
        }

        private sealed class RecordingHandler(CommandFixture fixture) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.Equal(fixture.Destination, request.RequestUri);
                fixture.Requests.Add(request.RequestUri);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Specification) });
            }
        }

        private sealed class ShowHandler : KiotaShowCommandHandler
        {
            private readonly CommandFixture _fixture;
            internal ShowHandler(CommandFixture fixture)
            {
                _fixture = fixture;
                Configuration.Update.Disabled = true;
            }
            protected override HttpClient GetHttpClient() => _fixture._client;
            protected override Task<IDictionary<string, SearchResult>> SearchAsync(string searchTerm, string version, ILoggerFactory loggerFactory, CancellationToken cancellationToken) => _fixture.SearchAsync();
        }

        private sealed class DownloadHandler : KiotaDownloadCommandHandler
        {
            private readonly CommandFixture _fixture;
            internal DownloadHandler(CommandFixture fixture)
            {
                _fixture = fixture;
                Configuration.Update.Disabled = true;
            }
            protected override HttpClient GetHttpClient() => _fixture._client;
            protected override Task<IDictionary<string, SearchResult>> SearchAsync(string searchTerm, string version, ILoggerFactory loggerFactory, CancellationToken cancellationToken) => _fixture.SearchAsync();
        }
    }
}
