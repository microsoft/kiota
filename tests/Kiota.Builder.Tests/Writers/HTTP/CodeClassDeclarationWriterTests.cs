using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Kiota.Builder.CodeDOM;
using Kiota.Builder.Configuration;
using Kiota.Builder.Refiners;
using Kiota.Builder.Writers;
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

    [Theory]
    [InlineData(0, CodeClassKind.Model)]
    [InlineData(1, CodeClassKind.Model)]
    [InlineData(1, CodeClassKind.RequestBuilder)] // The builder for /widgets/ has no indexer.
    public async Task WritesItemPathParameterRegardlessOfParentClassOrder(int builderIndex, CodeClassKind siblingKind)
    {
        var widgets = root.AddNamespace("Widgets");
        var item = AddGetBuilder(widgets.EnsureItemNamespace(), "WidgetItemRequestBuilder", "/widgets/{widgetId}");

        // Choose the builder by enumeration order because namespace members have no guaranteed insertion order.
        widgets.AddClass(
            new CodeClass { Name = "WidgetList", Kind = siblingKind },
            new CodeClass { Name = "WidgetCollection", Kind = siblingKind });
        var builder = widgets.Classes.ElementAt(builderIndex);
        builder.Kind = CodeClassKind.RequestBuilder;
        AddIndexer(builder, item, "widgetId");

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);
        writer.Write(item.StartBlock);

        var result = tw.ToString();
        Assert.Contains("@widgetId =", result);
        Assert.Contains("GET {{hostAddress}}/widgets/{{widgetId}} HTTP/1.1", result);
    }

    [Fact]
    public async Task DoesNotCopyItemParametersToResponseModels()
    {
        var widgets = root.AddNamespace("Widgets");
        var collection = AddGetBuilder(widgets, "WidgetsRequestBuilder", "/widgets");
        var itemNamespace = widgets.EnsureItemNamespace();
        var item = AddGetBuilder(itemNamespace, "WidgetItemRequestBuilder", "/widgets/{serialize}");
        AddIndexer(collection, item, "serialize");
        var response = new CodeClass { Name = "WidgetResponse", Kind = CodeClassKind.Model };
        response.AddMethod(new CodeMethod { Name = "Serialize", Kind = CodeMethodKind.Serializer, ReturnType = new CodeType { Name = "void" } });
        itemNamespace.AddClass(response);

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);
        writer.Write(item.StartBlock);

        Assert.Null(response.GetPropertyOfKind(CodePropertyKind.PathParameters));
        Assert.Contains("GET {{hostAddress}}/widgets/{{serialize}} HTTP/1.1", tw.ToString());
    }

    [Fact]
    public async Task StaticSiblingInheritsOnlyAncestorItemParameters()
    {
        var widgets = AddGetBuilder(root.AddNamespace("Widgets"), "WidgetsRequestBuilder", "/widgets");
        var widget = AddGetBuilder(root.AddNamespace("Widgets.item"), "WidgetItemRequestBuilder", "/widgets/{widgetId}");
        AddIndexer(widgets, widget, "widgetId");
        var parts = AddGetBuilder(root.AddNamespace("Widgets.item.Parts"), "PartsRequestBuilder", "/widgets/{widgetId}/parts");
        var part = AddGetBuilder(root.AddNamespace("Widgets.item.Parts.item"), "PartItemRequestBuilder", "/widgets/{widgetId}/parts/{partId}");
        AddIndexer(parts, part, "partId");
        var status = AddGetBuilder(root.AddNamespace("Widgets.item.Parts.Status"), "StatusRequestBuilder", "/widgets/{widgetId}/parts/status");

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);
        writer.Write(status.StartBlock);

        var result = tw.ToString();
        Assert.Contains("@widgetId =", result);
        Assert.DoesNotContain("@partId =", result);
        Assert.Contains("GET {{hostAddress}}/widgets/{{widgetId}}/parts/status HTTP/1.1", result);
    }

    [Fact]
    public async Task MatchesEachIndexerToThePathWhenBuildersShareANamespace()
    {
        var widgets = root.AddNamespace("Widgets");
        var items = widgets.EnsureItemNamespace();
        var collection = AddGetBuilder(widgets, "WidgetsRequestBuilder", "/widgets");
        var aliases = AddGetBuilder(widgets, "AliasesRequestBuilder", "/widgets/-");
        var widget = AddGetBuilder(items, "WidgetItemRequestBuilder", "/widgets/{widgetId}");
        var alias = AddGetBuilder(items, "AliasItemRequestBuilder", "/widgets/-/{aliasId}");
        var literal = AddGetBuilder(items, "LiteralRequestBuilder", "/widgets/_item?widgetId={widgetId}");
        AddIndexer(collection, widget, "widgetId");
        AddIndexer(aliases, alias, "aliasId");

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("widgetId", Assert.Single(widget.Properties, p => p.IsOfKind(CodePropertyKind.PathParameters)).WireName);
        Assert.Equal("aliasId", Assert.Single(alias.Properties, p => p.IsOfKind(CodePropertyKind.PathParameters)).WireName);
        Assert.Null(literal.GetPropertyOfKind(CodePropertyKind.PathParameters));
        writer.Write(widget.StartBlock);
        writer.Write(alias.StartBlock);
        var result = tw.ToString();
        Assert.Contains("GET {{hostAddress}}/widgets/{{widgetId}} HTTP/1.1", result);
        Assert.Contains("GET {{hostAddress}}/widgets/-/{{aliasId}} HTTP/1.1", result);
    }

    [Theory]
    [InlineData("get", "/widgets/{get}", "getPath")]
    [InlineData("baseurl", "/widgets/{+baseurl}", "baseurlPath")]
    [InlineData("baseUrl", "/widgets/{+baseUrl}", "baseUrlPath")]
    [InlineData("hostAddress", "/widgets/{hostAddress}", "hostAddressPath")]
    [InlineData("bearerAuth", "/widgets/{bearerAuth}", "bearerAuthPath")]
    [InlineData("apiKeyAuth", "/widgets/{apiKeyAuth}", "apiKeyAuthPath")]
    public async Task PreservesTheTemplateKeyWhenAPathVariableNeedsRenaming(string key, string path, string variable)
    {
        var widgets = root.AddNamespace("Widgets");
        var collection = AddGetBuilder(widgets, "WidgetsRequestBuilder", "/widgets");
        var item = AddGetBuilder(widgets.EnsureItemNamespace(), "WidgetItemRequestBuilder", path);
        item.AddProperty(new CodeProperty
        {
            Name = "BaseUrl",
            DefaultValue = "https://example.org",
            Type = new CodeType { Name = "string", IsExternal = true }
        });
        AddIndexer(collection, item, key);

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);
        writer.Write(item.StartBlock);

        Assert.Equal(key, Assert.Single(item.Properties, p => p.IsOfKind(CodePropertyKind.PathParameters)).WireName);
        var result = tw.ToString();
        Assert.Contains($"@{variable} =", result);
        Assert.Contains($"GET {{{{hostAddress}}}}/widgets/{{{{{variable}}}}} HTTP/1.1", result);
    }

    [Theory]
    [InlineData("?id={id}")]
    [InlineData("{?id*}")]
    public async Task BindsTheSameKeyIndependentlyInThePathAndQuery(string query)
    {
        var widgets = root.AddNamespace("Widgets");
        var collection = AddGetBuilder(widgets, "WidgetsRequestBuilder", "/widgets");
        var item = AddGetBuilder(widgets.EnsureItemNamespace(), "WidgetItemRequestBuilder", "/widgets/{id}" + query);
        AddIndexer(collection, item, "id");
        AddQueryParameter(item, "id");

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);
        writer.Write(item.StartBlock);

        var result = tw.ToString();
        Assert.Contains("@idPath =", result);
        Assert.Contains("@id =", result);
        Assert.Contains("GET {{hostAddress}}/widgets/{{idPath}}?id={{id}} HTTP/1.1", result);
    }

    [Fact]
    public async Task KeepsTheHostPlaceholderWhenTheServerPathRequiresEscaping()
    {
        var widgets = AddGetBuilder(root.AddNamespace("Widgets"), "WidgetsRequestBuilder", "/widgets");
        widgets.AddProperty(new CodeProperty
        {
            Name = "BaseUrl",
            DefaultValue = "https://example.org/café",
            Type = new CodeType { Name = "string", IsExternal = true }
        });

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);
        writer.Write(widgets.StartBlock);

        Assert.Contains("GET {{hostAddress}}/widgets HTTP/1.1", tw.ToString());
        Assert.DoesNotContain("example.org", tw.ToString());
    }

    [Fact]
    public async Task UsesOneSafeLocalNameForTheDeclarationAndRequest()
    {
        var widgets = root.AddNamespace("Widgets");
        var collection = AddGetBuilder(widgets, "WidgetsRequestBuilder", "/widgets");
        var item = AddGetBuilder(widgets.EnsureItemNamespace(), "WidgetItemRequestBuilder", "/widgets/{%7B%7D}");
        AddIndexer(collection, item, "{\r\n\t}", "%7B%7D");

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);
        writer.Write(item.StartBlock);

        Assert.Equal("%7B%7D", item.GetPropertyOfKind(CodePropertyKind.PathParameters).WireName);
        var result = tw.ToString();
        Assert.Contains("@pathValue =", result);
        Assert.Contains("GET {{hostAddress}}/widgets/{{pathValue}} HTTP/1.1", result);
        Assert.DoesNotContain("{\r\n\t}", result);
    }

    [Theory]
    [InlineData("Http", "bearerAuth")]
    [InlineData("ApiKey", "apiKeyAuth")]
    public async Task KeepsAuthorizationSeparateFromPathAndQueryVariables(string scheme, string variable)
    {
        var widgets = root.AddNamespace("Widgets");
        var collection = AddGetBuilder(widgets, "WidgetsRequestBuilder", "/widgets");
        var item = AddGetBuilder(widgets.EnsureItemNamespace(), "WidgetItemRequestBuilder", $"/widgets/{{{variable}}}{{?{variable}}}");
        AddIndexer(collection, item, variable);
        AddQueryParameter(item, variable);
        item.AddProperty(new CodeProperty
        {
            Name = "headers",
            Kind = CodePropertyKind.Headers,
            Type = new CodeType { Name = scheme, IsExternal = true }
        });

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);
        writer.Write(item.StartBlock);

        var result = tw.ToString();
        var auth = "{{" + variable + "}}";
        Assert.Contains("Authorization: " + auth, result);
        Assert.DoesNotContain($"@{variable} =", result);
        Assert.Contains($"@{variable}Path =", result);
        Assert.Contains($"@{variable}Query =", result);
        var request = Assert.Single(result.Split(Environment.NewLine), line => line.StartsWith("GET ", StringComparison.Ordinal));
        Assert.DoesNotContain(auth, request);
        Assert.Equal($"GET {{{{hostAddress}}}}/widgets/{{{{{variable}Path}}}}?{variable}={{{{{variable}Query}}}} HTTP/1.1", request);
    }

    [Theory]
    [InlineData("a\"'\\$\r\n\t b", "a%22'%5C$%0D%0A%09%20b")]
    [InlineData("a%22%27%5C%24%0D%0A%09%20b", "a%22%27%5C%24%0D%0A%09%20b")]
    [InlineData("a%7B%7BidPath%7D%7Db", "a%7B%7BidPath%7D%7Db")]
    public async Task KeepsExpandedRequestOnOneLineWithEscapedUrlComponents(string value, string escaped)
    {
        var widgets = root.AddNamespace("Widgets");
        var collection = AddGetBuilder(widgets, "WidgetsRequestBuilder", "/widgets");
        var item = AddGetBuilder(widgets.EnsureItemNamespace(), "WidgetItemRequestBuilder",
            $"/widgets/{value}/{{id}}?hint={value}&id={{id}}");
        AddIndexer(collection, item, "id");
        AddQueryParameter(item, "id");

        await ILanguageRefiner.RefineAsync(new GenerationConfiguration { Language = GenerationLanguage.HTTP }, root, cancellationToken: TestContext.Current.CancellationToken);
        writer.Write(item.StartBlock);

        var request = Assert.Single(tw.ToString().Split(Environment.NewLine), line => line.StartsWith("GET ", StringComparison.Ordinal));
        Assert.Equal($"GET {{{{hostAddress}}}}/widgets/{escaped}/{{{{idPath}}}}?hint={escaped}&id={{{{id}}}} HTTP/1.1", request);
    }

    private static void AddQueryParameter(CodeClass builder, string name)
    {
        var query = new CodeClass { Name = builder.Name + "GetQueryParameters", Kind = CodeClassKind.QueryParameters };
        query.AddProperty(new CodeProperty
        {
            Name = name,
            Kind = CodePropertyKind.QueryParameter,
            Type = new CodeType { Name = "string", IsExternal = true }
        });
        builder.AddInnerClass(query);
    }

    private static CodeClass AddGetBuilder(CodeNamespace ns, string name, string path)
    {
        var builder = new CodeClass { Name = name, Kind = CodeClassKind.RequestBuilder };
        ns.AddClass(builder);
        builder.AddProperty(new CodeProperty
        {
            Name = "urlTemplate",
            Kind = CodePropertyKind.UrlTemplate,
            DefaultValue = $"\"{{+baseurl}}{path}\"",
            Type = new CodeType { Name = "string", IsExternal = true }
        });
        builder.AddMethod(new CodeMethod
        {
            Name = "get",
            Kind = CodeMethodKind.RequestExecutor,
            ReturnType = new CodeType { Name = "void" }
        });
        return builder;
    }

    private static void AddIndexer(CodeClass builder, CodeClass item, string parameterName, string wireName = null)
    {
        builder.AddIndexer(new CodeIndexer
        {
            Name = "item",
            IndexParameter = new CodeParameter
            {
                Name = parameterName,
                SerializationName = wireName ?? parameterName,
                Type = new CodeType { Name = "string", IsExternal = true }
            },
            ReturnType = new CodeType { TypeDefinition = item }
        });
    }
}
