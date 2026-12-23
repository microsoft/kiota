using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Kiota.Builder.CodeDOM;
using Kiota.Builder.Configuration;
using Kiota.Builder.Refiners;
using Kiota.Builder.Writers;
using Kiota.Builder.Writers.Http;
using Xunit;

namespace Kiota.Builder.Tests.Writers.Http;

public sealed class CodeClassDeclarationWriterTests : IDisposable
{
    private const string DefaultPath = "./";
    private const string DefaultName = "name";
    private readonly StringWriter tw;
    private readonly LanguageWriter writer;
    private readonly CodeNamespace root;

    public CodeClassDeclarationWriterTests()
    {
        writer = LanguageWriter.GetLanguageWriter(GenerationLanguage.HTTP, DefaultPath, DefaultName);
        tw = new StringWriter();
        writer.SetTextWriter(tw);
        root = CodeNamespace.InitRootNamespace();
    }
    public void Dispose()
    {
        tw?.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("\r", "%0D")]
    [InlineData("\n", "%0A")]
    [InlineData("\r\n", "%0D%0A")]
    [InlineData("\f", "%0C")]
    [InlineData("\u0085", "%C2%85")]
    [InlineData("\u2028", "%E2%80%A8")]
    [InlineData("\u2029", "%E2%80%A9")]
    public void EncodesLineEndingsInRequestUrls(string lineEnding, string encoded)
    {
        AssertRequestLine($"/alpha{lineEnding}beta", $"/alpha{encoded}beta");
        AssertRequestLine($"/posts?q=alpha{lineEnding}beta", $"/posts?q=alpha{encoded}beta");
        AssertRequestLine($"/posts?q=alpha{lineEnding}", $"/posts?q=alpha{encoded}");
        AssertRequestLine($"/alpha{lineEnding}", $"/alpha{encoded}");
    }

    [Fact]
    public void PreservesRequestUrlEncodingAndPlaceholders()
    {
        // Uri.ToString() renders %20 as a space before the request line is written.
        AssertRequestLine("/posts/{id}?q=a%2Fb%20c%0D%0A{&filter}", "/posts/{{id}}?q=a%2Fb c%0D%0A&filter={{filter}}");
    }

    [Fact]
    public void EncodesLiteralNextLineWithoutReencodingUrlEscapes()
    {
        Assert.Equal("alpha%C2%85beta%20%2F%0D%0A", CodeClassDeclarationWriter.EncodeUrlLineEndings("alpha\u0085beta%20%2F%0D%0A"));
    }

    private void AssertRequestLine(string template, string expected)
    {
        var builder = new CodeClass { Name = "Posts", Kind = CodeClassKind.RequestBuilder };
        builder.AddProperty(
            new CodeProperty { Name = "urlTemplate", Kind = CodePropertyKind.UrlTemplate, DefaultValue = $"\"{{+baseurl}}{template}\"", Type = new CodeType { Name = "string" } },
            new CodeProperty { Name = "baseUrl", Kind = CodePropertyKind.Custom, DefaultValue = "https://example.com", Type = new CodeType { Name = "string" } },
            new CodeProperty { Name = "id", Kind = CodePropertyKind.PathParameters, Type = new CodeType { Name = "string" } });
        var query = new CodeClass { Name = "PostsGetQueryParameters", Kind = CodeClassKind.QueryParameters };
        query.AddProperty(new CodeProperty { Name = "filter", Kind = CodePropertyKind.QueryParameter, Type = new CodeType { Name = "string" } });
        builder.AddInnerClass(query);
        builder.AddMethod(new CodeMethod { Name = "get", Kind = CodeMethodKind.RequestExecutor, ReturnType = new CodeType { Name = "void" } });

        tw.GetStringBuilder().Clear();
        writer.Write(builder.StartBlock);
        var line = Assert.Single(tw.ToString().ReplaceLineEndings("\n").Split('\n'), l => l.StartsWith("GET ", StringComparison.Ordinal));
        Assert.Equal("GET {{hostAddress}}" + expected + " HTTP/1.1", line);
    }

