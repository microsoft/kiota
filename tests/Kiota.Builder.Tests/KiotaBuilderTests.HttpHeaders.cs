using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Kiota.Builder.CodeDOM;
using Kiota.Builder.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kiota.Builder.Tests;

public sealed partial class KiotaBuilderTests
{
    [Theory]
    [InlineData(GenerationLanguage.HTTP, "X-Region", "X-Region,X-Request-Id")]
    [InlineData(GenerationLanguage.CSharp, "", "")]
    public async Task AddsRequiredHeaderParametersForHttpOnlyAsync(GenerationLanguage language, string expectedGetHeaders, string expectedPostHeaders)
    {
        var tempFilePath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        await using var fs = await GetDocumentStreamAsync("""
openapi: 3.0.3
info:
  title: Widgets
  version: '1.0'
servers:
  - url: https://example.org
paths:
  /widgets:
    parameters:
      - name: X-Region
        in: header
        required: true
        schema: { type: string }
      - name: X-Overridden
        in: header
        required: true
        schema: { type: string }
    get:
      parameters:
        - name: x-overridden
          in: header
          schema: { type: string }
      responses:
        '204': { description: Found }
    post:
      parameters:
        - name: x-overridden
          in: header
          schema: { type: string }
        - name: X-Request-Id
          in: header
          required: true
          schema: { type: string }
        - name: X-Optional
          in: header
          schema: { type: string }
        - name: Authorization
          in: header
          required: true
          schema: { type: string }
        - name: "#Trace"
          in: header
          required: true
          schema: { type: string }
        - name: "###"
          in: header
          required: true
          schema: { type: string }
        - name: "X-Bad\r\nHeader"
          in: header
          required: true
          schema: { type: string }
      responses:
        '204': { description: Created }
""");
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "TestClient", OpenAPIFilePath = tempFilePath, Language = language }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var requestBuilder = codeModel.FindChildByName<CodeClass>("widgetsRequestBuilder");
        Assert.NotNull(requestBuilder);

        string HeadersFor(string methodName) => string.Join(",", requestBuilder.Methods
            .Single(x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.Name.Equals(methodName, StringComparison.OrdinalIgnoreCase))
            .Parameters
            .Where(static x => x.IsOfKind(CodeParameterKind.Headers))
            .Select(static x => x.SerializationName)
            .Order(StringComparer.Ordinal));

        Assert.Equal(expectedGetHeaders, HeadersFor("get"));
        Assert.Equal(expectedPostHeaders, HeadersFor("post"));
    }
}
