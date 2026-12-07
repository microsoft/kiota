using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using kiota.Handlers;
using Xunit;

namespace Kiota.Tests;

public class SpecDownloadConfirmationTests
{
    [Theory]
    [InlineData("y\n", true)]
    [InlineData(" YES \n", true)]
    [InlineData("n\n", false)]
    [InlineData("NO\n", false)]
    [InlineData("\n", false)]
    [InlineData("", false)]
    [InlineData("invalid\ny\n", true)]
    [InlineData("invalid\n", false)]
    public async Task RequiresAnAffirmativeAnswerAsync(string input, bool expected)
    {
        using var reader = new StringReader(input);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var confirmation = new SpecDownloadConfirmation { Input = reader, Error = error, IsInputRedirected = () => false };
        Assert.Equal(expected, await confirmation.ConfirmAsync(new Uri("https://example.com/spec.yaml"), false, TestContext.Current.CancellationToken));
        Assert.Contains("[y/N]", error.ToString());
        if (!expected)
            Assert.Contains("Download cancelled", error.ToString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RedirectedInputRequiresTheExplicitFlagAsync(bool assumeYes, bool expected)
    {
        using var reader = new UnavailableReader();
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var confirmation = new SpecDownloadConfirmation { Input = reader, Error = error, IsInputRedirected = () => true };
        Assert.Equal(expected, await confirmation.ConfirmAsync(new Uri("https://example.com/spec.yaml"), assumeYes, TestContext.Current.CancellationToken));
        Assert.Contains("https://example.com/spec.yaml", error.ToString());
        Assert.DoesNotContain("[y/N]", error.ToString());
        if (!assumeYes)
            Assert.Contains("--yes", error.ToString());
    }

    [Fact]
    public async Task UnavailableInputRefusesAsync()
    {
        using var reader = new UnavailableReader();
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var confirmation = new SpecDownloadConfirmation { Input = reader, Error = error, IsInputRedirected = () => false };
        Assert.False(await confirmation.ConfirmAsync(new Uri("https://example.com/spec.yaml"), false, TestContext.Current.CancellationToken));
        Assert.Contains("input is unavailable", error.ToString());
    }

    [Fact]
    public async Task ClosedInputRefusesAsync()
    {
        using var reader = new StringReader("y\n");
        reader.Dispose();
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var confirmation = new SpecDownloadConfirmation { Input = reader, Error = error, IsInputRedirected = () => false };
        Assert.False(await confirmation.ConfirmAsync(new Uri("https://example.com/spec.yaml"), false, TestContext.Current.CancellationToken));
        Assert.Contains("input is unavailable", error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationRefusesEvenWithBypassAsync(bool assumeYes)
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        using var reader = new StringReader("y\n");
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var confirmation = new SpecDownloadConfirmation { Input = reader, Error = error, IsInputRedirected = () => false };
        Assert.False(await confirmation.ConfirmAsync(new Uri("https://example.com/spec.yaml"), assumeYes, cts.Token));
        Assert.Contains("Download cancelled", error.ToString());
    }

    [Fact]
    public async Task CancelsAnOutstandingReadAsync()
    {
        using var cts = new CancellationTokenSource();
        using var reader = new WaitingReader();
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var confirmation = new SpecDownloadConfirmation { Input = reader, Error = error, IsInputRedirected = () => false };
        var pending = confirmation.ConfirmAsync(new Uri("https://example.com/spec.yaml"), false, cts.Token);
        await reader.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        await cts.CancelAsync();
        Assert.False(await pending.WaitAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DisplaysCanonicalAsciiHostWithoutChangingPathOrQueryAsync()
    {
        using var reader = new StringReader("");
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var confirmation = new SpecDownloadConfirmation { Input = reader, Error = error };
        var destination = new Uri("HTTPS://B\u00dcCHER.Example/Spec%20File.YAML?Key=VaLue%2F#Section");
        Assert.True(await confirmation.ConfirmAsync(destination, true, TestContext.Current.CancellationToken));
        Assert.Contains("https://xn--bcher-kva.example/Spec%20File.YAML?Key=VaLue%2F#Section", error.ToString());
    }

    [Fact]
    public async Task KeepsTerminalControlsEscapedAsync()
    {
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var confirmation = new SpecDownloadConfirmation { Error = error };
        var destination = new Uri("https://example.com/Spec%1B%5B31m.yaml?Label=%0A");
        Assert.True(await confirmation.ConfirmAsync(destination, true, TestContext.Current.CancellationToken));
        Assert.Contains(destination.AbsoluteUri, error.ToString());
        Assert.DoesNotContain("\u001b", error.ToString(), StringComparison.Ordinal);
        Assert.Single(error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    private sealed class UnavailableReader : StringReader
    {
        internal UnavailableReader() : base("") { }
        public override ValueTask<string> ReadLineAsync(CancellationToken cancellationToken) => throw new IOException("No input available.");
    }

    private sealed class WaitingReader : StringReader
    {
        internal WaitingReader() : base("") { }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<string> ReadLineAsync(CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        }
    }
}