    [Fact]
    public async Task WritesRequestExecutorMethods()
    {
        var codeClass = new CodeClass
        {
            Name = "TestClass",
            Kind = CodeClassKind.RequestBuilder
        };
        var urlTemplateProperty = new CodeProperty
        {
            Name = "urlTemplate",
            Kind = CodePropertyKind.UrlTemplate,
            DefaultValue = "\"{+baseurl}/posts\"",
            Type = new CodeType
            {
                Name = "string",
                IsExternal = true
            },
            Documentation = new CodeDocumentation
            {
                DescriptionTemplate = "The URL template for the request."
            }
        };
        codeClass.AddProperty(urlTemplateProperty);

        // Add base url property
        var baseUrlProperty = new CodeProperty
        {
            Name = "BaseUrl",
            Kind = CodePropertyKind.Custom,
            Access = AccessModifier.Private,
            DefaultValue = "https://example.com",
            Type = new CodeType { Name = "string", IsExternal = true }
        };
        codeClass.AddProperty(baseUrlProperty);

        var method = new CodeMethod
        {
            Name = "get",
            Kind = CodeMethodKind.RequestExecutor,
            Documentation = new CodeDocumentation { DescriptionTemplate = "GET method" },
            ReturnType = new CodeType { Name = "void" }
        };
        codeClass.AddMethod(method);

        var postMethod = new CodeMethod
        {
            Name = "post",
            Kind = CodeMethodKind.RequestExecutor,
            Documentation = new CodeDocumentation { DescriptionTemplate = "Post method" },
            ReturnType = new CodeType { Name = "void" },
            RequestBodyContentType = "application/json"
        };


        var typeDefinition = new CodeClass
        {
            Name = "PostParameter",
        };

        var properties = new List<CodeProperty>
        {
            new() {
                Name = "body",
                Kind = CodePropertyKind.Custom,
                Type = new CodeType { Name = "string", IsExternal = true }
            },
            new() {
                Name = "id",
                Kind = CodePropertyKind.Custom,
                Type = new CodeType { Name = "int", IsExternal = true }
            },
            new() {
                Name = "title",
                Kind = CodePropertyKind.Custom,
                Type = new CodeType { Name = "string", IsExternal = true }
            },
            new() {
                Name = "userId",
                Kind = CodePropertyKind.Custom,
                Type = new CodeType { Name = "int", IsExternal = true }
            }
        };

        typeDefinition.AddProperty(properties.ToArray());

        // Define the parameter with the specified properties
        var postParameter = new CodeParameter
        {
            Name = "postParameter",
            Kind = CodeParameterKind.RequestBody,
            Type = new CodeType
            {
                Name = "PostParameter",
                TypeDefinition = typeDefinition
            }
        };

        // Add the parameter to the post method
        postMethod.AddParameter(postParameter);

        codeClass.AddMethod(postMethod);

        var patchMethod = new CodeMethod
        {
            Name = "patch",
            Kind = CodeMethodKind.RequestExecutor,
            Documentation = new CodeDocumentation { DescriptionTemplate = "Patch method" },
            ReturnType = new CodeType { Name = "void" }
        };
        codeClass.AddMethod(patchMethod);

        root.AddClass(codeClass);

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);

        writer.Write(codeClass.StartBlock);
        var result = tw.ToString();

        // Check HTTP operations 
        Assert.Contains("GET {{hostAddress}}/posts HTTP/1.1", result);
        Assert.Contains("PATCH {{hostAddress}}/posts HTTP/1.1", result);
        Assert.Contains("POST {{hostAddress}}/posts HTTP/1.1", result);

        // Check content type
        Assert.Contains("Content-Type: application/json", result);

