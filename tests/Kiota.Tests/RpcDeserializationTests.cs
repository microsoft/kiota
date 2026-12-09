using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using kiota.Handlers;
using Nerdbank.Streams;
using Xunit;

namespace Kiota.Tests;

public class RpcDeserializationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsObjectArgumentsWithoutActivatingPayloadTypesAsync(bool positional)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        using var client = clientStream;
        using var server = serverStream;
        using var rpc = KiotaRpcCommandHandler.CreateRpcConnection(server);
        Canary.Instances.Clear();
        var unexpected = $$"""{"$type":"{{typeof(Canary).AssemblyQualifiedName}}","value":"inert"}""";
        var parameters = positional
            ? $$"""[{{unexpected}},[],[],false,false]"""
            : $$"""{"descriptionPath":{{unexpected}},"includeFilters":[],"excludeFilters":[],"clearCache":false,"includeKiotaValidationRules":false}""";
        var payload = $$"""{"jsonrpc":"2.0","id":1,"method":"ShowAsync","params":{{parameters}}}""";

        await SendAsync(client, payload, timeout.Token);
        using var error = await ReadResponseAsync(client, timeout.Token);

        Assert.Equal(1, error.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(-32602, error.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Empty(Canary.Instances);

        await SendAsync(client, """{"jsonrpc":"2.0","id":2,"method":"GetVersion","params":[]}""", timeout.Token);
        using var result = await ReadResponseAsync(client, timeout.Token);
        Assert.Equal(2, result.RootElement.GetProperty("id").GetInt32());
        Assert.False(string.IsNullOrEmpty(result.RootElement.GetProperty("result").GetString()));
        Assert.Empty(Canary.Instances);
    }

    private static async Task SendAsync(Stream stream, string payload, CancellationToken cancellationToken)
    {
        var content = Encoding.UTF8.GetBytes(payload);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {content.Length}\r\n\r\n");
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(content, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static async Task<JsonDocument> ReadResponseAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var header = new MemoryStream();
        var next = new byte[1];
        do
        {
            await stream.ReadExactlyAsync(next, cancellationToken);
            header.WriteByte(next[0]);
        } while (!header.GetBuffer().AsSpan(0, (int)header.Length).EndsWith("\r\n\r\n"u8));

        var text = Encoding.ASCII.GetString(header.GetBuffer(), 0, (int)header.Length);
        Assert.StartsWith("Content-Length: ", text);
        var length = int.Parse(text["Content-Length: ".Length..text.IndexOf("\r\n", StringComparison.Ordinal)], CultureInfo.InvariantCulture);
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken);
        return JsonDocument.Parse(body);
    }

    public sealed class Canary
    {
        internal static readonly ConcurrentQueue<Canary> Instances = new();

        public Canary()
        {
            Instances.Enqueue(this);
        }

        public string Value
        {
            get; set;
        }
    }
}