        // check the request body
        Assert.Contains("\"body\": \"string\"", result);
        Assert.Contains("\"id\": 0", result);
        Assert.Contains("\"title\": \"string\"", result);
        Assert.Contains("\"userId\": 0", result);
    }

    [Fact]
    public async Task WritesRequestExecutorsWithoutCrashing()
    {
        var codeClass = new CodeClass
        {
            Name = "TestClass",
            Kind = CodeClassKind.RequestBuilder
        };
        var urlTemplateProperty = new CodeProperty
        {
            Name = "urlTemplate",
            Kind = CodePropertyKind.UrlTemplate,
            DefaultValue = "\"{+baseurl}/posts\"",
            Type = new CodeType
            {
                Name = "string",
                IsExternal = true
            },
            Documentation = new CodeDocumentation
            {
                DescriptionTemplate = "The URL template for the request."
            }
        };
        codeClass.AddProperty(urlTemplateProperty);

        // Add base url property
        var baseUrlProperty = new CodeProperty
        {
            Name = "BaseUrl",
            Kind = CodePropertyKind.Custom,
            Access = AccessModifier.Private,
            DefaultValue = "https://example.com",
            Type = new CodeType { Name = "string", IsExternal = true }
        };
        codeClass.AddProperty(baseUrlProperty);

        var method = new CodeMethod
        {
            Name = "get",
            Kind = CodeMethodKind.RequestExecutor,
            Documentation = new CodeDocumentation { DescriptionTemplate = "GET method" },
            ReturnType = new CodeType { Name = "void" }
        };

        var postMethod = new CodeMethod
        {
            Name = "post",
            Kind = CodeMethodKind.RequestExecutor,
            Documentation = new CodeDocumentation { DescriptionTemplate = "Post method" },
            ReturnType = new CodeType { Name = "void" },
            RequestBodyContentType = "application/json"
        };


        var typeDefinition = new CodeClass
        {
            Name = "PostParameter",
            Kind = CodeClassKind.QueryParameters
        };

        var properties = new List<CodeProperty>
        {
            new() {
                Name = "body",
                Kind = CodePropertyKind.QueryParameter,
                Type = new CodeType { Name = "string", IsExternal = true }
            }
        };

        typeDefinition.AddProperty([.. properties]);

        // Define the parameter with the specified properties
        var postParameter = new CodeParameter
        {
            Name = "postParameter",
            Kind = CodeParameterKind.QueryParameter,
            Type = new CodeType
            {
                Name = "PostParameter",
                TypeDefinition = typeDefinition
            }
        };

        // Add the parameter to the post and get methods
        method.AddParameter(postParameter);
        postMethod.AddParameter(postParameter);
        codeClass.AddMethod(postMethod);
        codeClass.AddMethod(method);


        root.AddClass(codeClass);

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);

        writer.Write(codeClass.StartBlock);
        var result = tw.ToString();

        // Check HTTP operations 
        Assert.Contains("GET {{hostAddress}}/posts HTTP/1.1", result);
    }
    [Fact]
    public async Task SanitizesMethodDocumentationComments()
    {
        var codeClass = new CodeClass
        {
            Name = "TestClass",
            Kind = CodeClassKind.RequestBuilder,
        };
        codeClass.AddProperty(new CodeProperty
        {
            Name = "urlTemplate",
            Kind = CodePropertyKind.UrlTemplate,
            DefaultValue = "\"{+baseurl}/posts\"",
            Type = new CodeType
            {
                Name = "string",
                IsExternal = true,
            },
        });
        codeClass.AddProperty(new CodeProperty
        {
            Name = "BaseUrl",
            Kind = CodePropertyKind.Custom,
            Access = AccessModifier.Private,
            DefaultValue = "https://example.com",
            Type = new CodeType { Name = "string", IsExternal = true },
        });
        codeClass.AddMethod(new CodeMethod
        {
            Name = "get",
            Kind = CodeMethodKind.RequestExecutor,
            Documentation = new CodeDocumentation { DescriptionTemplate = "GET method\r\ninjected" },
            ReturnType = new CodeType { Name = "void" },
        });
        root.AddClass(codeClass);

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);

        writer.Write(codeClass.StartBlock);
        var result = tw.ToString();

        Assert.Contains("# GET methodinjected", result);
        Assert.DoesNotContain($"{Environment.NewLine}injected", result);
    }

    [Fact]
    public void WritesHeaderParameterWithoutSharingAPathVariable()
    {
        var builder = new CodeClass { Name = "Posts", Kind = CodeClassKind.RequestBuilder };
        builder.AddProperty(
            new CodeProperty { Name = "urlTemplate", Kind = CodePropertyKind.UrlTemplate, DefaultValue = "\"{+baseurl}/posts/{id}\"", Type = new CodeType { Name = "string" } },
            new CodeProperty { Name = "id", Kind = CodePropertyKind.PathParameters, Type = new CodeType { Name = "string" } });
        var method = new CodeMethod { Name = "get", Kind = CodeMethodKind.RequestExecutor, ReturnType = new CodeType { Name = "void" } };
        method.AddParameter(new CodeParameter { Name = "header-Id", SerializationName = "Id", Kind = CodeParameterKind.Headers, Type = new CodeType { Name = "string" } });
        builder.AddMethod(method);

        writer.Write(builder.StartBlock);
        var result = tw.ToString();

        Assert.Contains("@idHeader = ", result, StringComparison.Ordinal);
        Assert.Contains("Id: {{idHeader}}", result, StringComparison.Ordinal);
    }

    [Fact]
    public void WritesADistinctNonEmptyVariableForEachHeader()
    {
        var builder = new CodeClass { Name = "Posts", Kind = CodeClassKind.RequestBuilder };
        builder.AddProperty(
            new CodeProperty { Name = "urlTemplate", Kind = CodePropertyKind.UrlTemplate, DefaultValue = "\"{+baseurl}/posts/{id}/{idHeader}\"", Type = new CodeType { Name = "string" } },
            new CodeProperty { Name = "id", Kind = CodePropertyKind.PathParameters, Type = new CodeType { Name = "string" } },
            new CodeProperty { Name = "idHeader", Kind = CodePropertyKind.PathParameters, Type = new CodeType { Name = "string" } });
        var method = new CodeMethod { Name = "get", Kind = CodeMethodKind.RequestExecutor, ReturnType = new CodeType { Name = "void" } };
        foreach (var header in new[] { "Id", "X-Id", "X.Id", "!", "---" })
            method.AddParameter(new CodeParameter { Name = $"header-{header}", SerializationName = header, Kind = CodeParameterKind.Headers, Type = new CodeType { Name = "string" } });
        builder.AddMethod(method);

        writer.Write(builder.StartBlock);
        var lines = tw.ToString().ReplaceLineEndings("\n").Split('\n');

        var variables = new List<string>();
        foreach (var header in new[] { "Id", "X-Id", "X.Id", "!", "---" })
        {
            var line = Assert.Single(lines, l => l.StartsWith($"{header}: ", StringComparison.Ordinal));
            var variable = line[(header.Length + 2)..].Trim('{', '}');
            Assert.NotEmpty(variable);
            Assert.Contains($"@{variable} = ", lines);
            variables.Add(variable);
        }

        Assert.Equal(variables.Count, variables.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain("id", variables);
        Assert.DoesNotContain("idHeader", variables);
    }

    [Theory]
    [InlineData("X-Test\r\nX-Injected")]
    [InlineData("X-Test\nX-Injected")]
    [InlineData("X-Test: injected")]
    [InlineData("X Test")]
    [InlineData("#Trace")]
    [InlineData("###")]
    [InlineData("")]
    public void SkipsHeaderNamesThatWouldCorruptTheRequest(string headerName)
    {
        var builder = new CodeClass { Name = "Posts", Kind = CodeClassKind.RequestBuilder };
        builder.AddProperty(new CodeProperty { Name = "urlTemplate", Kind = CodePropertyKind.UrlTemplate, DefaultValue = "\"{+baseurl}/posts\"", Type = new CodeType { Name = "string" } });
        var method = new CodeMethod { Name = "get", Kind = CodeMethodKind.RequestExecutor, ReturnType = new CodeType { Name = "void" } };
        method.AddParameter(new CodeParameter { Name = "header-hostile", SerializationName = headerName, Kind = CodeParameterKind.Headers, Type = new CodeType { Name = "string" } });
        method.AddParameter(new CodeParameter { Name = "header-X-Safe", SerializationName = "X-Safe", Kind = CodeParameterKind.Headers, Type = new CodeType { Name = "string" } });
        builder.AddMethod(method);

        writer.Write(builder.StartBlock);
        var lines = tw.ToString().ReplaceLineEndings("\n").Split('\n');

        Assert.Equal("@xSafe = ", Assert.Single(lines, static l => l.StartsWith('@')));
        var requestLine = Array.FindIndex(lines, static l => l.StartsWith("GET ", StringComparison.Ordinal));
        Assert.Equal("X-Safe: {{xSafe}}", lines[requestLine + 1]);
        Assert.Empty(lines[requestLine + 2]);
    }
}
