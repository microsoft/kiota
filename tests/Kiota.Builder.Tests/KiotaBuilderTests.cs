using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Kiota.Builder.CodeDOM;
using Kiota.Builder.Configuration;
using Kiota.Builder.Extensions;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.OpenApi;
using Microsoft.OpenApi.MicrosoftExtensions;

using Moq;

using Xunit;
using NetHttpMethod = System.Net.Http.HttpMethod;

namespace Kiota.Builder.Tests;

public sealed partial class KiotaBuilderTests : IDisposable
{
    private readonly List<string> _tempFiles = new();
    public void Dispose()
    {
        foreach (var file in _tempFiles)
            File.Delete(file);
        _httpClient.Dispose();
        GC.SuppressFinalize(this);
    }
    [Fact]
    public void RegistersModelLifecycleBeforePublishingClass()
    {
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration(), _httpClient);
        var models = CodeNamespace.InitRootNamespace().AddNamespace("ApiSdk.models");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var lifecycleField = typeof(KiotaBuilder).GetField("classLifecycles", flags);
        Assert.NotNull(lifecycleField);
        var lifecycles = Assert.IsType<ConcurrentDictionary<string, ModelClassBuildLifecycle>>(lifecycleField.GetValue(builder));
        var lifecycleVisibleWhenPublished = false;
        var comparer = new Mock<IEqualityComparer<string>>();
        comparer.Setup(x => x.Equals(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string left, string right) => StringComparer.OrdinalIgnoreCase.Equals(left, right));
        // Observe the namespace insertion boundary without relying on thread scheduling.
        comparer.Setup(x => x.GetHashCode(It.IsAny<string>()))
            .Returns((string name) =>
            {
                if (name.Equals("Parent", StringComparison.OrdinalIgnoreCase))
                    lifecycleVisibleWhenPublished = lifecycles.ContainsKey($"{models.Name}.Parent");
                return StringComparer.OrdinalIgnoreCase.GetHashCode(name);
            });
        var childrenProperty = typeof(CodeBlock<BlockDeclaration, BlockEnd>).GetProperty("InnerChildElements", flags);
        Assert.NotNull(childrenProperty);
        childrenProperty.SetValue(models, new ConcurrentDictionary<string, CodeElement>(comparer.Object));
        var addModelClass = typeof(KiotaBuilder).GetMethod("AddModelClass", flags);
        Assert.NotNull(addModelClass);

        var model = Assert.IsType<CodeClass>(addModelClass.Invoke(builder,
            [OpenApiUrlTreeNode.Create(), new OpenApiSchema { Type = JsonSchemaType.Object }, "Parent", models, null, null]));

        Assert.True(lifecycleVisibleWhenPublished);
        Assert.Same(model, models.FindChildByName<CodeClass>("Parent", false));
    }
    [Fact]
    public async Task CreateOpenApiDocumentWithResultAsync_ReturnsDiagnostics()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.4
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /samplepath:
    get:
      description: response description
      responses:
        '200':
          content:
            application/json:
              schema:
                type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var readResult = await builder.CreateOpenApiDocumentWithResultAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(readResult);
        var document = readResult?.Document;
        var diagnostics = readResult?.Diagnostic;
        Assert.NotNull(document);
        Assert.NotNull(diagnostics);
        Assert.Equal(OpenApiSpecVersion.OpenApi3_0, diagnostics.SpecificationVersion);
    }
    [Fact]
    public async Task SupportsExternalReferences()
    {
        var tempFilePathReferee = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePathReferee,
    """
openapi: 3.1.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /placeholder:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                type: string
components:
  schemas:
    MySchema:
      type: object
      properties:
        id:
          type: string
""", cancellationToken: TestContext.Current.CancellationToken);
        var tempFilePathReferrer = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePathReferrer,
    $$$"""
openapi: 3.1.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /placeholder:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '{{{tempFilePathReferee}}}#/components/schemas/MySchema'
components:
  schemas:
    MySchema:
      type: object
      properties:
        id:
          type: string
""", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePathReferrer, Serializers = ["none"], Deserializers = ["none"], AllowedExternalOrigins = [tempFilePathReferee] }, _httpClient);
        await using var fs = new FileStream(tempFilePathReferrer, FileMode.Open);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        builder.SetApiRootUrl();
        var codeModel = builder.CreateSourceModel(node);
        var rootNS = codeModel.FindNamespaceByName("ApiSdk");
        Assert.NotNull(rootNS);
        var modelClass = rootNS.FindChildByName<CodeClass>("MySchema", true);
        Assert.NotNull(modelClass);
        Assert.Single(modelClass.Properties, static x => x.Name.Equals("id", StringComparison.OrdinalIgnoreCase));
    }
    [InlineData("https://graph.microsoft.com/description.yaml", "/v1.0", "https://graph.microsoft.com/v1.0")]
    [InlineData("/home/vsts/a/s/1", "/v1.0", "/v1.0")]
    [InlineData("https://graph.microsoft.com/docs/description.yaml", "../v1.0", "https://graph.microsoft.com/v1.0")]
    [InlineData("https://graph.microsoft.com/description.yaml", "https://graph.microsoft.com/v1.0", "https://graph.microsoft.com/v1.0")]
    [Theory]
    public async Task SupportsRelativeServerUrlAsync(string descriptionUrl, string serverRelativeUrl, string expected)
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @$"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: {serverRelativeUrl}
paths:
  /enumeration:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                type: string", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = descriptionUrl }, _httpClient);
        await using var fs = new FileStream(tempFilePath, FileMode.Open);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        builder.SetApiRootUrl();
        var codeModel = builder.CreateSourceModel(node);
        var rootNS = codeModel.FindNamespaceByName("ApiSdk");
        Assert.NotNull(rootNS);
        var clientBuilder = rootNS.FindChildByName<CodeClass>("Graph", false);
        Assert.NotNull(clientBuilder);
        var constructor = clientBuilder.Methods.FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.ClientConstructor));
        Assert.NotNull(constructor);
        Assert.Equal(expected, constructor.BaseUrl);
    }
    [Fact]
    public async Task HonoursNoneKeyForSerializationAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @$"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /enumeration:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                type: string", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = "https://graph.microsoft.com/description.yaml", Serializers = ["none"], Deserializers = ["none"] }, _httpClient);
        await using var fs = new FileStream(tempFilePath, FileMode.Open);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        builder.SetApiRootUrl();
        var codeModel = builder.CreateSourceModel(node);
        var rootNS = codeModel.FindNamespaceByName("ApiSdk");
        Assert.NotNull(rootNS);
        var clientBuilder = rootNS.FindChildByName<CodeClass>("Graph", false);
        Assert.NotNull(clientBuilder);
        var constructor = clientBuilder.Methods.FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.ClientConstructor));
        Assert.NotNull(constructor);
        Assert.Empty(constructor.SerializerModules);
        Assert.Empty(constructor.DeserializerModules);
    }
    [Fact]
    public async Task DeduplicatesHostNamesAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @$"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: http://api.funtranslations.com
  - url: https://api.funtranslations.com
paths:
  /enumeration:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                type: string", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = "https://api.apis.guru/v2/specs/funtranslations.com/starwars/2.3/swagger.json" }, _httpClient);
        await using var fs = new FileStream(tempFilePath, FileMode.Open);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        builder.SetApiRootUrl();
        var codeModel = builder.CreateSourceModel(node);
        var rootNS = codeModel.FindNamespaceByName("ApiSdk");
        Assert.NotNull(rootNS);
        var clientBuilder = rootNS.FindChildByName<CodeClass>("Graph", false);
        Assert.NotNull(clientBuilder);
        var constructor = clientBuilder.Methods.FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.ClientConstructor));
        Assert.NotNull(constructor);
        Assert.Equal("https://api.funtranslations.com", constructor.BaseUrl);
    }
    [Fact]
    public async Task DeduplicatesHostNamesWithOpenAPI2Async()
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @$"swagger: 2.0
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
schemes:
  - https
  - http
host: api.funtranslations.com
basePath: /
paths:
  /enumeration:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                type: string", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = "https://api.apis.guru/v2/specs/funtranslations.com/starwars/2.3/swagger.json" }, _httpClient);
        await using var fs = new FileStream(tempFilePath, FileMode.Open);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        builder.SetApiRootUrl();
        var codeModel = builder.CreateSourceModel(node);
        var rootNS = codeModel.FindNamespaceByName("ApiSdk");
        Assert.NotNull(rootNS);
        var clientBuilder = rootNS.FindChildByName<CodeClass>("Graph", false);
        Assert.NotNull(clientBuilder);
        var constructor = clientBuilder.Methods.FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.ClientConstructor));
        Assert.NotNull(constructor);
        Assert.Equal("https://api.funtranslations.com", constructor.BaseUrl);
    }
    [Fact]
    public async Task HandlesSpecialCharactersInPathSegmentAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @$"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://api.funtranslations.com
paths:
  /my-api:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/Specialized-Complex.StorageAccount'
components:
  schemas:
    Specialized-Complex.StorageAccount:
      type: object
      properties:
        name:
          type: string", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = "https://api.apis.guru/v2/specs/funtranslations.com/starwars/2.3/swagger.json" }, _httpClient);
        await using var fs = new FileStream(tempFilePath, FileMode.Open);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        builder.SetApiRootUrl();
        var codeModel = builder.CreateSourceModel(node);
        var rootNS = codeModel.FindNamespaceByName("ApiSdk");
        Assert.NotNull(rootNS);
        Assert.Null(codeModel.FindNamespaceByName("ApiSdk.my-api"));
        Assert.NotNull(codeModel.FindNamespaceByName("ApiSdk.MyApi"));
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models");
        Assert.NotNull(modelsNS);
        var specializedNS = modelsNS.FindNamespaceByName("ApiSdk.models.SpecializedComplex");
        Assert.NotNull(specializedNS);
        Assert.Null(modelsNS.FindNamespaceByName("ApiSdk.models.Specialized-Complex"));
        Assert.NotNull(specializedNS.FindChildByName<CodeClass>("StorageAccount", false));
    }
    [Fact]
    public async Task HandlesPathWithRepeatedSegment()
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @$"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://api.funtranslations.com
paths:
  /media/response/response/{{id}}:
    get:
      parameters:
        - name: id
          in: path
          required: true
          schema:
            type: string
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/MediaResponseModel'
components:
  schemas:
    MediaResponseModel:
      type: object
      properties:
        name:
          type: string
        id:
          type: string
          format: uuid
        mediaType:
          type: string
        url:
          type: string", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration
        {
            ClientClassName = "Graph",
            OpenAPIFilePath = "https://api.apis.guru/v2/specs/funtranslations.com/starwars/2.3/swagger.json"
        }, _httpClient);
        await using var fs = new FileStream(tempFilePath, FileMode.Open);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        builder.SetApiRootUrl();
        var codeModel = builder.CreateSourceModel(node);
        var rootNS = codeModel.FindNamespaceByName("ApiSdk");
        Assert.NotNull(rootNS);
        var responseBuilderNs = codeModel.FindNamespaceByName("ApiSdk.media.response");
        Assert.NotNull(responseBuilderNs);
        var responseRequestBuilder = responseBuilderNs.FindChildByName<CodeClass>("ResponseRequestBuilder", false);
        Assert.NotNull(responseRequestBuilder);
        var navigationProperty = responseRequestBuilder.Properties.FirstOrDefault(prop =>
            prop.IsOfKind(CodePropertyKind.RequestBuilder) &&
            prop.Name.Equals("Response", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(navigationProperty);
        var navigationPropertyType = navigationProperty.Type as CodeType;
        Assert.NotNull(navigationPropertyType);
        Assert.NotEqual(responseRequestBuilder, navigationPropertyType.TypeDefinition);// the request builder should not be the same as the class it is in.
        var nestedResponseBuilderNs = codeModel.FindNamespaceByName("ApiSdk.media.response.response");
        var nestedResponseRequestBuilder = nestedResponseBuilderNs.FindChildByName<CodeClass>("ResponseRequestBuilder", false);
        Assert.Equal(nestedResponseRequestBuilder, navigationPropertyType.TypeDefinition);// the request builder should not be the same as the class it is in.
    }
    [Fact]
    public async Task HandlesPathWithItemInNameSegment()
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @$"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://api.funtranslations.com
paths:
  /media/item/{{id}}:
    get:
      parameters:
        - name: id
          in: path
          required: true
          schema:
            type: string
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/MediaResponseModel'
  /media/item/{{id}}/nestedItem:
    get:
      parameters:
        - name: id
          in: path
          required: true
          schema:
            type: string
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/MediaResponseModel'
components:
  schemas:
    MediaResponseModel:
      type: object
      properties:
        name:
          type: string
        id:
          type: string
          format: uuid
        mediaType:
          type: string
        url:
          type: string", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration
        {
            ClientClassName = "Graph",
            OpenAPIFilePath = "https://api.apis.guru/v2/specs/funtranslations.com/starwars/2.3/swagger.json"
        }, _httpClient);
        await using var fs = new FileStream(tempFilePath, FileMode.Open);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        builder.SetApiRootUrl();
        var codeModel = builder.CreateSourceModel(node);
        var rootNS = codeModel.FindNamespaceByName("ApiSdk");
        Assert.NotNull(rootNS);
        var mediaBuilderNs = codeModel.FindNamespaceByName("ApiSdk.media");
        Assert.NotNull(mediaBuilderNs);
        var mediaRequestBuilder = mediaBuilderNs.FindChildByName<CodeClass>("MediaRequestBuilder", false);
        Assert.NotNull(mediaRequestBuilder);
        var navigationProperty = mediaRequestBuilder.Properties.FirstOrDefault(prop =>
            prop.IsOfKind(CodePropertyKind.RequestBuilder) &&
            prop.Name.Equals("Item", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(navigationProperty);
        Assert.Equal("Item_EscapedRequestBuilder", navigationProperty.Type.Name);
        var itemBuilderNs = mediaBuilderNs.FindNamespaceByName("ApiSdk.media.item_escaped");
        Assert.NotNull(itemBuilderNs);
        var itemRequestBuilder = itemBuilderNs.FindChildByName<CodeClass>("Item_escapedRequestBuilder", false);
        Assert.NotNull(itemRequestBuilder.Indexer);
        Assert.Equal("ItemItemRequestBuilder", itemRequestBuilder.Indexer.ReturnType.Name);
        var nestedItemBuilderNs = itemBuilderNs.FindNamespaceByName("ApiSdk.media.item_escaped.item");
        Assert.NotNull(nestedItemBuilderNs);
        var nestedItemRequestBuilder = nestedItemBuilderNs.FindChildByName<CodeClass>("ItemItemRequestBuilder", false);
        Assert.NotNull(nestedItemRequestBuilder);
        Assert.NotNull(nestedItemRequestBuilder.Methods.FirstOrDefault(m =>
            m.HttpMethod == Builder.CodeDOM.HttpMethod.Get &&
            m.IsAsync &&
            m.Name.Equals("Get", StringComparison.OrdinalIgnoreCase)));
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models");
        Assert.NotNull(modelsNS);
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("MediaResponseModel", false));
        var nestedNestedItemProperty =
            nestedItemRequestBuilder.FindChildByName<CodeProperty>("NestedItem", false);
        Assert.NotNull(nestedNestedItemProperty);
        Assert.Equal("NestedItemRequestBuilder", nestedNestedItemProperty.Type.Name, StringComparer.OrdinalIgnoreCase);
    }
    private readonly HttpClient _httpClient = new();
    [Fact]
    public async Task ParsesEnumDescriptionsAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /enumeration:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/StorageAccount'
components:
  schemas:
    StorageAccount:
      type: object
      properties:
        accountType:
          $ref: '#/components/schemas/StorageAccountType'
    StorageAccountType:
      type: string
      enum:
        - '+1'
        - -1
        - Standard_LRS
        - Standard_ZRS
        - Standard_GRS
        - Standard_RAGRS
        - Premium_LRS
        - Premium_LRS
      x-ms-enum:
        name: AccountType
        modelAsString: false
        values:
          - value: '+1'
          - value: -1
          - value: Standard_LRS
            description: Locally redundant storage.
            name: StandardLocalRedundancy
          - value: Standard_ZRS
            description: Zone-redundant storage.
          - value: Standard_GRS
            name: StandardGeoRedundancy
          - value: Standard_RAGRS
          - value: Premium_LRS");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models");
        Assert.NotNull(modelsNS);
        var enumDef = modelsNS.FindChildByName<CodeEnum>("StorageAccountType", false);
        Assert.NotNull(enumDef);
        Assert.False(enumDef.Flags);
        var firstOption = enumDef.Options.First();
        Assert.Equal("+1", firstOption.SerializationName);
        Assert.Equal("plus_1", firstOption.Name);
        Assert.Empty(firstOption.Documentation.DescriptionTemplate);
        var secondOption = enumDef.Options.ElementAt(1);
        Assert.Equal("-1", secondOption.SerializationName);
        Assert.Equal("minus_1", secondOption.Name);
        Assert.Empty(secondOption.Documentation.DescriptionTemplate);
        var thirdOption = enumDef.Options.ElementAt(2);
        Assert.Equal("Standard_LRS", thirdOption.SerializationName);
        Assert.Equal("StandardLocalRedundancy", thirdOption.Name);
        Assert.NotEmpty(thirdOption.Documentation.DescriptionTemplate);
        Assert.Single(enumDef.Options, static x => x.Name.Equals("Premium_LRS", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ParsesEnumFlagsInformationAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /enumeration:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/StorageAccount'
components:
  schemas:
    StorageAccount:
      type: object
      properties:
        accountType:
          $ref: '#/components/schemas/StorageAccountType'
    StorageAccountType:
      type: string
      enum:
        - Standard_LRS
        - Standard_ZRS
        - Standard_GRS
        - Standard_RAGRS
        - Premium_LRS
        - Premium_LRS
      x-ms-enum-flags:
        isFlags: true
        style: simple");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models");
        Assert.NotNull(modelsNS);
        var enumDef = modelsNS.FindChildByName<CodeEnum>("StorageAccountType", false);
        Assert.NotNull(enumDef);
        Assert.True(enumDef.Flags);
    }
    [Fact]
    public async Task DoesntConflictOnModelsNamespaceAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /models:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.directoryObject'
  /models/inner:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.directoryObject'
components:
  schemas:
    microsoft.graph.directoryObject:
      title: directoryObject
      type: object
      properties:
        deletedDateTime:
          type: string
          pattern: '^[0-9]{4,}-(0[1-9]|1[012])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,12})?(Z|[+-][0-9][0-9]:[0-9][0-9])$'
          format: date-time
          nullable: true");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models.microsoft.graph");
        Assert.NotNull(modelsNS);
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("DirectoryObject", false));
        Assert.Null(modelsNS.FindChildByName<CodeClass>("ModelsRequestRequestBuilder", false));
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.modelsRequests");
        Assert.NotNull(requestBuilderNS);
        Assert.NotNull(requestBuilderNS.FindChildByName<CodeClass>("ModelsRequestBuilder", false));
        Assert.Null(requestBuilderNS.FindChildByName<CodeClass>("DirectoryObject", false));
        var innerRequestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.modelsRequests.inner");
        Assert.NotNull(innerRequestBuilderNS);
        Assert.NotNull(innerRequestBuilderNS.FindChildByName<CodeClass>("InnerRequestBuilder", false));

    }
    [Fact]
    public async Task GeneratesModelsReferencedByWebhookSchemasAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.1.0
info:
  title: Webhook API
  version: 1.0.0
paths: {}
webhooks:
  orderCreated:
    post:
      requestBody:
        required: true
        content:
          application/json:
            schema:
              $ref: '#/components/schemas/OrderCreated'
      responses:
        '200':
          description: Accepted
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/WebhookAcknowledgement'
components:
  schemas:
    OrderCreated:
      type: object
      required:
        - orderId
      properties:
        orderId:
          type: string
    WebhookAcknowledgement:
      type: object
      properties:
        accepted:
          type: boolean");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Webhook", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document.Webhooks);
        Assert.True(document.Webhooks.ContainsKey("orderCreated"));

        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models");
        Assert.NotNull(modelsNS);
        var webhookModel = modelsNS.FindChildByName<CodeClass>("OrderCreated", false);
        Assert.NotNull(webhookModel);
        Assert.Contains(webhookModel.Properties, static x => x.Name.Equals("orderId", StringComparison.OrdinalIgnoreCase));
        var responseModel = modelsNS.FindChildByName<CodeClass>("WebhookAcknowledgement", false);
        Assert.NotNull(responseModel);
        Assert.Contains(responseModel.Properties, static x => x.Name.Equals("accepted", StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public async Task GeneratesModelsForInlineWebhookSchemasAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.1.0
info:
  title: Webhook API
  version: 1.0.0
paths: {}
webhooks:
  deliveryFailed:
    post:
      requestBody:
        content:
          application/json:
            schema:
              type: object
              properties:
                reason:
                  type: string
      responses:
        '200':
          description: Accepted
          content:
            application/json:
              schema:
                type: object
                properties:
                  accepted:
                    type: boolean");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Webhook", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models");
        Assert.NotNull(modelsNS);

        var requestModel = modelsNS.FindChildByName<CodeClass>("DeliveryFailedPostRequestBody", false);
        Assert.NotNull(requestModel);
        Assert.Contains(requestModel.Properties, static x => x.Name.Equals("reason", StringComparison.OrdinalIgnoreCase));
        var responseModel = modelsNS.FindChildByName<CodeClass>("DeliveryFailedPost200Response", false);
        Assert.NotNull(responseModel);
        Assert.Contains(responseModel.Properties, static x => x.Name.Equals("accepted", StringComparison.OrdinalIgnoreCase));
    }
    [Theory]
    [InlineData(GenerationLanguage.CSharp)]
    [InlineData(GenerationLanguage.Java)]
    [InlineData(GenerationLanguage.TypeScript)]
    [InlineData(GenerationLanguage.Python)]
    [InlineData(GenerationLanguage.Go)]
    [InlineData(GenerationLanguage.PHP)]
    [InlineData(GenerationLanguage.Ruby)]
    public async Task DoesNotAddSuperflousFieldsToModelsAsync(GenerationLanguage language)
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.3
info:
  title: Example API
  version: 1.0.0
servers:
  - url: ""https://localhost:8080""
paths:
  ""/api/all"":
    post:
      requestBody:
        content:
          application/json:
            schema:
              $ref: ""#/components/schemas/AorB""
        required: true
      responses:
        ""200"":
          $ref: ""#/components/responses/AorBResponse""
components:
  schemas:
    A:
      type: object
      required:
        - type
      properties:
        type:
          type: string
          default: ""a""
    B:
      type: object
      required:
        - type
      properties:
        type:
          type: string
          default: ""b""
    AorB:
      oneOf:
        - $ref: ""#/components/schemas/A""
        - $ref: ""#/components/schemas/B""
      discriminator:
        propertyName: type
        mapping:
          a: ""#/components/schemas/A""
          b: ""#/components/schemas/B""
  responses:
    AorBResponse:
      description: mandatory
      content:
        application/json:
          schema:
            $ref: ""#/components/schemas/AorB""");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var generationConfiguration = new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, Language = language }; // we can use any language that creates wrapper types for composed types in different ways
        var builder = new KiotaBuilder(mockLogger.Object, generationConfiguration, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        await builder.ApplyLanguageRefinementAsync(generationConfiguration, codeModel, TestContext.Current.CancellationToken);
        var requestBuilderNamespace = codeModel.FindNamespaceByName("ApiSdk.api.all");
        Assert.NotNull(requestBuilderNamespace);
        if (language == GenerationLanguage.TypeScript || language == GenerationLanguage.Go)
        {// these languages use CodeFiles
            var requestExecutorMethod = codeModel.FindChildByName<CodeMethod>("post");
            Assert.NotNull(requestExecutorMethod);
            var returnType = requestExecutorMethod.ReturnType as CodeType;
            var returnTypeDefinition = returnType.TypeDefinition as CodeInterface;
            if (language == GenerationLanguage.TypeScript)
            {
                Assert.Equal(2, returnTypeDefinition.Properties.Count());
            }
            if (language == GenerationLanguage.Go)
            {
                Assert.Equal(4, returnTypeDefinition.Methods.Count());// a getter and a setter for each property in Go.
            }
        }
        else
        {
            var allRequestBuilderClass = requestBuilderNamespace.FindChildByName<CodeClass>("allRequestBuilder", false);
            var executor = allRequestBuilderClass.Methods.FirstOrDefault(m => m.IsOfKind(CodeMethodKind.RequestExecutor));
            Assert.NotNull(executor);
            var returnType = executor.ReturnType as CodeType;
            var returnTypeDefinition = returnType.TypeDefinition as CodeClass;
            Assert.Equal(2, returnTypeDefinition.Properties.Count());
        }
    }
    [Fact]
    public async Task NamesComponentsInlineSchemasProperlyAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /users:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.directoryObject'
components:
  schemas:
    microsoft.graph.directoryObject:
      title: directoryObject
      type: object
      properties:
        deletedDateTime:
          oneOf:
            - type: string
              pattern: '^[0-9]{4,}-(0[1-9]|1[012])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,12})?(Z|[+-][0-9][0-9]:[0-9][0-9])$'
              format: date-time
              nullable: true
            - type: number
              format: int64
            - type: object
              properties:
                day:
                  type: integer
                  format: int32
                month:
                  type: integer
                  format: int32
                year:
                  type: integer
                  format: int32");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models.microsoft.graph");
        Assert.NotNull(modelsNS);
        var doClass = modelsNS.FindChildByName<CodeClass>("DirectoryObject", false);
        Assert.NotNull(doClass);
        var deletedDateTimeProperty = doClass.FindChildByName<CodeProperty>("DeletedDateTime", false);
        Assert.NotNull(deletedDateTimeProperty);
        var unionType = Assert.IsType<CodeUnionType>(deletedDateTimeProperty.Type);
        Assert.Equal("directoryObject_deletedDateTime", unionType.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(3, unionType.Types.Count());
        Assert.Single(unionType.Types, t => "DateTimeOffset".Equals(t.Name, StringComparison.OrdinalIgnoreCase));
        Assert.Single(unionType.Types, t => "directoryObject_deletedDateTimeMember1".Equals(t.Name, StringComparison.OrdinalIgnoreCase));
        Assert.Single(unionType.Types, t => "int64".Equals(t.Name, StringComparison.OrdinalIgnoreCase));
        Assert.Null(modelsNS.FindChildByName<CodeClass>("users"));
    }
    [Theory]
    [InlineData("description: 'Represents an Azure Active Directory user.'")]
    [InlineData("title: 'user'")]
    [InlineData("default: {\"displayName\": \"displayName-value\"}")]
    [InlineData("examples: {\"displayName\": \"displayName-value\"}")]
    [InlineData("readOnly: true")]
    [InlineData("writeOnly: true")]
    [InlineData("deprecated: true")]
    public async Task DoesNotIntroduceIntermediateTypesForMeaninglessPropertiesAsync(string additionalInformation)
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /users:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                allOf:
                  - $ref: '#/components/schemas/microsoft.graph.directoryObject'
                  - " + additionalInformation + @"
components:
  schemas:
    microsoft.graph.directoryObject:
      title: directoryObject
      required:
        - '@odata.type'
      type: object
      properties:
        deletedDateTime:
          pattern: '^[0-9]{4,}-(0[1-9]|1[012])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,12})?(Z|[+-][0-9][0-9]:[0-9][0-9])$'
          type: string
          format: date-time
          nullable: true
        '@odata.type':
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models.microsoft.graph");
        Assert.NotNull(modelsNS);
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("DirectoryObject", false)); //type in use
        var usersNS = codeModel.FindNamespaceByName("ApiSdk.users");
        Assert.NotNull(usersNS);
        var usersRB = usersNS.FindChildByName<CodeClass>("UsersRequestBuilder", false);
        Assert.NotNull(usersRB);
        var getMethod = usersRB.FindChildByName<CodeMethod>("Get", false);
        Assert.NotNull(getMethod);
        Assert.Equal("DirectoryObject", getMethod.ReturnType.Name, StringComparer.OrdinalIgnoreCase); //type in use
        Assert.Null(modelsNS.FindChildByName<CodeClass>("UsersResponse", false)); //empty type
    }
    [Fact]
    public async Task MarksTheNavigationPropertyToADeprecatedPathAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Test
  version: 1.0.0
servers:
  - url: https://localhost
paths:
  /api/current:
    get:
      responses:
        '200':
          description: ok
  /api/legacy:
    get:
      deprecated: true
      x-ms-deprecation:
        description: Use current instead
        version: '2.0'
      responses:
        '200':
          description: ok");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var apiRequestBuilder = codeModel.FindNamespaceByName("ApiSdk.api")?.FindChildByName<CodeClass>("ApiRequestBuilder", false);
        Assert.NotNull(apiRequestBuilder);
        var legacy = apiRequestBuilder.FindChildByName<CodeProperty>("legacy", false);
        Assert.NotNull(legacy);
        Assert.True(legacy.Deprecation?.IsDeprecated);
        Assert.Equal("Use current instead", legacy.Deprecation.DescriptionTemplate);
        Assert.Equal("2.0", legacy.Deprecation.Version);
        var current = apiRequestBuilder.FindChildByName<CodeProperty>("current", false);
        Assert.NotNull(current);
        Assert.False(current.Deprecation?.IsDeprecated ?? false);
        // a path with one deprecated child is not deprecated itself
        var api = codeModel.FindChildByName<CodeClass>("Graph")?.FindChildByName<CodeProperty>("api", false);
        Assert.NotNull(api);
        Assert.False(api.Deprecation?.IsDeprecated ?? false);
    }
    [Fact]
    public async Task TrimsInheritanceUnusedModelsAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /directoryObject:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.directoryObject'
components:
  schemas:
    microsoft.graph.entity:
      title: entity
      required:
        - '@odata.type'
      type: object
      properties:
        id:
          type: string
        '@odata.type':
          type: string
      discriminator:
        propertyName: '@odata.type'
        mapping:
          '#microsoft.graph.auditEvent': '#/components/schemas/microsoft.graph.auditEvent'
          '#microsoft.graph.directoryObject': '#/components/schemas/microsoft.graph.directoryObject'
      x-ms-discriminator-value: '#microsoft.graph.entity'
    microsoft.graph.auditEvent:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.entity'
        - title: auditEvent
          required:
            - '@odata.type'
          type: object
          properties:
            eventDateTime:
              pattern: '^[0-9]{4,}-(0[1-9]|1[012])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,12})?(Z|[+-][0-9][0-9]:[0-9][0-9])$'
              type: string
              format: date-time
              nullable: true
            '@odata.type':
              type: string
          discriminator:
            propertyName: '@odata.type'
            mapping:
              '#microsoft.graph.user': '#/components/schemas/microsoft.graph.user'
      x-ms-discriminator-value: '#microsoft.graph.auditEvent'
    microsoft.graph.directoryObject:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.entity'
        - title: directoryObject
          required:
            - '@odata.type'
          type: object
          properties:
            deletedDateTime:
              pattern: '^[0-9]{4,}-(0[1-9]|1[012])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,12})?(Z|[+-][0-9][0-9]:[0-9][0-9])$'
              type: string
              format: date-time
              nullable: true
            '@odata.type':
              type: string
          discriminator:
            propertyName: '@odata.type'
            mapping:
              '#microsoft.graph.user': '#/components/schemas/microsoft.graph.user'
      x-ms-discriminator-value: '#microsoft.graph.directoryObject'
    microsoft.graph.user:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.directoryObject'
        - title: user
          required:
            - '@odata.type'
          type: object
          properties:
            accountEnabled:
              type: boolean
              nullable: true
            '@odata.type':
              type: string
              default: '#microsoft.graph.user'
            mailboxSettings:
              $ref: '#/components/schemas/microsoft.graph.mailboxSettings'
          discriminator:
            propertyName: '@odata.type'
            mapping:
              '#microsoft.graph.educationUser': '#/components/schemas/microsoft.graph.educationUser'
      x-ms-discriminator-value: '#microsoft.graph.user'
    microsoft.graph.mailboxSettingsBase:
      title: mailboxSettingsBase
      type: object
      properties:
        premium:
          type: boolean
          nullable: true
    microsoft.graph.mailboxSettings:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.mailboxSettingsBase'
        - title: mailboxSettings
          type: object
          properties:
            antiSpamEnabled:
              type: boolean
              nullable: true
    microsoft.graph.mailboxSecuritySettings:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.mailboxSettings'
        - title: mailboxSettings
          type: object
          properties:
            encryptionAtRestEnabled:
              type: boolean
              nullable: true
    microsoft.graph.educationUser:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.user'
        - title: user
          required:
            - '@odata.type'
          type: object
          properties:
            pupilEnrolled:
              type: boolean
              description: 'true if the account is enabled; otherwise, false. This property is required when a user is created. Returned only on $select. Supports $filter (eq, ne, not, and in).'
              nullable: true
            '@odata.type':
              type: string
              default: '#microsoft.graph.educationUser'
      x-ms-discriminator-value: '#microsoft.graph.educationUser'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models.microsoft.graph");
        Assert.NotNull(modelsNS);
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("Entity", false)); //parent type
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("DirectoryObject", false)); //type in use
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("User", false)); //derived type
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("MailboxSettingsBase", false)); //base of a property of a derived type
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("MailboxSecuritySettings", false)); //derived type of a property
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("MailboxSettings", false)); //property of a derived type
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("EducationUser", false)); // recursive downcast
        Assert.Null(modelsNS.FindChildByName<CodeClass>("AuditEvent", false)); //unused type
    }
    [Fact]
    public async Task DisambiguatesReservedPropertiesAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: v1.0
  x-ms-generated-by:
    toolName: Microsoft.OpenApi.OData
    toolVersion: 1.0.9.0
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  '/security/alerts_v2/{alert-id}':
    get:
      responses:
        200:
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.alert'
components:
  schemas:
    microsoft.graph.entity:
      title: entity
      required:
        - '@odata.type'
      type: object
      properties:
        id:
          type: string
        '@odata.type':
          type: string
    microsoft.graph.dictionary:
      title: dictionary
      required:
        - '@odata.type'
      type: object
      properties:
        '@odata.type':
          type: string
    microsoft.graph.alert:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.entity'
        - title: alert
          required:
            - '@odata.type'
          type: object
          properties:
            actorDisplayName:
              type: string
              nullable: true
            additionalData:
              anyOf:
                - $ref: '#/components/schemas/microsoft.graph.dictionary'
                - type: object
                  nullable: true");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models.microsoft.graph");
        Assert.NotNull(modelsNS);
        var entityClass = modelsNS.FindChildByName<CodeClass>("Entity", false);
        Assert.NotNull(entityClass);
        var additionalDataProperty = entityClass.FindChildByName<CodeProperty>("AdditionalData", false);
        Assert.NotNull(additionalDataProperty);
        Assert.True(additionalDataProperty.Kind is CodePropertyKind.AdditionalData);
        var alertClass = modelsNS.FindChildByName<CodeClass>("Alert", false);
        Assert.NotNull(alertClass);
        var additionalDataEscapedProperty = alertClass.FindChildByName<CodeProperty>("AdditionalDataProperty", false);
        Assert.NotNull(additionalDataEscapedProperty);
        Assert.True(additionalDataEscapedProperty.Kind is CodePropertyKind.Custom);
    }
    [Fact]
    public async Task TrimsInheritanceUnusedModelsWithUnionAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /directoryObject:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                anyOf:
                  - $ref: '#/components/schemas/microsoft.graph.user'
                  - $ref: '#/components/schemas/microsoft.graph.educationUser'
components:
  schemas:
    microsoft.graph.entity:
      title: entity
      required:
        - '@odata.type'
      type: object
      properties:
        id:
          type: string
          description: The unique idenfier for an entity. Read-only.
        '@odata.type':
          type: string
      discriminator:
        propertyName: '@odata.type'
        mapping:
          '#microsoft.graph.auditEvent': '#/components/schemas/microsoft.graph.auditEvent'
          '#microsoft.graph.directoryObject': '#/components/schemas/microsoft.graph.directoryObject'
      x-ms-discriminator-value: '#microsoft.graph.entity'
    microsoft.graph.auditEvent:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.entity'
        - title: auditEvent
          required:
            - '@odata.type'
          type: object
          properties:
            eventDateTime:
              pattern: '^[0-9]{4,}-(0[1-9]|1[012])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,12})?(Z|[+-][0-9][0-9]:[0-9][0-9])$'
              type: string
              format: date-time
              nullable: true
            '@odata.type':
              type: string
          discriminator:
            propertyName: '@odata.type'
            mapping:
              '#microsoft.graph.user': '#/components/schemas/microsoft.graph.user'
      x-ms-discriminator-value: '#microsoft.graph.auditEvent'
    microsoft.graph.directoryObject:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.entity'
        - title: directoryObject
          required:
            - '@odata.type'
          type: object
          properties:
            deletedDateTime:
              pattern: '^[0-9]{4,}-(0[1-9]|1[012])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,12})?(Z|[+-][0-9][0-9]:[0-9][0-9])$'
              type: string
              description: Date and time when this object was deleted. Always null when the object hasn't been deleted.
              format: date-time
              nullable: true
            '@odata.type':
              type: string
          discriminator:
            propertyName: '@odata.type'
            mapping:
              '#microsoft.graph.user': '#/components/schemas/microsoft.graph.user'
      x-ms-discriminator-value: '#microsoft.graph.directoryObject'
    microsoft.graph.user:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.directoryObject'
        - title: user
          required:
            - '@odata.type'
          type: object
          properties:
            accountEnabled:
              type: boolean
              description: 'true if the account is enabled; otherwise, false. This property is required when a user is created. Returned only on $select. Supports $filter (eq, ne, not, and in).'
              nullable: true
            '@odata.type':
              type: string
              default: '#microsoft.graph.user'
          discriminator:
            propertyName: '@odata.type'
            mapping:
              '#microsoft.graph.educationUser': '#/components/schemas/microsoft.graph.educationUser'
      x-ms-discriminator-value: '#microsoft.graph.user'
    microsoft.graph.educationUser:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.user'
        - title: user
          required:
            - '@odata.type'
          type: object
          properties:
            pupilEnrolled:
              type: boolean
              description: 'true if the account is enabled; otherwise, false. This property is required when a user is created. Returned only on $select. Supports $filter (eq, ne, not, and in).'
              nullable: true
            '@odata.type':
              type: string
              default: '#microsoft.graph.educationUser'
      x-ms-discriminator-value: '#microsoft.graph.educationUser'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.models.microsoft.graph");
        Assert.NotNull(modelsNS);
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("Entity", false));
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("DirectoryObject", false));
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("User", false));
        Assert.NotNull(modelsNS.FindChildByName<CodeClass>("EducationUser", false));
        Assert.Null(modelsNS.FindChildByName<CodeClass>("AuditEvent", false));
    }
    internal static async Task<Stream> GetDocumentStreamAsync(string document)
    {
        var ms = new MemoryStream();
        await using var tw = new StreamWriter(ms, Encoding.UTF8, leaveOpen: true);
        await tw.WriteAsync(document);
        await tw.FlushAsync();
        ms.Seek(0, SeekOrigin.Begin);
        return ms;
    }
    [Fact]
    public async Task ParsesKiotaExtensionAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
x-ms-kiota-info:
  languagesInformation:
    CSharp:
      maturityLevel: Experimental
      dependencyInstallCommand: dotnet add {0} {1}
      dependencies:
        - name: Microsoft.Graph.Core
          version: 3.0.0
servers:
  - url: https://graph.microsoft.com/v1.0");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var extensionResult = await builder.GetLanguagesInformationAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(extensionResult);
        Assert.True(extensionResult.TryGetValue("CSharp", out var csharpInfo));
        Assert.Equal("Experimental", csharpInfo.MaturityLevel.ToString());
        // ignored for security reasons
        Assert.Empty(csharpInfo.DependencyInstallCommand);
        Assert.Single(csharpInfo.Dependencies);
        Assert.Equal("Microsoft.Graph.Core", csharpInfo.Dependencies.First().Name);
        Assert.Equal("3.0.0", csharpInfo.Dependencies.First().Version);
    }
    [Fact]
    public async Task UpdatesGenerationConfigurationFromInformationAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
x-ms-kiota-info:
  languagesInformation:
    CSharp:
      maturityLevel: Experimental
      dependencyInstallCommand: dotnet add {0} {1}
      clientClassName: GraphClient
      clientNamespaceName: Microsoft.Graph
      structuredMimeTypes:
        - application/json
        - application/xml
      dependencies:
        - name: Microsoft.Graph.Core
          version: 3.0.0
servers:
  - url: https://graph.microsoft.com/v1.0", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var configuration = new GenerationConfiguration { OpenAPIFilePath = tempFilePath, Language = GenerationLanguage.CSharp };
        var builder = new KiotaBuilder(mockLogger.Object, configuration, _httpClient);
        var (treeNode, _) = await builder.GetUrlTreeNodeAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(treeNode);
        Assert.Equal("GraphClient", configuration.ClientClassName);
        Assert.Equal("Microsoft.Graph", configuration.ClientNamespaceName);
        Assert.Contains("application/json", configuration.StructuredMimeTypes);
        Assert.Contains("application/xml", configuration.StructuredMimeTypes);
        _tempFiles.Add(tempFilePath);
    }
    [Fact]
    public async Task SanitizesGenerationConfigurationFromKiotaExtensionAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
x-ms-kiota-info:
  languagesInformation:
    CSharp:
      clientClassName: '/abs/path/Pwn { } public class INJECTED'
      clientNamespaceName: '../Microsoft.Graph""/{/;'
servers:
  - url: https://graph.microsoft.com/v1.0", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var configuration = new GenerationConfiguration { OpenAPIFilePath = tempFilePath, Language = GenerationLanguage.CSharp };
        var builder = new KiotaBuilder(mockLogger.Object, configuration, _httpClient);
        var (treeNode, _) = await builder.GetUrlTreeNodeAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(treeNode);
        Assert.Equal("abspathPwnpublicclassINJECTED", configuration.ClientClassName);
        Assert.Equal("Microsoft.Graph", configuration.ClientNamespaceName);
        _tempFiles.Add(tempFilePath);
    }
    [Fact]
    public async Task DoesntFailOnEmptyKiotaExtensionAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var extensionResult = await builder.GetLanguagesInformationAsync(TestContext.Current.CancellationToken);
        Assert.Null(extensionResult);
    }
    [Fact]
    public async Task DoesntFailOnParameterWithoutSchemaKiotaExtensionAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  '/users/{user-id}':
    get:
      parameters:
      - name: user-id
        in: path");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, Language = GenerationLanguage.CSharp }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var model = builder.CreateSourceModel(node);
        Assert.NotNull(model);
    }
    [Fact]
    public async Task GetsUrlTreeNodeAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /enumeration:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                type: string", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var (treeNode, _) = await builder.GetUrlTreeNodeAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(treeNode);
        Assert.Equal("/", treeNode.DeduplicatedSegment());
        Assert.Equal("enumeration", treeNode.Children.First().Value.DeduplicatedSegment());

        _tempFiles.Add(tempFilePath);
    }
    [Fact]
    public async Task DoesntThrowOnMissingServerForV2Async()
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllLinesAsync(tempFilePath, new[] { "swagger: 2.0", "title: \"Todo API\"", "version: \"1.0.0\"", "host: mytodos.doesntexit", "basePath: v2", "schemes:", " - https", " - http" }, cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        await builder.GenerateClientAsync(new());
        _tempFiles.Add(tempFilePath);
    }
    [Fact]
    public void Single_root_node_creates_single_request_builder_class()
    {
        var node = OpenApiUrlTreeNode.Create();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var codeModel = builder.CreateSourceModel(node);

        Assert.Single(codeModel.GetChildElements(true));
    }
    [Fact]
    public void Single_path_with_get_collection()
    {
        var node = OpenApiUrlTreeNode.Create();
        node.Attach("tasks", new OpenApiPathItem
        {
            Operations = new()
            {
                [NetHttpMethod.Get] = new OpenApiOperation
                {
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Array,
                                        Items = new OpenApiSchema
                                        {
                                            Type = JsonSchemaType.Integer
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }, "default");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var codeModel = builder.CreateSourceModel(node);

        var rootNamespace = codeModel.GetChildElements(true).Single();
        var rootBuilder = rootNamespace.GetChildElements(true).OfType<CodeClass>().Single(e => e.Name == "Graph");
        var tasksProperty = rootBuilder.Properties.Single(e => e.Name.Equals("Tasks", StringComparison.OrdinalIgnoreCase));
        var tasksRequestBuilder = Assert.IsType<CodeType>(tasksProperty.Type);
        var classTypeDefinition = Assert.IsType<CodeClass>(tasksRequestBuilder.TypeDefinition);
        var getMethod = classTypeDefinition.Methods.Single(e => e.Name == "Get");
        var returnType = getMethod.ReturnType;
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Complex, returnType.CollectionKind);
    }
    [Fact]
    public void OData_doubles_as_one_of()
    {
        var node = OpenApiUrlTreeNode.Create();
        node.Attach("tasks", new OpenApiPathItem
        {
            Operations = new()
            {
                [NetHttpMethod.Get] = new OpenApiOperation
                {
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Object,
                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                            {
                                                "progress", new OpenApiSchema{
                                                    OneOf = new List<IOpenApiSchema>{
                                                        new OpenApiSchema{
                                                            Type = JsonSchemaType.Number
                                                        },
                                                        new OpenApiSchema{
                                                            Type = JsonSchemaType.String
                                                        },
                                                        new OpenApiSchema {
                                                            Enum = new List<JsonNode> { "-INF", "INF", "NaN" }
                                                        }
                                                    },
                                                    Format = "double"
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }, "default");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var codeModel = builder.CreateSourceModel(node);
        var progressProp = codeModel.FindChildByName<CodeProperty>("progress");
        Assert.Equal("double", progressProp.Type.Name);
    }
    [Fact]
    public void OData_doubles_as_one_of_format_inside()
    {
        var node = OpenApiUrlTreeNode.Create();
        node.Attach("tasks", new OpenApiPathItem
        {
            Operations = new()
            {
                [NetHttpMethod.Get] = new OpenApiOperation
                {
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Object,
                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                            {
                                                "progress", new OpenApiSchema{
                                                    OneOf = new List<IOpenApiSchema>{
                                                        new OpenApiSchema{
                                                            Type = JsonSchemaType.Number,
                                                            Format = "double"
                                                        },
                                                        new OpenApiSchema{
                                                            Type = JsonSchemaType.String
                                                        },
                                                        new OpenApiSchema {
                                                            Enum = new List<JsonNode> { "-INF", "INF", "NaN" }
                                                        }
                                                    },
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }, "default");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var codeModel = builder.CreateSourceModel(node);
        var progressProp = codeModel.FindChildByName<CodeProperty>("progress");
        Assert.Equal("double", progressProp.Type.Name);
    }
    [Fact]
    public void OData_doubles_as_any_of()
    {
        var node = OpenApiUrlTreeNode.Create();
        node.Attach("tasks", new OpenApiPathItem
        {
            Operations = new()
            {
                [NetHttpMethod.Get] = new OpenApiOperation
                {
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Object,
                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                            {
                                                "progress", new OpenApiSchema{
                                                    AnyOf = new List<IOpenApiSchema>{
                                                        new OpenApiSchema{
                                                            Type = JsonSchemaType.Number
                                                        },
                                                        new OpenApiSchema{
                                                            Type = JsonSchemaType.String
                                                        },
                                                        new OpenApiSchema {
                                                            Enum = new List<JsonNode> { "-INF", "INF", "NaN" }
                                                        }
                                                    },
                                                    Format = "double"
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }, "default");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var codeModel = builder.CreateSourceModel(node);
        var progressProp = codeModel.FindChildByName<CodeProperty>("progress");
        Assert.Equal("double", progressProp.Type.Name);
    }
    [Fact]
    public void MultiNestedArraysSupportedAsUntypedNodes()
    {
        var fooSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "sortBy", new OpenApiSchema {
                        Type = JsonSchemaType.Array,
                        Items = new OpenApiSchema {
                            Type = JsonSchemaType.Array,
                            Items = new OpenApiSchema {
                                Type = JsonSchemaType.String
                            }
                        }
                    }
                },
            }
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["foos/{id}"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("bar.foo")
                                        }
                                    }
                                }
                            }
                        }
                    }
                },
            },
        };
        document.AddComponent("bar.foo", fooSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new CountLogger<KiotaBuilder>();
        var builder = new KiotaBuilder(mockLogger, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var fooClass = codeModel.FindNamespaceByName("ApiSdk.models").FindChildByName<CodeClass>("foo");
        Assert.NotNull(fooClass);
        var sortByProp = fooClass.FindChildByName<CodeProperty>("sortBy", false);
        Assert.NotNull(sortByProp);
        Assert.Equal(KiotaBuilder.UntypedNodeName, sortByProp.Type.Name);// nested array property an UntypedNode
    }
    [Fact]
    public void Object_Arrays_are_supported()
    {
        var userSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {
                    "displayName", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["users/{id}"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                Type = JsonSchemaType.Object,
                                                Properties = new Dictionary<string, IOpenApiSchema> {
                                                    {
                                                        "value", new OpenApiSchema {
                                                            Type = JsonSchemaType.Array,
                                                            Items = new OpenApiSchemaReference("microsoft.graph.user")
                                                        }
                                                    },
                                                    {
                                                        "unknown", new OpenApiSchema {
                                                            Type = JsonSchemaType.Array,
                                                            Items = new OpenApiSchema {
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                },
            },
        };
        document.AddComponent("microsoft.graph.user", userSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new CountLogger<KiotaBuilder>();
        var builder = new KiotaBuilder(mockLogger, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var userClass = codeModel.FindNamespaceByName("ApiSdk.models").FindChildByName<CodeClass>("user");
        Assert.NotNull(userClass);
        var userResponseClass = codeModel.FindNamespaceByName("ApiSdk.users.item").FindChildByName<CodeClass>("UsersGetResponse", false);
        Assert.Equal("UsersGetResponse", userResponseClass.Name, StringComparer.Ordinal); //checking for casing
        Assert.NotNull(userResponseClass);
        var valueProp = userResponseClass.FindChildByName<CodeProperty>("value", false);
        Assert.NotNull(valueProp);
        var unknownProp = userResponseClass.FindChildByName<CodeProperty>("unknown", false);
        Assert.NotNull(unknownProp);
        Assert.Equal(KiotaBuilder.UntypedNodeName, unknownProp.Type.Name);// left out property is an UntypedNode
    }
#nullable enable
    [Theory]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.String, "int32", "integer")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.String, "int64", "int64")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.String | JsonSchemaType.Null, "int32", "integer")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.String, "double", "double")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.String, "float", "float")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.String | JsonSchemaType.Null, "double", "double")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.String, "uint16", "integer")]
    // without a format, the scalar union keeps being generated as a composed type wrapper
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.String, null, "forecastGetResponse_temperature")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.String, null, "forecastGetResponse_temperature")]
    // with a non-numeric format, the union is not mappable and keeps falling back to untyped
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.String, "uuid", KiotaBuilder.UntypedNodeName)]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.String, "date-time", KiotaBuilder.UntypedNodeName)]
    public void NumericStringScalarUnionsMapToNumericTypes(JsonSchemaType schemaType, string? format, string expectedTypeName)
    {
        // System.Text.Json's JsonNumberHandling.AllowReadingFromString (the ASP.NET Core default)
        // advertises numeric members as type ["integer"/"number", "string"] with a digit pattern.
        // https://github.com/microsoft/kiota/issues/6541
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["forecast"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                Type = JsonSchemaType.Object,
                                                Properties = new Dictionary<string, IOpenApiSchema> {
                                                    {
                                                        "temperature", new OpenApiSchema {
                                                            Type = schemaType,
                                                            Format = format,
                                                            Pattern = "^-?(?:0|[1-9]\\d*)$"
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                },
            },
        };
        document.SetReferenceHostDocument();
        var mockLogger = new CountLogger<KiotaBuilder>();
        var builder = new KiotaBuilder(mockLogger, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var responseNamespace = codeModel.FindNamespaceByName("ApiSdk.forecast");
        Assert.NotNull(responseNamespace);
        var responseClass = responseNamespace.FindChildByName<CodeClass>("ForecastGetResponse", false);
        Assert.NotNull(responseClass);
        var temperatureProp = responseClass.FindChildByName<CodeProperty>("temperature", false);
        Assert.NotNull(temperatureProp);
        Assert.Equal(expectedTypeName, temperatureProp.Type.Name);
    }
#nullable restore
    [Fact]
    public void TextPlainEndpointsAreSupported()
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["users/$count"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["text/plain"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                Type = JsonSchemaType.Number,
                                                Format = "int32",
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                },
            },
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilderClass = codeModel.FindChildByName<CodeClass>("CountRequestBuilder");
        Assert.NotNull(requestBuilderClass);
        var executorMethod = requestBuilderClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(executorMethod);
        var methodReturnType = executorMethod.ReturnType as CodeType;
        Assert.NotNull(methodReturnType);
        Assert.Equal("integer", methodReturnType.Name);
    }
    [Fact]
    public void Supports_Path_Parameters()
    {
        var resourceActionSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Title = "resourceAction",
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "allowedResourceActions", new OpenApiSchema {
                        Type = JsonSchemaType.Array,
                        Items = new OpenApiSchema {
                            Type = JsonSchemaType.String
                        }
                    }
                },
                {
                    "notAllowedResourceActions", new OpenApiSchema {
                        Type = JsonSchemaType.Array,
                        Items = new OpenApiSchema {
                            Type = JsonSchemaType.String
                        }
                    }
                }
            },
        };
        var permissionSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "resourceActions", new OpenApiSchema {
                        Type = JsonSchemaType.Array,
                        Items = new OpenApiSchema {
                            AnyOf = new List<IOpenApiSchema> {
                                new OpenApiSchemaReference("microsoft.graph.resourceAction"),
                            }
                        }
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["/deviceManagement/microsoft.graph.getEffectivePermissions(scope='{scope}')"] = new OpenApiPathItem
                {
                    Parameters = [
                        new OpenApiParameter
                        {
                            Name = "scope",
                            In = ParameterLocation.Path,
                            Required = true,
                            Schema = new OpenApiSchema {
                                Type = JsonSchemaType.String
                            }
                        }
                    ],
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                Type = JsonSchemaType.Array,
                                                Items = new OpenApiSchema
                                                {
                                                    AnyOf = new List<IOpenApiSchema> {
                                                        new OpenApiSchemaReference("microsoft.graph.rolePermission"),
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                },
            },
        };
        document.AddComponent("microsoft.graph.resourceAction", resourceActionSchema);
        document.AddComponent("microsoft.graph.rolePermission", permissionSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var deviceManagementNS = codeModel.FindNamespaceByName("ApiSdk.deviceManagement");
        Assert.NotNull(deviceManagementNS);
        var deviceManagementRequestBuilder = deviceManagementNS.FindChildByName<CodeClass>("DeviceManagementRequestBuilder", false);
        Assert.NotNull(deviceManagementRequestBuilder);
        var getEffectivePermissionsMethod = deviceManagementRequestBuilder.FindChildByName<CodeMethod>("microsoftGraphGetEffectivePermissionsWithScope", false);
        Assert.NotNull(getEffectivePermissionsMethod);
        Assert.Single(getEffectivePermissionsMethod.Parameters);
        var getEffectivePermissionsNS = codeModel.FindNamespaceByName("ApiSdk.deviceManagement.microsoftGraphGetEffectivePermissionsWithScope");
        Assert.NotNull(getEffectivePermissionsNS);
        var getEffectivePermissionsRequestBuilder = getEffectivePermissionsNS.FindChildByName<CodeClass>("microsoftGraphGetEffectivePermissionsWithScopeRequestBuilder", false);
        Assert.NotNull(getEffectivePermissionsRequestBuilder);
        var constructorMethod = getEffectivePermissionsRequestBuilder.FindChildByName<CodeMethod>("constructor", false);
        Assert.NotNull(constructorMethod);
        Assert.Single(constructorMethod.Parameters, static x => x.IsOfKind(CodeParameterKind.Path));
    }
    [Fact]
    public void Inline_Property_Inheritance_Is_Supported()
    {
        var resourceSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "info", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["resource/{id}"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                Type = JsonSchemaType.Object,
                                                Properties = new Dictionary<string, IOpenApiSchema> {
                                                    {
                                                        "derivedResource", new OpenApiSchema {
                                                            Type = JsonSchemaType.Object,
                                                            Properties = new Dictionary<string, IOpenApiSchema> {
                                                                {
                                                                    "info2", new OpenApiSchema {
                                                                        Type = JsonSchemaType.Object,
                                                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                                                            {
                                                                                "title", new OpenApiSchema {
                                                                                    Type = JsonSchemaType.String,
                                                                                }
                                                                            }
                                                                        }
                                                                    }
                                                                }
                                                            },
                                                            AllOf = [
                                                                new OpenApiSchemaReference("resource"),
                                                            ]
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                },
            },
        };
        document.AddComponent("resource", resourceSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        builder.SetOpenApiDocument(document);
        var codeModel = builder.CreateSourceModel(node);
        var resourceClass = codeModel.FindNamespaceByName("ApiSdk.models").FindChildByName<CodeClass>("resource");
        var itemsNS = codeModel.FindNamespaceByName("ApiSdk.resource.item");
        var responseClass = itemsNS.FindChildByName<CodeClass>("ResourceGetResponse");
        var derivedResourceClass = itemsNS.FindChildByName<CodeClass>("ResourceGetResponse_derivedResource");
        var derivedResourceInfoClass = itemsNS.FindChildByName<CodeClass>("ResourceGetResponse_derivedResource_info2");


        Assert.NotNull(resourceClass);
        Assert.NotNull(derivedResourceClass);
        Assert.NotNull(derivedResourceClass.StartBlock.Inherits);
        Assert.Equal(derivedResourceClass.StartBlock.Inherits.TypeDefinition, resourceClass);
        Assert.NotNull(derivedResourceInfoClass);
        Assert.NotNull(responseClass);
    }

    [Fact]
    public void Inline_Property_Inheritance_Is_Supported2()
    {
        var resourceSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
        };

        var properties = new Dictionary<string, IOpenApiSchema>
        {
            { "info", new OpenApiSchema { Type = JsonSchemaType.String, } },
            { "derivedResource", new OpenApiSchema { AllOf = new List<IOpenApiSchema> { new OpenApiSchemaReference("resource"), } } },
        };

        resourceSchema.Properties = properties;

        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["resource/{id}"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                AllOf = new List<IOpenApiSchema>()
                                                {
                                                    new OpenApiSchemaReference("resource"),
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                },
            },
        };
        document.AddComponent("resource", resourceSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        builder.SetOpenApiDocument(document);
        var codeModel = builder.CreateSourceModel(node);
        var resourceClass = codeModel.FindNamespaceByName("ApiSdk.models").FindChildByName<CodeClass>("resource");
        var itemsNS = codeModel.FindNamespaceByName("ApiSdk.resource.item");
        var responseClass = itemsNS.FindChildByName<CodeClass>("ResourceResponse");


        Assert.NotNull(resourceClass);
        Assert.Null(responseClass);
    }
    [Fact]
    public void MapsTime()
    {
        var node = OpenApiUrlTreeNode.Create();
        node.Attach("tasks", new OpenApiPathItem
        {
            Operations = new()
            {
                [NetHttpMethod.Get] = new OpenApiOperation
                {
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Object,
                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                            {
                                                "progress", new OpenApiSchema{
                                                    Type = JsonSchemaType.String,
                                                    Format = "time"
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }, "default");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var codeModel = builder.CreateSourceModel(node);
        var progressProp = codeModel.FindChildByName<CodeProperty>("progress");
        Assert.Equal("TimeOnly", progressProp.Type.Name);
    }
    [Fact]
    public void MapsDate()
    {
        var node = OpenApiUrlTreeNode.Create();
        node.Attach("tasks", new OpenApiPathItem
        {
            Operations = new()
            {
                [NetHttpMethod.Get] = new OpenApiOperation
                {
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Object,
                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                            {
                                                "progress", new OpenApiSchema{
                                                    Type = JsonSchemaType.String,
                                                    Format = "date"
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }, "default");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var codeModel = builder.CreateSourceModel(node);
        var progressProp = codeModel.FindChildByName<CodeProperty>("progress");
        Assert.Equal("DateOnly", progressProp.Type.Name);
    }
    [Fact]
    public void MapsDuration()
    {
        var node = OpenApiUrlTreeNode.Create();
        node.Attach("tasks", new OpenApiPathItem
        {
            Operations = new()
            {
                [NetHttpMethod.Get] = new OpenApiOperation
                {
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Object,
                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                            {
                                                "progress", new OpenApiSchema{
                                                    Type = JsonSchemaType.String,
                                                    Format = "duration"
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }, "default");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var codeModel = builder.CreateSourceModel(node);
        var progressProp = codeModel.FindChildByName<CodeProperty>("progress");
        Assert.Equal("TimeSpan", progressProp.Type.Name);
    }
    [Fact]
    public void AddsErrorMapping()
    {
        var node = OpenApiUrlTreeNode.Create();
        node.Attach("tasks", new OpenApiPathItem
        {
            Operations = new()
            {
                [NetHttpMethod.Get] = new OpenApiOperation
                {
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Object,
                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                            {
                                                "progress", new OpenApiSchema{
                                                    Type = JsonSchemaType.String,
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        },
                        ["4XX"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Object,
                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                            {
                                                "errorId", new OpenApiSchema{
                                                    Type = JsonSchemaType.String,
                                                    Extensions = new Dictionary<string, IOpenApiExtension>
                                                    {
                                                        { OpenApiPrimaryErrorMessageExtension.Name,
                                                                new OpenApiPrimaryErrorMessageExtension {
                                                                    IsPrimaryErrorMessage = true
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        },
                        ["5XX"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Object,
                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                            {
                                                "serviceErrorId", new OpenApiSchema{
                                                    Type = JsonSchemaType.String,
                                                    Extensions = new Dictionary<string, IOpenApiExtension>
                                                    {
                                                        { OpenApiPrimaryErrorMessageExtension.Name,
                                                                new OpenApiPrimaryErrorMessageExtension {
                                                                    IsPrimaryErrorMessage = true
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        },
                        ["402"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.String
                                    }
                                }
                            }
                        },
                        ["401"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Object,
                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                            {
                                                "authenticationRealm", new OpenApiSchema{
                                                    Type = JsonSchemaType.String,
                                                    Extensions = new Dictionary<string, IOpenApiExtension>
                                                    {
                                                        { OpenApiPrimaryErrorMessageExtension.Name,
                                                                new OpenApiPrimaryErrorMessageExtension {
                                                                    IsPrimaryErrorMessage = true
                                                            }
                                                        }
                                                    }
                                                }
                                            },
                                            {
                                                "authenticationCode", new OpenApiSchema{
                                                    Type = JsonSchemaType.String,
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }, "default");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var codeModel = builder.CreateSourceModel(node);
        var executorMethod = codeModel.FindChildByName<CodeMethod>("get");
        Assert.NotNull(executorMethod);
        Assert.NotEmpty(executorMethod.ErrorMappings);
        var keys = executorMethod.ErrorMappings.Select(x => x.Key).ToHashSet();
        Assert.Contains("4XX", keys);
        Assert.Contains("401", keys);
        Assert.DoesNotContain("402", keys);
        Assert.Contains("5XX", keys);
        var errorType401 = codeModel.FindChildByName<CodeClass>("tasks401Error");
        Assert.NotNull(errorType401);
        Assert.True(errorType401.IsErrorDefinition);
        var error401Property = errorType401.FindChildByName<CodeProperty>("authenticationCode", false);
        Assert.NotNull(error401Property);
        Assert.False(error401Property.IsPrimaryErrorMessage);
        var errorType401MainProperty = errorType401.FindChildByName<CodeProperty>("authenticationRealm", false);
        Assert.NotNull(errorType401MainProperty);
        Assert.True(errorType401MainProperty.IsPrimaryErrorMessage);
        var errorType4XX = codeModel.FindChildByName<CodeClass>("tasks4XXError");
        Assert.NotNull(errorType4XX);
        Assert.True(errorType4XX.IsErrorDefinition);
        var errorType4XXProperty = errorType4XX.FindChildByName<CodeProperty>("errorId", false);
        Assert.NotNull(errorType4XXProperty);
        Assert.True(errorType4XXProperty.IsPrimaryErrorMessage);
        var errorType5XX = codeModel.FindChildByName<CodeClass>("tasks5XXError");
        Assert.NotNull(errorType5XX);
        Assert.True(errorType5XX.IsErrorDefinition);
        var errorType5XXProperty = errorType5XX.FindChildByName<CodeProperty>("serviceErrorId", false);
        Assert.NotNull(errorType5XXProperty);
        Assert.True(errorType5XXProperty.IsPrimaryErrorMessage);
    }
    [Fact]
    public void IgnoresErrorCodesWithNoSchema()
    {
        var node = OpenApiUrlTreeNode.Create();
        node.Attach("tasks", new OpenApiPathItem
        {
            Operations = new()
            {
                [NetHttpMethod.Get] = new OpenApiOperation
                {
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType
                                {
                                    Schema = new OpenApiSchema
                                    {
                                        Type = JsonSchemaType.Object,
                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                            {
                                                "progress", new OpenApiSchema{
                                                    Type = JsonSchemaType.String,
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        },
                        ["4XX"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType()
                            }
                        },
                        ["5XX"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType()
                            }
                        },
                        ["401"] = new OpenApiResponse
                        {
                            Content = new Dictionary<string, IOpenApiMediaType>()
                            {
                                ["application/json"] = new OpenApiMediaType()
                            }
                        }
                    }
                }
            }
        }, "default");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var codeModel = builder.CreateSourceModel(node);
        var executorMethod = codeModel.FindChildByName<CodeMethod>("get");
        Assert.NotNull(executorMethod);
        Assert.Empty(executorMethod.ErrorMappings);
    }
    [Fact]
    public void DoesntAddSuffixesToErrorTypesWhenComponents()
    {
        var errorSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "errorId", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var errorResponse = new OpenApiResponse
        {
            Content = new Dictionary<string, IOpenApiMediaType>()
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("microsoft.graph.error")
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["tasks"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                Type = JsonSchemaType.Object,
                                                Properties = new Dictionary<string, IOpenApiSchema> {
                                                    {
                                                        "progress", new OpenApiSchema{
                                                            Type = JsonSchemaType.String,
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                },
                                ["4XX"] = new OpenApiResponseReference("microsoft.graph.error"),
                                ["5XX"] = new OpenApiResponseReference("microsoft.graph.error"),
                                ["401"] = new OpenApiResponseReference("microsoft.graph.error")
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("microsoft.graph.error", errorSchema);
        document.AddComponent("microsoft.graph.error", errorResponse);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var executorMethod = codeModel.FindChildByName<CodeMethod>("get");
        Assert.NotNull(executorMethod);
        Assert.NotEmpty(executorMethod.ErrorMappings);
        var keys = executorMethod.ErrorMappings.Select(x => x.Key).ToHashSet();
        Assert.Contains("4XX", keys);
        Assert.Contains("401", keys);
        Assert.Contains("5XX", keys);
        var errorType = codeModel.FindChildByName<CodeClass>("Error");
        Assert.NotNull(errorType);
        Assert.True(errorType.IsErrorDefinition);
        Assert.NotNull(errorType.FindChildByName<CodeProperty>("errorId"));

        Assert.Null(codeModel.FindChildByName<CodeClass>("tasks401Error"));
        Assert.Null(codeModel.FindChildByName<CodeClass>("tasks4XXError"));
        Assert.Null(codeModel.FindChildByName<CodeClass>("tasks5XXError"));
    }
    private const string ErrorSchemaWithDiscriminatedErrorChildDocument = @"openapi: 3.0.3
info:
  title: Example API
  version: 1.0.0
servers:
  - url: https://localhost:8080
paths:
  /messages:
    post:
      responses:
        '204':
          description: no content
        '400':
          $ref: '#/components/responses/Error400'
        '500':
          $ref: '#/components/responses/Error500'
components:
  schemas:
    SrsError:
      type: object
      required:
        - type
      properties:
        type:
          type: string
        message:
          type: string
      discriminator:
        propertyName: type
        mapping:
          InvalidMessage: '#/components/schemas/InvalidMessage'
          InternalSRSError: '#/components/schemas/InternalSRSError'
    InvalidMessage:
      allOf:
        - $ref: '#/components/schemas/SrsError'
        - type: object
          properties:
            veto:
              type: string
    InternalSRSError:
      allOf:
        - $ref: '#/components/schemas/SrsError'
        - type: object
          properties:
            detail:
              type: string
  responses:
    Error400:
      description: bad request
      content:
        application/json:
          schema:
            $ref: '#/components/schemas/SrsError'
    Error500:
      description: internal server error
      content:
        application/json:
          schema:
            $ref: '#/components/schemas/InternalSRSError'";
    private const string ErrorSchemaDerivingFromNonErrorBaseDocument = @"openapi: 3.0.3
info:
  title: Example API
  version: 1.0.0
servers:
  - url: https://localhost:8080
paths:
  /messages:
    post:
      responses:
        '200':
          description: ok
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/Audited'
        '400':
          description: bad request
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/ValidationFailure'
components:
  schemas:
    Audited:
      type: object
      properties:
        createdAt:
          type: string
    ValidationFailure:
      allOf:
        - $ref: '#/components/schemas/Audited'
        - type: object
          properties:
            reason:
              type: string";
    [Fact]
    public async Task KeepsErrorDefinitionDerivingFromANonErrorBaseAsync()
    {
        // an error-response schema whose only ancestry is a plain base class must keep its
        // error role: only deriving from another error definition may unmark it
        await using var fs = await GetDocumentStreamAsync(ErrorSchemaDerivingFromNonErrorBaseDocument);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ApiRootUrl = "https://localhost" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var baseClass = codeModel.FindChildByName<CodeClass>("Audited");
        Assert.NotNull(baseClass);
        Assert.False(baseClass.IsErrorDefinition);
        var errorClass = codeModel.FindChildByName<CodeClass>("ValidationFailure");
        Assert.NotNull(errorClass);
        Assert.True(errorClass.IsErrorDefinition);
        Assert.Equal(baseClass, errorClass.StartBlock.Inherits?.TypeDefinition);
        var executorMethod = codeModel.FindChildByName<CodeMethod>("post");
        Assert.NotNull(executorMethod);
        Assert.Equal(errorClass, (executorMethod.ErrorMappings.FirstOrDefault(static x => "400".Equals(x.Key, StringComparison.OrdinalIgnoreCase)).Value as CodeType)?.TypeDefinition);
    }
    [Fact]
    public async Task DoesntMarkErrorDefinitionDerivingFromAnotherErrorDefinitionAsync()
    {
        await using var fs = await GetDocumentStreamAsync(ErrorSchemaWithDiscriminatedErrorChildDocument);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ApiRootUrl = "https://localhost" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var parentClass = codeModel.FindChildByName<CodeClass>("SrsError");
        Assert.NotNull(parentClass);
        Assert.True(parentClass.IsErrorDefinition);
        Assert.Contains(parentClass.DiscriminatorInformation.DiscriminatorMappings, static x => "InternalSRSError".Equals(x.Key, StringComparison.OrdinalIgnoreCase));
        var dualRoleChildClass = codeModel.FindChildByName<CodeClass>("InternalSRSError");
        Assert.NotNull(dualRoleChildClass);
        Assert.False(dualRoleChildClass.IsErrorDefinition); // it derives from the error definition through its parent
        Assert.Equal(parentClass, dualRoleChildClass.StartBlock.Inherits?.TypeDefinition);
        var singleRoleChildClass = codeModel.FindChildByName<CodeClass>("InvalidMessage");
        Assert.NotNull(singleRoleChildClass);
        Assert.False(singleRoleChildClass.IsErrorDefinition);
        Assert.Equal(parentClass, singleRoleChildClass.StartBlock.Inherits?.TypeDefinition);
        var executorMethod = codeModel.FindChildByName<CodeMethod>("post");
        Assert.NotNull(executorMethod);
        Assert.Equal(parentClass, (executorMethod.ErrorMappings.FirstOrDefault(static x => "400".Equals(x.Key, StringComparison.OrdinalIgnoreCase)).Value as CodeType)?.TypeDefinition);
        Assert.Equal(dualRoleChildClass, (executorMethod.ErrorMappings.FirstOrDefault(static x => "500".Equals(x.Key, StringComparison.OrdinalIgnoreCase)).Value as CodeType)?.TypeDefinition);
    }
    [Theory]
    [InlineData(GenerationLanguage.CSharp)]
    [InlineData(GenerationLanguage.Java)]
    [InlineData(GenerationLanguage.Python)]
    [InlineData(GenerationLanguage.PHP)]
    [InlineData(GenerationLanguage.Go)]
    public async Task KeepsBaseClassOfErrorDefinitionDerivingFromAnotherErrorDefinitionAsync(GenerationLanguage language)
    {
        await using var fs = await GetDocumentStreamAsync(ErrorSchemaWithDiscriminatedErrorChildDocument);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var generationConfiguration = new GenerationConfiguration { ClientClassName = "TestClient", ApiRootUrl = "https://localhost", Language = language };
        var builder = new KiotaBuilder(mockLogger.Object, generationConfiguration, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        await builder.ApplyLanguageRefinementAsync(generationConfiguration, codeModel, TestContext.Current.CancellationToken);
        var parentClass = codeModel.FindChildByName<CodeClass>("SrsError");
        Assert.NotNull(parentClass);
        Assert.True(parentClass.IsErrorDefinition);
        Assert.NotNull(parentClass.StartBlock.Inherits);
        Assert.True(parentClass.StartBlock.Inherits.IsExternal); // the language specific base error class
        var dualRoleChildClass = codeModel.FindChildByName<CodeClass>("InternalSRSError");
        Assert.NotNull(dualRoleChildClass);
        Assert.Equal(parentClass, dualRoleChildClass.StartBlock.Inherits?.TypeDefinition); // and not the language specific base error class
        var singleRoleChildClass = codeModel.FindChildByName<CodeClass>("InvalidMessage");
        Assert.NotNull(singleRoleChildClass);
        Assert.Equal(parentClass, singleRoleChildClass.StartBlock.Inherits?.TypeDefinition);
    }
    [Fact]
    public void UsesDefaultAs4XXAnd5XXWhenAbsent()
    {
        var errorSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "errorId", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var errorResponse = new OpenApiResponse
        {
            Content = new Dictionary<string, IOpenApiMediaType>()
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("microsoft.graph.error")
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["tasks"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                Type = JsonSchemaType.Object,
                                                Properties = new Dictionary<string, IOpenApiSchema> {
                                                    {
                                                        "progress", new OpenApiSchema{
                                                            Type = JsonSchemaType.String,
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                },
                                ["default"] = new OpenApiResponseReference("microsoft.graph.error"),
                                ["401"] = new OpenApiResponseReference("microsoft.graph.error")
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("microsoft.graph.error", errorSchema);
        document.AddComponent("microsoft.graph.error", errorResponse);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var executorMethod = codeModel.FindChildByName<CodeMethod>("get");
        Assert.NotNull(executorMethod);
        Assert.NotEmpty(executorMethod.ErrorMappings);
        var keys = executorMethod.ErrorMappings.Select(static x => x.Key).ToHashSet();
        Assert.Contains("4XX", keys);
        Assert.Contains("401", keys);
        Assert.Contains("5XX", keys);
        var errorType = codeModel.FindChildByName<CodeClass>("Error");
        Assert.NotNull(errorType);
        Assert.True(errorType.IsErrorDefinition);
        Assert.NotNull(errorType.FindChildByName<CodeProperty>("errorId"));

        Assert.Null(codeModel.FindChildByName<CodeClass>("tasks401Error"));
        Assert.Null(codeModel.FindChildByName<CodeClass>("tasks4XXError"));
        Assert.Null(codeModel.FindChildByName<CodeClass>("tasks5XXError"));
    }
    [Fact]
    public void DoesntAddPropertyHolderOnNonAdditionalModels()
    {
        var weatherForecastSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AdditionalPropertiesAllowed = false,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "date", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Format = "date-time"
                    }
                },
                {
                    "temperature", new OpenApiSchema {
                        Type = JsonSchemaType.Integer,
                        Format = "int32"
                    }
                }
            },
        };
        var weatherForecastResponse = new OpenApiResponse
        {
            Content = new Dictionary<string, IOpenApiMediaType>()
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("weatherForecast")
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["weatherforecast"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponseReference("weatherForecastResponse")
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("weatherForecast", weatherForecastSchema);
        document.AddComponent("weatherForecastResponse", weatherForecastResponse);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var weatherType = codeModel.FindChildByName<CodeClass>("WeatherForecast");
        Assert.NotNull(weatherType);
        Assert.DoesNotContain(weatherType.StartBlock.Implements, x => x.Name.Equals("IAdditionalDataHolder", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(weatherType.Properties, x => x.IsOfKind(CodePropertyKind.AdditionalData));
    }
    [Fact]
    public void AddPropertyHolderOnAdditionalPropertiesSchema()
    {
        var weatherForecastSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AdditionalPropertiesAllowed = false,
            AdditionalProperties = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
            },
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "date", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Format = "date-time"
                    }
                },
                {
                    "temperature", new OpenApiSchema {
                        Type = JsonSchemaType.Integer,
                        Format = "int32"
                    }
                }
            },
        };
        var weatherForecastResponse = new OpenApiResponse
        {
            Content = new Dictionary<string, IOpenApiMediaType>()
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("weatherForecast")
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["weatherforecast"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponseReference("weatherForecastResponse")
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("weatherForecast", weatherForecastSchema);
        document.AddComponent("weatherForecastResponse", weatherForecastResponse);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var weatherType = codeModel.FindChildByName<CodeClass>("WeatherForecast");
        Assert.NotNull(weatherType);
        Assert.Contains(weatherType.StartBlock.Implements, x => x.Name.Equals("IAdditionalDataHolder", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(weatherType.Properties, x => x.IsOfKind(CodePropertyKind.AdditionalData));
    }
    [Fact]
    public void SquishesLonelyNullables()
    {
        var uploadSessionSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AdditionalPropertiesAllowed = false,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "date", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Format = "date-time"
                    }
                },
                {
                    "temperature", new OpenApiSchema {
                        Type = JsonSchemaType.Integer,
                        Format = "int32"
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["createUploadSession"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                AnyOf = new List<IOpenApiSchema> {
                                                    new OpenApiSchemaReference("microsoft.graph.uploadSession")
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("microsoft.graph.uploadSession", uploadSessionSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var responseClass = codeModel.FindChildByName<CodeClass>("CreateUploadSessionResponse");
        Assert.Null(responseClass);
        var sessionClass = codeModel.FindChildByName<CodeClass>("UploadSession");
        Assert.NotNull(sessionClass);
        var requestBuilderClass = codeModel.FindChildByName<CodeClass>("createUploadSessionRequestBuilder");
        Assert.NotNull(requestBuilderClass);
        var executorMethod = requestBuilderClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(executorMethod);
        Assert.True(executorMethod.ReturnType is CodeType); // not union
        Assert.Null(codeModel.FindChildByName<CodeClass>("createUploadSessionResponseMember1"));
    }
    [Fact]
    public void SquishesLonelyNullablesBothAnyOf()
    {
        var uploadSessionSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AdditionalPropertiesAllowed = false,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "date", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Format = "date-time"
                    }
                },
                {
                    "temperature", new OpenApiSchema {
                        Type = JsonSchemaType.Integer,
                        Format = "int32"
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["createUploadSession"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                AnyOf = new List<IOpenApiSchema> {
                                                    new OpenApiSchemaReference("microsoft.graph.uploadSession"),
                                                    new OpenApiSchema {
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("microsoft.graph.uploadSession", uploadSessionSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var responseClass = codeModel.FindChildByName<CodeClass>("CreateUploadSessionResponse");
        Assert.Null(responseClass);
        var sessionClass = codeModel.FindChildByName<CodeClass>("UploadSession");
        Assert.NotNull(sessionClass);
        var requestBuilderClass = codeModel.FindChildByName<CodeClass>("createUploadSessionRequestBuilder");
        Assert.NotNull(requestBuilderClass);
        var executorMethod = requestBuilderClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(executorMethod);
        Assert.True(executorMethod.ReturnType is CodeType); // not union
        Assert.Null(codeModel.FindChildByName<CodeClass>("createUploadSessionResponseMember1"));
    }
    [Fact]
    public void SupportsArraysInComposedTypes()
    {
        var anyOfSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AdditionalPropertiesAllowed = false,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "date", new OpenApiSchema {
                        AnyOf = [
                            new OpenApiSchema {
                                Type = JsonSchemaType.String,
                            },
                            new OpenApiSchema {
                                Type = JsonSchemaType.Array,
                                Items = new OpenApiSchema {
                                    Type = JsonSchemaType.String,
                                },
                            },
                        ]
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["createUploadSession"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("anyOfNullable")
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("anyOfNullable", anyOfSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var anyOfClass = codeModel.FindChildByName<CodeClass>("anyOfNullable");
        Assert.NotNull(anyOfClass);
        var dateProperty = anyOfClass.FindChildByName<CodeProperty>("date", false);
        Assert.NotNull(dateProperty);
        if (dateProperty.Type is not CodeIntersectionType unionType)
            Assert.Fail("Date property type is not a union type");
        else
        {
            Assert.Equal(2, unionType.Types.Count());
            Assert.Contains(unionType.Types, x => x.Name.Equals("string", StringComparison.OrdinalIgnoreCase) && x.CollectionKind is CodeTypeBase.CodeTypeCollectionKind.None);
            Assert.Contains(unionType.Types, x => x.Name.Equals("string", StringComparison.OrdinalIgnoreCase) && x.CollectionKind is CodeTypeBase.CodeTypeCollectionKind.Complex);
        }
    }
    [Fact]
    public void SupportsNullableAnyOf()
    {
        var anyOfSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AdditionalPropertiesAllowed = false,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "date", new OpenApiSchema {
                        AnyOf = [
                            new OpenApiSchema {
                                Type = JsonSchemaType.String,
                            },
                            new OpenApiSchema {
                                Type = JsonSchemaType.Number,
                                Format = "int64",
                            }
                        ]
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["createUploadSession"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("anyOfNullable")
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("anyOfNullable", anyOfSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var anyOfClass = codeModel.FindChildByName<CodeClass>("anyOfNullable");
        Assert.NotNull(anyOfClass);
        var dateProperty = anyOfClass.FindChildByName<CodeProperty>("date", false);
        Assert.NotNull(dateProperty);
        if (dateProperty.Type is not CodeIntersectionType unionType)
            Assert.Fail("Date property type is not a union type");
        else
        {
            Assert.Equal(2, unionType.Types.Count());
            Assert.Contains(unionType.Types, x => x.Name.Equals("string", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(unionType.Types, x => x.Name.Equals("int64", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void SquishesNullableOneOfReferenceProperty()
    {
        // ASP.NET Core 10 emits nullable reference types as a oneOf with the target type and a { type: null } branch.
        var childSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                { "id", new OpenApiSchema { Type = JsonSchemaType.String } }
            },
        };
        var parentSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "child", new OpenApiSchema {
                        OneOf = [
                            new OpenApiSchemaReference("child"),
                            new OpenApiSchema { Type = JsonSchemaType.Null }
                        ]
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["thing"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("parent")
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("child", childSchema);
        document.AddComponent("parent", parentSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var parentClass = codeModel.FindChildByName<CodeClass>("parent");
        Assert.NotNull(parentClass);
        var childProperty = parentClass.FindChildByName<CodeProperty>("child", false);
        Assert.NotNull(childProperty);
        // the oneOf nullable wrapper must be squished to the plain target type, not a union/composed wrapper
        Assert.False(childProperty.Type is CodeComposedTypeBase);
        Assert.Equal("child", childProperty.Type.Name, StringComparer.OrdinalIgnoreCase);
        // no spurious composed-type wrapper or null-branch member class should be generated
        Assert.Null(codeModel.FindChildByName<CodeClass>("parent_child"));
        Assert.Null(codeModel.FindChildByName<CodeClass>("parent_childMember1"));
    }

    [Fact]
    public void SquishesNullableOneOfReferencePropertyNullBranchFirst()
    {
        // Branch order independence: the { type: null } branch appears before the target reference.
        var childSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                { "id", new OpenApiSchema { Type = JsonSchemaType.String } }
            },
        };
        var parentSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "child", new OpenApiSchema {
                        OneOf = [
                            new OpenApiSchema { Type = JsonSchemaType.Null },
                            new OpenApiSchemaReference("child")
                        ]
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["thing"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("parent")
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("child", childSchema);
        document.AddComponent("parent", parentSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var parentClass = codeModel.FindChildByName<CodeClass>("parent");
        Assert.NotNull(parentClass);
        var childProperty = parentClass.FindChildByName<CodeProperty>("child", false);
        Assert.NotNull(childProperty);
        Assert.False(childProperty.Type is CodeComposedTypeBase);
        Assert.Equal("child", childProperty.Type.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Null(codeModel.FindChildByName<CodeClass>("parent_childMember1"));
    }

    [Fact]
    public void SquishesLonelyNullablesOneOf()
    {
        // Response-level oneOf nullable wrapper should collapse to the target type, not a union return type.
        var uploadSessionSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AdditionalPropertiesAllowed = false,
            Properties = new Dictionary<string, IOpenApiSchema> {
                { "date", new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" } },
                { "temperature", new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" } }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["createUploadSession"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                OneOf = new List<IOpenApiSchema> {
                                                    new OpenApiSchemaReference("microsoft.graph.uploadSession"),
                                                    new OpenApiSchema { Type = JsonSchemaType.Null }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("microsoft.graph.uploadSession", uploadSessionSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var sessionClass = codeModel.FindChildByName<CodeClass>("UploadSession");
        Assert.NotNull(sessionClass);
        var requestBuilderClass = codeModel.FindChildByName<CodeClass>("createUploadSessionRequestBuilder");
        Assert.NotNull(requestBuilderClass);
        var executorMethod = requestBuilderClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(executorMethod);
        Assert.True(executorMethod.ReturnType is CodeType); // not union
        Assert.Null(codeModel.FindChildByName<CodeClass>("createUploadSessionResponseMember1"));
    }

    [Fact]
    public void PreservesMultiMemberOneOfWithNull()
    {
        // A genuine multi-branch oneOf that also includes null must remain a union type (no accidental collapse).
        var oneOfSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AdditionalPropertiesAllowed = false,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "date", new OpenApiSchema {
                        OneOf = [
                            new OpenApiSchema { Type = JsonSchemaType.String },
                            new OpenApiSchema { Type = JsonSchemaType.Number, Format = "int64" },
                            new OpenApiSchema { Type = JsonSchemaType.Null }
                        ]
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["createUploadSession"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("oneOfNullable")
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("oneOfNullable", oneOfSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        builder.SetOpenApiDocument(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var oneOfClass = codeModel.FindChildByName<CodeClass>("oneOfNullable");
        Assert.NotNull(oneOfClass);
        var dateProperty = oneOfClass.FindChildByName<CodeProperty>("date", false);
        Assert.NotNull(dateProperty);
        if (dateProperty.Type is not CodeUnionType unionType)
            Assert.Fail("Date property type is not a union type");
        else
        {
            // the union must be preserved (not collapsed) and still expose the real branches
            Assert.Contains(unionType.Types, x => x.Name.Equals("string", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(unionType.Types, x => x.Name.Equals("int64", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void AddsDiscriminatorMappings()
    {
        var entitySchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {
                    "@odata.type", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Default = "#microsoft.graph.entity"
                    }
                }
            },
            Required = new HashSet<string> {
                "@odata.type"
            },
            Discriminator = new()
            {
                PropertyName = "@odata.type",
                Mapping = new Dictionary<string, OpenApiSchemaReference> {
                    {
                        "#microsoft.graph.directoryObject", new OpenApiSchemaReference("microsoft.graph.directoryObject")
                    }
                }
            },
        };
        var directoryObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "tenant", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {   "@odata.type", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Default = "#microsoft.graph.directoryObject"
                    }
                }
            },
            AllOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("microsoft.graph.entity")
            },
        };
        var directoryObjects = new OpenApiResponse
        {
            Content = new Dictionary<string, IOpenApiMediaType>()
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("microsoft.graph.entity")
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["objects"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponseReference("microsoft.graph.directoryObjects"),
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("microsoft.graph.entity", entitySchema);
        document.AddComponent("microsoft.graph.directoryObject", directoryObjectSchema);
        document.AddComponent("microsoft.graph.directoryObjects", directoryObjects);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var entityClass = codeModel.FindChildByName<CodeClass>("entity");
        var directoryObjectClass = codeModel.FindChildByName<CodeClass>("directoryObject");
        Assert.NotNull(entityClass);
        var factoryMethod = entityClass.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(x => x.IsOfKind(CodeMethodKind.Factory));
        Assert.NotNull(factoryMethod);
        Assert.Equal("@odata.type", entityClass.DiscriminatorInformation.DiscriminatorPropertyName);
        Assert.Single(entityClass.DiscriminatorInformation.DiscriminatorMappings);
        var doFactoryMethod = directoryObjectClass.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(x => x.IsOfKind(CodeMethodKind.Factory));
        Assert.NotNull(doFactoryMethod);
        Assert.Empty(directoryObjectClass.DiscriminatorInformation.DiscriminatorMappings);
        if (entityClass.DiscriminatorInformation?.GetDiscriminatorMappingValue("#microsoft.graph.directoryObject") is not CodeType castType)
            throw new InvalidOperationException("Discriminator mapping value is not a CodeType");
        Assert.NotNull(castType.TypeDefinition);
        Assert.Equal(directoryObjectClass, castType.TypeDefinition);
        var doTypeProperty = directoryObjectClass.Properties.First(static x => x.Name.Equals("ODataType", StringComparison.OrdinalIgnoreCase));
        Assert.True(doTypeProperty.ExistsInBaseType);
        Assert.Equal("\"#microsoft.graph.directoryObject\"", doTypeProperty.DefaultValue);
    }
    [Fact]
    public void DoesntAddDiscriminatorMappingsOfNonDerivedTypes()
    {
        var entitySchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {
                    "@odata.type", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Default = "#microsoft.graph.entity"
                    }
                }
            },
            Required = new HashSet<string> {
                "@odata.type"
            },
            Discriminator = new()
            {
                PropertyName = "@odata.type",
                Mapping = new Dictionary<string, OpenApiSchemaReference> {
                    {
                        "#microsoft.graph.directoryObject", new OpenApiSchemaReference("microsoft.graph.directoryObject")
                    },
                    {
                        "#microsoft.graph.file", new OpenApiSchemaReference("microsoft.graph.file")
                    }
                }
            },
        };
        var directoryObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "tenant", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {   "@odata.type", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Default = "#microsoft.graph.directoryObject"
                    }
                }
            },
            AllOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("microsoft.graph.entity")
            },
        };
        var fileSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "tenant", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {   "@odata.type", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Default = "#microsoft.graph.file"
                    }
                }
            },
        };
        var directoryObjects = new OpenApiResponse()
        {
            Content = new Dictionary<string, IOpenApiMediaType>()
            {
                ["application/json"] = new OpenApiMediaType()
                {
                    Schema = new OpenApiSchemaReference("microsoft.graph.entity")
                }
            },
        };
        var document = new OpenApiDocument()
        {
            Paths = new OpenApiPaths()
            {
                ["objects"] = new OpenApiPathItem()
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation()
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponseReference("microsoft.graph.directoryObjects"),
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("microsoft.graph.entity", entitySchema);
        document.AddComponent("microsoft.graph.directoryObject", directoryObjectSchema);
        document.AddComponent("microsoft.graph.file", fileSchema);
        document.AddComponent("microsoft.graph.directoryObjects", directoryObjects);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration() { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var entityClass = codeModel.FindChildByName<CodeClass>("entity", true);
        Assert.NotNull(entityClass);
        Assert.NotNull(codeModel.FindChildByName<CodeClass>("directoryObject", true));
        var factoryMethod = entityClass.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(x => x.IsOfKind(CodeMethodKind.Factory));
        Assert.NotNull(factoryMethod);
        Assert.Equal("@odata.type", entityClass.DiscriminatorInformation.DiscriminatorPropertyName);
        Assert.Single(entityClass.DiscriminatorInformation.DiscriminatorMappings);
    }
    [Fact]
    public async Task AddsDiscriminatorMappingsOneOfImplicitAsync()
    {
        var entitySchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {
                    "@odata.type", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Default = "microsoft.graph.entity"
                    }
                }
            },
            Required = new HashSet<string> {
                "@odata.type"
            },
            Discriminator = new()
            {
                PropertyName = "@odata.type",
            },
        };
        var directoryObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "tenant", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {   "@odata.type", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Default = "microsoft.graph.directoryObject"
                    }
                }
            },
            Required = new HashSet<string> {
                "@odata.type"
            },
        };
        var directoryObjectsResponse = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            OneOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("microsoft.graph.entity"),
                new OpenApiSchemaReference("microsoft.graph.directoryObject")
            },
        };
        var directoryObjects = new OpenApiResponse
        {
            Content = new Dictionary<string, IOpenApiMediaType>()
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("microsoft.graph.directoryObjects")
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["objects"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponseReference("microsoft.graph.directoryObjects"),
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("microsoft.graph.entity", entitySchema);
        document.AddComponent("microsoft.graph.directoryObject", directoryObjectSchema);
        document.AddComponent("microsoft.graph.directoryObjects", directoryObjectsResponse);
        document.AddComponent("microsoft.graph.directoryObjects", directoryObjects);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var config = new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" };
        var builder = new KiotaBuilder(mockLogger.Object, config, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        await builder.ApplyLanguageRefinementAsync(config, codeModel, TestContext.Current.CancellationToken);
        var entityClass = codeModel.FindChildByName<CodeClass>("entity");
        var directoryObjectsClass = codeModel.FindChildByName<CodeClass>("directoryObjects");
        Assert.NotNull(entityClass);
        Assert.NotNull(directoryObjectsClass);
        var factoryMethod = entityClass.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(x => x.IsOfKind(CodeMethodKind.Factory));
        Assert.NotNull(factoryMethod);
        Assert.Equal("@odata.type", entityClass.DiscriminatorInformation.DiscriminatorPropertyName);
        Assert.Empty(entityClass.DiscriminatorInformation.DiscriminatorMappings);
        var doFactoryMethod = directoryObjectsClass.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.Factory));
        Assert.NotNull(doFactoryMethod);
        Assert.Equal(2, directoryObjectsClass.DiscriminatorInformation.DiscriminatorMappings.Count());
    }
    [Fact]
    public async Task AddsDiscriminatorMappingsAllOfImplicitAsync()
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["objects"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponseReference("microsoft.graph.directoryObjects"),
                            }
                        }
                    }
                }
            },
        };
        var entitySchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {
                    "@odata.type", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Default = "#microsoft.graph.entity"
                    }
                }
            },
            Required = new HashSet<string> {
                "@odata.type"
            },
            Discriminator = new()
            {
                PropertyName = "@odata.type",
            },
        };
        var directoryObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AllOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("microsoft.graph.entity", document),
                new OpenApiSchema {
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        {
                            "tenant", new OpenApiSchema {
                                Type = JsonSchemaType.String
                            }
                        },
                        {   "@odata.type", new OpenApiSchema {
                                Type = JsonSchemaType.String,
                                Default = "microsoft.graph.directoryObject"
                            }
                        }
                    },
                    Required = new HashSet<string> {
                        "@odata.type"
                    }
                }
            },
        };
        var userSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AllOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("microsoft.graph.directoryObject", document),
                new OpenApiSchema {
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        {
                            "firstName", new OpenApiSchema {
                                Type = JsonSchemaType.String
                            }
                        },
                        {   "@odata.type", new OpenApiSchema {
                                Type = JsonSchemaType.String,
                                Default = "microsoft.graph.firstName"
                            }
                        }
                    },
                    Required = new HashSet<string> {
                        "@odata.type"
                    }
                }
            },
        };
        var directoryObjects = new OpenApiResponse
        {
            Content = new Dictionary<string, IOpenApiMediaType>()
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("microsoft.graph.directoryObject", document)
                }
            },
        };

        document.AddComponent("microsoft.graph.entity", entitySchema);
        document.AddComponent("microsoft.graph.directoryObject", directoryObjectSchema);
        document.AddComponent("microsoft.graph.user", userSchema);
        document.AddComponent("microsoft.graph.directoryObjects", directoryObjects);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var config = new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" };
        var builder = new KiotaBuilder(mockLogger.Object, config, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        await builder.ApplyLanguageRefinementAsync(config, codeModel, TestContext.Current.CancellationToken);
        var entityClass = codeModel.FindChildByName<CodeClass>("entity");
        var directoryObjectClass = codeModel.FindChildByName<CodeClass>("directoryObject");
        var userClass = codeModel.FindChildByName<CodeClass>("user");
        mockLogger.Verify(logger => logger.Log(
                It.Is<LogLevel>(logLevel => logLevel == LogLevel.Warning),
                It.Is<EventId>(eventId => eventId.Id == 0),
                It.Is<It.IsAnyType>((@object, @type) => @object.ToString().Contains(" is not inherited from ", StringComparison.OrdinalIgnoreCase) && @type.Name == "FormattedLogValues"),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception, string>>()),
            Times.Never);
        Assert.NotNull(entityClass);
        Assert.NotNull(directoryObjectClass);
        Assert.NotNull(userClass);
        var factoryMethod = entityClass.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(x => x.IsOfKind(CodeMethodKind.Factory));
        Assert.NotNull(factoryMethod);
        Assert.Equal("@odata.type", entityClass.DiscriminatorInformation.DiscriminatorPropertyName);
        Assert.Equal(2, entityClass.DiscriminatorInformation.DiscriminatorMappings.Count());
        Assert.Contains("microsoft.graph.directoryObject", entityClass.DiscriminatorInformation.DiscriminatorMappings.Select(static x => x.Key));
        Assert.Contains("microsoft.graph.user", entityClass.DiscriminatorInformation.DiscriminatorMappings.Select(static x => x.Key));
        var doFactoryMethod = directoryObjectClass.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.Factory));
        Assert.NotNull(doFactoryMethod);
        Assert.Single(directoryObjectClass.DiscriminatorInformation.DiscriminatorMappings);
        Assert.DoesNotContain(directoryObjectClass.Properties, static x => x.Name.Equals("id", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("microsoft.graph.user", directoryObjectClass.DiscriminatorInformation.DiscriminatorMappings.Select(static x => x.Key));
        Assert.Empty(userClass.DiscriminatorInformation.DiscriminatorMappings);
    }

    [Fact]
    public async Task AddsDiscriminatorMappingsForOneOfWithDerivedTypesFromBaseWithMappingAsync()
    {
        // Test case: oneOf contains derived types (via allOf) where the discriminator mapping is defined on the base type
        // Expected: The discriminator keys from the base type's mapping should be used, not the schema names
        var baseSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {
                    "$type", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
            Required = new HashSet<string> {
                "$type"
            },
            Discriminator = new()
            {
                PropertyName = "$type",
                Mapping = new Dictionary<string, OpenApiSchemaReference> {
                    {
                        "typeA", new OpenApiSchemaReference("ResultTypeA")
                    },
                    {
                        "typeB", new OpenApiSchemaReference("ResultTypeB")
                    }
                }
            },
        };
        var resultTypeASchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AllOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("OperationResult"),
                new OpenApiSchema {
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        {
                            "dataA", new OpenApiSchema {
                                Type = JsonSchemaType.String
                            }
                        }
                    },
                }
            },
        };
        var resultTypeBSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AllOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("OperationResult"),
                new OpenApiSchema {
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        {
                            "dataB", new OpenApiSchema {
                                Type = JsonSchemaType.String
                            }
                        }
                    },
                }
            },
        };
        var oneOfResponseSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            OneOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("ResultTypeA"),
                new OpenApiSchemaReference("ResultTypeB")
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["objects"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponseReference("OperationResponse"),
                            }
                        }
                    }
                }
            },
        };
        var operationResponse = new OpenApiResponse
        {
            Content = new Dictionary<string, IOpenApiMediaType>()
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("OneOfResponse", document)
                }
            },
        };
        document.AddComponent("OperationResult", baseSchema);
        document.AddComponent("ResultTypeA", resultTypeASchema);
        document.AddComponent("ResultTypeB", resultTypeBSchema);
        document.AddComponent("OneOfResponse", oneOfResponseSchema);
        document.AddComponent("OperationResponse", operationResponse);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var config = new GenerationConfiguration { ClientClassName = "TestClient", ApiRootUrl = "https://localhost" };
        var builder = new KiotaBuilder(mockLogger.Object, config, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        await builder.ApplyLanguageRefinementAsync(config, codeModel, TestContext.Current.CancellationToken);

        var oneOfResponseClass = codeModel.FindChildByName<CodeClass>("OneOfResponse");
        Assert.NotNull(oneOfResponseClass);

        // The discriminator mappings on the oneOf wrapper class should use the keys from OperationResult's discriminator mapping
        var mappings = oneOfResponseClass.DiscriminatorInformation.DiscriminatorMappings.ToList();
        Assert.Equal(2, mappings.Count);
        // Bug fix verification: keys should be "typeA" and "typeB" (from base type mapping), not "ResultTypeA" and "ResultTypeB" (schema names)
        Assert.Contains("typeA", mappings.Select(static x => x.Key));
        Assert.Contains("typeB", mappings.Select(static x => x.Key));
        Assert.DoesNotContain("ResultTypeA", mappings.Select(static x => x.Key));
        Assert.DoesNotContain("ResultTypeB", mappings.Select(static x => x.Key));
    }

    [Fact]
    public async Task AddsDiscriminatorMappingsForOneOfWithDerivedTypesFromGrandparentMappingAsync()
    {
        // Regression test: 3-level hierarchy where entity (grandparent) has the discriminator mapping,
        // directoryObject (parent) has no discriminator, and application (child) is a oneOf member.
        // The discriminator key for application should be resolved from entity's mapping, not
        // fall back to the schema name (which wouldn't match OData @odata.type values like "#microsoft.graph.application").
        var entitySchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema { Type = JsonSchemaType.String }
                },
                {
                    "@odata.type", new OpenApiSchema { Type = JsonSchemaType.String }
                }
            },
            Required = new HashSet<string> { "@odata.type" },
            Discriminator = new()
            {
                PropertyName = "@odata.type",
                Mapping = new Dictionary<string, OpenApiSchemaReference> {
                    { "#microsoft.graph.directoryObject", new OpenApiSchemaReference("microsoft.graph.directoryObject") },
                    { "#microsoft.graph.application", new OpenApiSchemaReference("microsoft.graph.application") }
                }
            },
        };
        var directoryObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AllOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("microsoft.graph.entity"),
                new OpenApiSchema {
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        { "deletedDateTime", new OpenApiSchema { Type = JsonSchemaType.String } }
                    }
                }
            },
            // No discriminator on directoryObject — discriminator lives on the grandparent entity
        };
        var applicationSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AllOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("microsoft.graph.directoryObject"),
                new OpenApiSchema {
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        { "appId", new OpenApiSchema { Type = JsonSchemaType.String } },
                        { "displayName", new OpenApiSchema { Type = JsonSchemaType.String } }
                    }
                }
            },
        };
        var deltaResponseSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            OneOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("microsoft.graph.directoryObject"),
                new OpenApiSchemaReference("microsoft.graph.application"),
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["applications/delta"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponseReference("deltaResponse"),
                            }
                        }
                    }
                }
            },
        };
        var deltaResponse = new OpenApiResponse
        {
            Content = new Dictionary<string, IOpenApiMediaType>()
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("deltaResponseSchema", document)
                }
            },
        };
        document.AddComponent("microsoft.graph.entity", entitySchema);
        document.AddComponent("microsoft.graph.directoryObject", directoryObjectSchema);
        document.AddComponent("microsoft.graph.application", applicationSchema);
        document.AddComponent("deltaResponseSchema", deltaResponseSchema);
        document.AddComponent("deltaResponse", deltaResponse);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var config = new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" };
        var builder = new KiotaBuilder(mockLogger.Object, config, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        await builder.ApplyLanguageRefinementAsync(config, codeModel, TestContext.Current.CancellationToken);

        var deltaResponseClass = codeModel.FindChildByName<CodeClass>("deltaResponseSchema");
        Assert.NotNull(deltaResponseClass);

        var mappings = deltaResponseClass.DiscriminatorInformation.DiscriminatorMappings.ToList();
        // Bug fix: discriminator keys should come from the grandparent (entity) mapping,
        // i.e. "#microsoft.graph.directoryObject" and "#microsoft.graph.application", NOT the schema names.
        Assert.Contains("#microsoft.graph.directoryObject", mappings.Select(static x => x.Key));
        Assert.Contains("#microsoft.graph.application", mappings.Select(static x => x.Key));
        Assert.DoesNotContain("microsoft.graph.directoryObject", mappings.Select(static x => x.Key).Where(k => !k.StartsWith('#')));
        Assert.DoesNotContain("microsoft.graph.application", mappings.Select(static x => x.Key).Where(k => !k.StartsWith('#')));
    }

    [Fact]
    public async Task DeltaResponseValuePropertyTypeIsConcreteTypeNotBaseTypeAsync()
    {
        // Regression test: The Value property on a delta response should have the concrete type
        // (Application), NOT the base type (DirectoryObject).
        // Schema: entity (root discriminator) → directoryObject (inline allOf discriminator) → application
        // Delta response: allOf: [BaseDeltaFunctionResponse, {value: array of $ref application}]
        var entitySchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                { "id", new OpenApiSchema { Type = JsonSchemaType.String } },
                { "@odata.type", new OpenApiSchema { Type = JsonSchemaType.String } }
            },
            Required = new HashSet<string> { "@odata.type" },
            Discriminator = new()
            {
                PropertyName = "@odata.type",
                Mapping = new Dictionary<string, OpenApiSchemaReference> {
                    { "#microsoft.graph.directoryObject", new OpenApiSchemaReference("microsoft.graph.directoryObject") },
                    { "#microsoft.graph.application", new OpenApiSchemaReference("microsoft.graph.application") }
                }
            },
        };
        var directoryObjectSchema = new OpenApiSchema
        {
            AllOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("microsoft.graph.entity"),
                new OpenApiSchema {
                    Type = JsonSchemaType.Object,
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        { "deletedDateTime", new OpenApiSchema { Type = JsonSchemaType.String } },
                        { "@odata.type", new OpenApiSchema { Type = JsonSchemaType.String } }
                    },
                    Required = new HashSet<string> { "@odata.type" },
                    Discriminator = new()
                    {
                        PropertyName = "@odata.type",
                        Mapping = new Dictionary<string, OpenApiSchemaReference> {
                            { "#microsoft.graph.application", new OpenApiSchemaReference("microsoft.graph.application") }
                        }
                    }
                }
            },
        };
        var applicationSchema = new OpenApiSchema
        {
            AllOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("microsoft.graph.directoryObject"),
                new OpenApiSchema {
                    Type = JsonSchemaType.Object,
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        { "appId", new OpenApiSchema { Type = JsonSchemaType.String } },
                        { "@odata.type", new OpenApiSchema { Type = JsonSchemaType.String } }
                    },
                    Required = new HashSet<string> { "@odata.type" }
                }
            },
        };
        var baseDeltaResponseSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                { "@odata.nextLink", new OpenApiSchema { Type = JsonSchemaType.String } },
                { "@odata.deltaLink", new OpenApiSchema { Type = JsonSchemaType.String } }
            },
        };
        var deltaGetResponseSchema = new OpenApiSchema
        {
            AllOf = new List<IOpenApiSchema> {
                new OpenApiSchemaReference("BaseDeltaFunctionResponse"),
                new OpenApiSchema {
                    Type = JsonSchemaType.Object,
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        {
                            "value", new OpenApiSchema {
                                Type = JsonSchemaType.Array,
                                Items = new OpenApiSchemaReference("microsoft.graph.application")
                            }
                        }
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["applications/delta()"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = deltaGetResponseSchema
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("microsoft.graph.entity", entitySchema);
        document.AddComponent("microsoft.graph.directoryObject", directoryObjectSchema);
        document.AddComponent("microsoft.graph.application", applicationSchema);
        document.AddComponent("BaseDeltaFunctionResponse", baseDeltaResponseSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var config = new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" };
        var builder = new KiotaBuilder(mockLogger.Object, config, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        await builder.ApplyLanguageRefinementAsync(config, codeModel, TestContext.Current.CancellationToken);

        var deltaResponseClass = codeModel.FindChildByName<CodeClass>("DeltaGetResponse");
        Assert.NotNull(deltaResponseClass);

        var valueProperty = deltaResponseClass.Properties
            .FirstOrDefault(p => p.Name.Equals("value", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(valueProperty);
        // The type name should be "application" (Application class), not "directoryObject"
        Assert.Equal("application", valueProperty.Type.Name, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual("directoryObject", valueProperty.Type.Name, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AddsDiscriminatorMappingsAllOfImplicitWithParentHavingMappingsWhileChildDoesNotAsync()
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["objects"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponseReference("microsoft.graph.directoryObjects"),
                            }
                        }
                    }
                }
            },
        };
        var entitySchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {
                    "@odata.type", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Default = "#microsoft.graph.entity"
                    }
                }
            },
            Required = new HashSet<string> {
                "@odata.type"
            },
            Discriminator = new()
            {
                PropertyName = "@odata.type",
                Mapping = new Dictionary<string, OpenApiSchemaReference>
                {
                    {
                        "microsoft.graph.directoryObject", new OpenApiSchemaReference("microsoft.graph.directoryObject", document)
                    },
                    {
                        "microsoft.graph.user", new OpenApiSchemaReference("microsoft.graph.user", document)
                    }
                }
            },
        };
        var directoryObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AllOf = [
                new OpenApiSchemaReference("microsoft.graph.entity", document),
                new OpenApiSchema
                {
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        {
                            "tenant", new OpenApiSchema {
                                Type = JsonSchemaType.String
                            }
                        },
                        {   "@odata.type", new OpenApiSchema {
                                Type = JsonSchemaType.String,
                                Default = "microsoft.graph.directoryObject"
                            }
                        }
                    },
                    Required = new HashSet<string> {
                        "@odata.type"
                    }
                }
            ],
        };
        var userSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AllOf = [
                new OpenApiSchemaReference("microsoft.graph.directoryObject", document),
                new OpenApiSchema
                {
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        {
                            "firstName", new OpenApiSchema {
                                Type = JsonSchemaType.String
                            }
                        },
                        {   "@odata.type", new OpenApiSchema {
                                Type = JsonSchemaType.String,
                                Default = "microsoft.graph.firstName"
                            }
                        }
                    },
                    Required = new HashSet<string> {
                        "@odata.type"
                    }
                }
            ],
        };
        var directoryObjects = new OpenApiResponse
        {
            Content = new Dictionary<string, IOpenApiMediaType>()
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchemaReference("microsoft.graph.directoryObject", document)
                }
            },
        };
        document.AddComponent("microsoft.graph.entity", entitySchema);
        document.AddComponent("microsoft.graph.directoryObject", directoryObjectSchema);
        document.AddComponent("microsoft.graph.user", userSchema);
        document.AddComponent("microsoft.graph.directoryObjects", directoryObjects);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var config = new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" };
        var builder = new KiotaBuilder(mockLogger.Object, config, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        await builder.ApplyLanguageRefinementAsync(config, codeModel, TestContext.Current.CancellationToken);
        var entityClass = codeModel.FindChildByName<CodeClass>("entity");
        var directoryObjectClass = codeModel.FindChildByName<CodeClass>("directoryObject");
        var userClass = codeModel.FindChildByName<CodeClass>("user");
        Assert.NotNull(entityClass);
        Assert.NotNull(directoryObjectClass);
        Assert.NotNull(userClass);
        var factoryMethod = entityClass.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(x => x.IsOfKind(CodeMethodKind.Factory));
        Assert.NotNull(factoryMethod);
        Assert.Equal("@odata.type", entityClass.DiscriminatorInformation.DiscriminatorPropertyName);
        Assert.Equal(2, entityClass.DiscriminatorInformation.DiscriminatorMappings.Count());
        Assert.Contains("microsoft.graph.directoryObject", entityClass.DiscriminatorInformation.DiscriminatorMappings.Select(static x => x.Key));
        Assert.Contains("microsoft.graph.user", entityClass.DiscriminatorInformation.DiscriminatorMappings.Select(static x => x.Key));
        var doFactoryMethod = directoryObjectClass.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.Factory));
        Assert.NotNull(doFactoryMethod);
        Assert.Single(directoryObjectClass.DiscriminatorInformation.DiscriminatorMappings);
        Assert.Contains("microsoft.graph.user", directoryObjectClass.DiscriminatorInformation.DiscriminatorMappings.Select(static x => x.Key));
        Assert.Empty(userClass.DiscriminatorInformation.DiscriminatorMappings);
    }
    [Fact]
    public void UnionOfPrimitiveTypesWorks()
    {
        var simpleObjet = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["unionType"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                OneOf = new List<IOpenApiSchema> {
                                                    new OpenApiSchemaReference("subNS.simpleObject"),
                                                    new OpenApiSchema {
                                                        Type = JsonSchemaType.Number
                                                    }
                                                }
                                            }
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("subNS.simpleObject", simpleObjet);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.unionType");
        Assert.NotNull(requestBuilderNS);
        var requestBuilderClass = requestBuilderNS.FindChildByName<CodeClass>("unionTypeRequestBuilder", false);
        Assert.NotNull(requestBuilderClass);
        var requestExecutorMethod = requestBuilderClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(requestExecutorMethod);
        var executorReturnType = requestExecutorMethod.ReturnType as CodeUnionType;
        Assert.NotNull(executorReturnType);
        Assert.Equal(2, executorReturnType.Types.Count());
        var typeNames = executorReturnType.Types.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("simpleObject", typeNames);
        Assert.Contains("double", typeNames);
    }
    [Fact]
    public async Task AnyOfArrayWorksAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.0
info:
  title: AnyOf Array
  version: 1.0.0
paths:
  /foo:
    get:
      responses:
        200:
          description: ""OK""
          content:
            application/json:
              schema:
                anyOf:
                - type: string
                - type: array
                  items:
                    $ref: ""#/components/schemas/FooResponseObject""
components:
  schemas:
    FooResponseObject:
      type: object
      properties:
        id:
          type: string
        name:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var response = codeModel.FindChildByName<CodeMethod>("GetAsFooGetResponse");
        var unionType = response.ReturnType as CodeIntersectionType;

        Assert.Equal(2, unionType.Types.Count());
        Assert.Single(unionType.Types, x => x.Name == "FooResponseObject" && x.IsCollection);
    }
    [Fact]
    public void UnionOfInlineSchemasWorks()
    {
        var simpleObjet = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["unionType"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                OneOf = new List<IOpenApiSchema> {
                                                    new OpenApiSchemaReference("subNS.simpleObject"),
                                                    new OpenApiSchema {
                                                        Type = JsonSchemaType.Object,
                                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                                            {
                                                                "name", new OpenApiSchema {
                                                                    Type = JsonSchemaType.String
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("subNS.simpleObject", simpleObjet);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.unionType");
        Assert.NotNull(requestBuilderNS);
        var requestBuilderClass = requestBuilderNS.FindChildByName<CodeClass>("unionTypeRequestBuilder", false);
        Assert.NotNull(requestBuilderClass);
        var requestExecutorMethod = requestBuilderClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(requestExecutorMethod);
        var executorReturnType = requestExecutorMethod.ReturnType as CodeUnionType;
        Assert.NotNull(executorReturnType);
        Assert.Equal(2, executorReturnType.Types.Count());
        var typeNames = executorReturnType.Types.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("simpleObject", typeNames);
        Assert.Contains("unionTypeGetResponseMember1", typeNames);
    }
    [Fact]
    public void IntersectionOfPrimitiveTypesWorks()
    {
        var simpleObjet = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["unionType"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                AnyOf = new List<IOpenApiSchema> {
                                                    new OpenApiSchemaReference("subNS.simpleObject"),
                                                    new OpenApiSchema {
                                                        Type = JsonSchemaType.Number
                                                    }
                                                }
                                            }
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("subNS.simpleObject", simpleObjet);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.unionType");
        Assert.NotNull(requestBuilderNS);
        var requestBuilderClass = requestBuilderNS.FindChildByName<CodeClass>("unionTypeRequestBuilder", false);
        Assert.NotNull(requestBuilderClass);
        var requestExecutorMethod = requestBuilderClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(requestExecutorMethod);
        var executorReturnType = requestExecutorMethod.ReturnType as CodeIntersectionType;
        Assert.NotNull(executorReturnType);
        Assert.Equal(2, executorReturnType.Types.Count());
        var typeNames = executorReturnType.Types.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("simpleObject", typeNames);
        Assert.Contains("double", typeNames);
    }
    [Fact]
    public void IntersectionOfInlineSchemasWorks()
    {
        var simpleObjet = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["unionType"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                AnyOf = new List<IOpenApiSchema> {
                                                    new OpenApiSchemaReference("subNS.simpleObject"),
                                                    new OpenApiSchema {
                                                        Type = JsonSchemaType.Object,
                                                        Properties = new Dictionary<string, IOpenApiSchema> {
                                                            {
                                                                "name", new OpenApiSchema {
                                                                    Type = JsonSchemaType.String
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("subNS.simpleObject", simpleObjet);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.unionType");
        Assert.NotNull(requestBuilderNS);
        var requestBuilderClass = requestBuilderNS.FindChildByName<CodeClass>("unionTypeRequestBuilder", false);
        Assert.NotNull(requestBuilderClass);
        var requestExecutorMethod = requestBuilderClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(requestExecutorMethod);
        var executorReturnType = requestExecutorMethod.ReturnType as CodeIntersectionType;
        Assert.NotNull(executorReturnType);
        Assert.Equal(2, executorReturnType.Types.Count());
        var typeNames = executorReturnType.Types.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("simpleObject", typeNames);
        Assert.Contains("unionTypeGetResponseMember1", typeNames);
    }
    [Fact]
    public void InheritedTypeWithInlineSchemaWorks()
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["derivedType"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("subNS.derivedObject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        var baseObject = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {
                    "kind", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
            Discriminator = new OpenApiDiscriminator
            {
                PropertyName = "kind",
                Mapping = new Dictionary<string, OpenApiSchemaReference> {
                    {
                        "derivedObject", new OpenApiSchemaReference("subNS.derivedObject", document)
                    }
                }
            },
        };
        var derivedObject = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AllOf = [
                new OpenApiSchemaReference("subNS.baseObject", document),
                new OpenApiSchema
                {
                    Type = JsonSchemaType.Object,
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        {
                            "special", new OpenApiSchema {
                                Type = JsonSchemaType.String
                            }
                        }
                    },
                    Discriminator = new OpenApiDiscriminator
                    {
                        PropertyName = "kind",
                        Mapping = new Dictionary<string, OpenApiSchemaReference> {
                            {
                                "secondLevelDerivedObject", new OpenApiSchemaReference("subNS.secondLevelDerivedObject", document)
                            }
                        }
                    },
                }
            ],
        };
        var secondLevelDerivedObject = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            AllOf = [
                new OpenApiSchemaReference("subNS.derivedObject", document),
                new OpenApiSchema
                {
                    Type = JsonSchemaType.Object,
                    Properties = new Dictionary<string, IOpenApiSchema> {
                        {
                            "moreSpecial", new OpenApiSchema {
                                Type = JsonSchemaType.String
                            }
                        }
                    }
                }
            ],
        };

        document.AddComponent("subNS.baseObject", baseObject);
        document.AddComponent("subNS.derivedObject", derivedObject);
        document.AddComponent("subNS.secondLevelDerivedObject", secondLevelDerivedObject);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.derivedType");
        Assert.NotNull(requestBuilderNS);
        var requestBuilderClass = requestBuilderNS.FindChildByName<CodeClass>("derivedTypeRequestBuilder", false);
        Assert.NotNull(requestBuilderClass);
        var requestExecutorMethod = requestBuilderClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(requestExecutorMethod);
        Assert.IsType<CodeType>(requestExecutorMethod.ReturnType);
        Assert.Contains("derivedObject", requestExecutorMethod.ReturnType.Name);
        var derivedObjectClass = codeModel.FindChildByName<CodeClass>("derivedObject");
        Assert.NotNull(derivedObjectClass);
        var factoryMethod = derivedObjectClass.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(x => x.IsOfKind(CodeMethodKind.Factory));
        Assert.NotNull(factoryMethod);
        Assert.Equal("kind", derivedObjectClass.DiscriminatorInformation.DiscriminatorPropertyName);
        Assert.NotEmpty(derivedObjectClass.DiscriminatorInformation.DiscriminatorMappings);
    }
    [InlineData(JsonSchemaType.String, "", "string")]// https://spec.openapis.org/registry/format/
    [InlineData(JsonSchemaType.String, "commonmark", "string")]
    [InlineData(JsonSchemaType.String, "html", "string")]
    [InlineData(JsonSchemaType.String, "date-time", "DateTimeOffset")]
    [InlineData(JsonSchemaType.String, "duration", "TimeSpan")]
    [InlineData(JsonSchemaType.String, "date", "DateOnly")]
    [InlineData(JsonSchemaType.String, "time", "TimeOnly")]
    [InlineData(JsonSchemaType.String, "base64url", "base64url")]
    [InlineData(JsonSchemaType.String, "uuid", "Guid")]
    // floating points can only be declared as numbers
    [InlineData(JsonSchemaType.Number, "double", "double")]
    [InlineData(JsonSchemaType.Number, "float", "float")]
    [InlineData(JsonSchemaType.Number, "decimal", "decimal")]
    // integers can only be declared as numbers or integers
    [InlineData(JsonSchemaType.Number, "int32", "integer")]
    [InlineData(JsonSchemaType.Integer, "int32", "integer")]
    [InlineData(JsonSchemaType.Number, "int64", "int64")]
    [InlineData(JsonSchemaType.Integer, "int64", "int64")]
    [InlineData(JsonSchemaType.Number, "int8", "sbyte")]
    [InlineData(JsonSchemaType.Integer, "int8", "sbyte")]
    [InlineData(JsonSchemaType.Number, "int16", "integer")]
    [InlineData(JsonSchemaType.Integer, "int16", "integer")]
    [InlineData(JsonSchemaType.Number, "uint8", "byte")]
    [InlineData(JsonSchemaType.Integer, "uint8", "byte")]
    [InlineData(JsonSchemaType.Number, "", "double")]
    [InlineData(JsonSchemaType.Integer, "", "integer")]
    [InlineData(JsonSchemaType.Boolean, "", "boolean")]
    [InlineData(JsonSchemaType.String, "byte", "base64")]
    [InlineData(JsonSchemaType.String, "binary", "binary")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "", "string")]// https://spec.openapis.org/registry/format/
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "commonmark", "string")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "html", "string")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "date-time", "DateTimeOffset")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "duration", "TimeSpan")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "date", "DateOnly")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "time", "TimeOnly")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "base64url", "base64url")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "uuid", "Guid")]
    // floating points can only be declared as numbers
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "double", "double")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "float", "float")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "decimal", "decimal")]
    // integers can only be declared as numbers or integers
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "int32", "integer")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.Null, "int32", "integer")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "int64", "int64")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.Null, "int64", "int64")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "int8", "sbyte")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.Null, "int8", "sbyte")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "int16", "integer")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.Null, "int16", "integer")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "uint8", "byte")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.Null, "uint8", "byte")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "", "double")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.Null, "", "integer")]
    [InlineData(JsonSchemaType.Boolean | JsonSchemaType.Null, "", "boolean")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "byte", "base64")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "binary", "binary")]
    [Theory]
    public void MapsPrimitiveFormats(JsonSchemaType type, string format, string expected)
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["primitive"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                Type = type,
                                                Format = format
                                            }
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilder = codeModel.FindChildByName<CodeClass>("primitiveRequestBuilder");
        Assert.NotNull(requestBuilder);
        var method = requestBuilder.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(method);
        Assert.Equal(expected, method.ReturnType.Name);
        Assert.True(method.ReturnType.AllTypes.First().IsExternal);
    }
    [InlineData(JsonSchemaType.String, "", "string")]// https://spec.openapis.org/registry/format/
    [InlineData(JsonSchemaType.String, "commonmark", "string")]
    [InlineData(JsonSchemaType.String, "html", "string")]
    [InlineData(JsonSchemaType.String, "date-time", "DateTimeOffset")]
    [InlineData(JsonSchemaType.String, "duration", "TimeSpan")]
    [InlineData(JsonSchemaType.String, "date", "DateOnly")]
    [InlineData(JsonSchemaType.String, "time", "TimeOnly")]
    [InlineData(JsonSchemaType.String, "base64url", "base64url")]
    // floating points can only be declared as numbers
    [InlineData(JsonSchemaType.Number, "double", "double")]
    [InlineData(JsonSchemaType.Number, "float", "float")]
    [InlineData(JsonSchemaType.Number, "decimal", "decimal")]
    // integers can only be declared as numbers or integers
    [InlineData(JsonSchemaType.Number, "int32", "integer")]
    [InlineData(JsonSchemaType.Integer, "int32", "integer")]
    [InlineData(JsonSchemaType.Number, "int64", "int64")]
    [InlineData(JsonSchemaType.Integer, "int64", "int64")]
    [InlineData(JsonSchemaType.Number, "int8", "sbyte")]
    [InlineData(JsonSchemaType.Integer, "int8", "sbyte")]
    [InlineData(JsonSchemaType.Number, "uint8", "byte")]
    [InlineData(JsonSchemaType.Integer, "uint8", "byte")]
    [InlineData(JsonSchemaType.Number, "", "double")]
    [InlineData(JsonSchemaType.Integer, "", "integer")]
    [InlineData(JsonSchemaType.Boolean, "", "boolean")]
    [InlineData(JsonSchemaType.String, "byte", "base64")]
    [InlineData(JsonSchemaType.String, "binary", "binary")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "", "string")]// https://spec.openapis.org/registry/format/
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "commonmark", "string")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "html", "string")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "date-time", "DateTimeOffset")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "duration", "TimeSpan")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "date", "DateOnly")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "time", "TimeOnly")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "base64url", "base64url")]
    // floating points can only be declared as numbers
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "double", "double")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "float", "float")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "decimal", "decimal")]
    // integers can only be declared as numbers or integers
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "int32", "integer")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.Null, "int32", "integer")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "int64", "int64")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.Null, "int64", "int64")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "int8", "sbyte")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.Null, "int8", "sbyte")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "uint8", "byte")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.Null, "uint8", "byte")]
    [InlineData(JsonSchemaType.Number | JsonSchemaType.Null, "", "double")]
    [InlineData(JsonSchemaType.Integer | JsonSchemaType.Null, "", "integer")]
    [InlineData(JsonSchemaType.Boolean | JsonSchemaType.Null, "", "boolean")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "byte", "base64")]
    [InlineData(JsonSchemaType.String | JsonSchemaType.Null, "binary", "binary")]
    [Theory]
    public void MapsQueryParameterTypes(JsonSchemaType type, string format, string expected)
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["primitive"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Parameters = new List<IOpenApiParameter> {
                                new OpenApiParameter() {
                                    Name = "query",
                                    In = ParameterLocation.Query,
                                    Schema = new OpenApiSchema {
                                        Type = type,
                                        Format = format
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["204"] = new OpenApiResponse()
                            }
                        }
                    }
                }
            },
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var queryParameters = codeModel.FindChildByName<CodeClass>("primitiveRequestBuilderGetQueryParameters");
        Assert.NotNull(queryParameters);
        var property = queryParameters.Properties.First(static x => x.Name.Equals("query", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(property);
        Assert.Equal(expected, property.Type.Name);
        Assert.True(property.Type.AllTypes.First().IsExternal);
    }
    [InlineData("date-time", "DateTimeOffset")]
    [InlineData("duration", "TimeSpan")]
    [InlineData("time", "TimeOnly")]
    [InlineData("date", "DateOnly")]
    [InlineData("byte", "base64")]
    [InlineData("binary", "binary")]
    [InlineData("uuid", "Guid")]
    [InlineData("base64url", "base64url")]
    [InlineData("double", "double")]
    [InlineData("float", "float")]
    [InlineData("decimal", "decimal")]
    [InlineData("int8", "sbyte")]
    [InlineData("uint8", "byte")]
    [InlineData("int16", "integer")] // int16 and int32 both map to generic "integer" type for backwards compatibility
    [InlineData("int32", "integer")]
    [InlineData("int64", "int64")]
    [Theory]
    public void MapsPrimitiveFormatsWithoutType(string format, string expected)
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["primitive"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                // Type is intentionally not set to simulate .NET 10 ASP.NET OpenAPI generator behavior
                                                Format = format
                                            }
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilder = codeModel.FindChildByName<CodeClass>("primitiveRequestBuilder");
        Assert.NotNull(requestBuilder);
        var method = requestBuilder.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(method);
        Assert.Equal(expected, method.ReturnType.Name);
        Assert.True(method.ReturnType.AllTypes.First().IsExternal);
    }
    [InlineData("date-time", "DateTimeOffset")]
    [InlineData("duration", "TimeSpan")]
    [InlineData("time", "TimeOnly")]
    [InlineData("date", "DateOnly")]
    [InlineData("byte", "base64")]
    [InlineData("binary", "binary")]
    [InlineData("uuid", "Guid")]
    [InlineData("base64url", "base64url")]
    [InlineData("double", "double")]
    [InlineData("float", "float")]
    [InlineData("decimal", "decimal")]
    [InlineData("int8", "sbyte")]
    [InlineData("uint8", "byte")]
    [InlineData("int16", "integer")] // int16 and int32 both map to generic "integer" type for backwards compatibility
    [InlineData("int32", "integer")]
    [InlineData("int64", "int64")]
    [Theory]
    public void MapsQueryParameterTypesWithoutType(string format, string expected)
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["primitive"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Parameters = new List<IOpenApiParameter> {
                                new OpenApiParameter() {
                                    Name = "query",
                                    In = ParameterLocation.Query,
                                    Schema = new OpenApiSchema {
                                        // Type is intentionally not set to simulate .NET 10 ASP.NET OpenAPI generator behavior
                                        Format = format
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["204"] = new OpenApiResponse()
                            }
                        }
                    }
                }
            },
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var queryParameters = codeModel.FindChildByName<CodeClass>("primitiveRequestBuilderGetQueryParameters");
        Assert.NotNull(queryParameters);
        var property = queryParameters.Properties.First(static x => x.Name.Equals("query", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(property);
        Assert.Equal(expected, property.Type.Name);
        Assert.True(property.Type.AllTypes.First().IsExternal);
    }
    [Fact]
    public void IncludesQueryParameterInUriTemplate()
    {
        var documentJSON =
    """
{
	"openapi": "3.1.0",
	"info": {
		"title": "Rest API",
		"version": "25.05.15",
		"description": ""
	},
	"paths": {
		"/api/contracts/": {
			"get": {
				"operationId": "rest_backend_api_contract_get_contracts",
				"summary": "Get Contracts",
				"parameters": [
					{
						"in": "query",
						"name": "type",
						"schema": {
							"allOf": [
								{
									"enum": [
										"PROPERTY",
										"LEASE",
										"SUBLEASE",
										"EXCHANGE"
									],
									"title": "ContractType",
									"type": "string"
								}
							]
						},
						"required": false
					}
				],
				"responses": {
					"200": {
						"description": "OK",
						"content": {
							"application/json": {
								"schema": {
									"type": "string"
								}
							}
						}
					}
				},
				"tags": [
					"Vertrag"
				]
			}
		},
		"/api/contracts/lease/": {
			"get": {
				"operationId": "rest_backend_api_contract_get_lease_contracts",
				"summary": "Get Lease Contracts",
				"parameters": [],
				"responses": {
					"200": {
						"description": "OK",
						"content": {
							"application/json": {
								"schema": {
									"items": {
										"type": "string"
									},
									"title": "Response",
									"type": "array"
								}
							}
						}
					}
				}
			}
		}
	}
}
""";
        var (document, _) = OpenApiDocument.Parse(documentJSON, OpenApiConstants.Json);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var contractsRequestBuilder = codeModel.FindChildByName<CodeClass>("ContractsRequestBuilder");
        Assert.NotNull(contractsRequestBuilder);
        var contractsProperty = contractsRequestBuilder.Properties.First(static x => x.Kind is CodePropertyKind.UrlTemplate);
        Assert.NotNull(contractsProperty);
        Assert.Equal("\"{+baseurl}/api/contracts\"", contractsProperty.DefaultValue);
        var emptyRequestBuilder = codeModel.FindChildByName<CodeClass>("EmptyPathSegmentRequestBuilder");
        Assert.NotNull(emptyRequestBuilder);
        var emptyProperty = emptyRequestBuilder.Properties.First(static x => x.Kind is CodePropertyKind.UrlTemplate);
        Assert.NotNull(emptyProperty);
        Assert.Equal("\"{+baseurl}/api/contracts/{?type*}\"", emptyProperty.DefaultValue);
    }
    [Fact]
    public void MapsArrayOfTypesAsUnionType()
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["primitive"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                Type = JsonSchemaType.Number | JsonSchemaType.String,
                                            }
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilder = codeModel.FindChildByName<CodeClass>("primitiveRequestBuilder");
        Assert.NotNull(requestBuilder);
        var method = requestBuilder.GetChildElements(true).OfType<CodeMethod>().FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(method);
        var unionType = Assert.IsType<CodeUnionType>(method.ReturnType);
        Assert.Equal(2, unionType.Types.Count());
        Assert.Contains("string", unionType.Types.Select(static x => x.Name), StringComparer.OrdinalIgnoreCase);
        Assert.Contains("double", unionType.Types.Select(static x => x.Name), StringComparer.OrdinalIgnoreCase);
    }
    [Fact]
    public void MapsQueryParameterArrayTypes()
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["primitive"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Parameters = new List<IOpenApiParameter> {
                                new OpenApiParameter() {
                                    Name = "query",
                                    In = ParameterLocation.Query,
                                    Schema = new OpenApiSchema {
                                        Type = JsonSchemaType.Array,
                                        Items = new OpenApiSchema {
                                            Type = JsonSchemaType.Integer,
                                            Format = "int64"
                                        }
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["204"] = new OpenApiResponse()
                            }
                        }
                    }
                }
            },
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var queryParameters = codeModel.FindChildByName<CodeClass>("primitiveRequestBuilderGetQueryParameters");
        Assert.NotNull(queryParameters);
        var property = queryParameters.Properties.First(static x => x.Name.Equals("query", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(property);
        Assert.Equal("int64", property.Type.Name);
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Array, property.Type.CollectionKind);
        Assert.True(property.Type.AllTypes.First().IsExternal);
    }
    [InlineData(GenerationLanguage.CSharp)]
    [InlineData(GenerationLanguage.Java)]
    [Theory]
    public void MapsEnumQueryParameterType(GenerationLanguage generationLanguage)
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["primitive"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Parameters = new List<IOpenApiParameter> {
                                new OpenApiParameter() {
                                    Name = "query",
                                    In = ParameterLocation.Query,
                                    Schema = new OpenApiSchema {
                                        Type = JsonSchemaType.String,
                                        Enum = new List<JsonNode> {
                                            "value1",
                                            "value2"
                                        }
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["204"] = new OpenApiResponse()
                            }
                        }
                    }
                }
            },
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost", Language = generationLanguage }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var queryParameters = codeModel.FindChildByName<CodeClass>("primitiveRequestBuilderGetQueryParameters");
        Assert.NotNull(queryParameters);
        var backwardCompatibleProperty = queryParameters.Properties.FirstOrDefault(static x => x.Name.Equals("query", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(backwardCompatibleProperty);
        if (generationLanguage is GenerationLanguage.CSharp)
        {
            Assert.Equal("string", backwardCompatibleProperty.Type.Name);
            Assert.True(backwardCompatibleProperty.Type.AllTypes.First().IsExternal);
            Assert.True(backwardCompatibleProperty.Deprecation.IsDeprecated);
            var property = queryParameters.Properties.FirstOrDefault(static x => x.Name.Equals("queryAsGetQueryQueryParameterType", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(property);
            Assert.Equal("GetQueryQueryParameterType", property.Type.Name);
        }
        else
        {
            Assert.Equal("GetQueryQueryParameterType", backwardCompatibleProperty.Type.Name);
            Assert.False(backwardCompatibleProperty.Deprecation.IsDeprecated);
        }
    }
    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task AddsQueryParameterTypesAsModelsAsync(bool ecb)
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @$"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://api.funtranslations.com
paths:
  /enumeration:
    get:
      parameters:
        - name: InternalExternal
          in: query
          required: true
          schema:
            $ref: '#/components/schemas/InternalExternal'
      responses:
        '200':
          content:
            application/json:
              schema:
                type: string
components:
  schemas:
    InternalExternal:
      enum: [All, Internal, External]
      type: string", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = "https://api.apis.guru/v2/specs/funtranslations.com/starwars/2.3/swagger.json", Language = GenerationLanguage.CSharp, ExcludeBackwardCompatible = ecb }, _httpClient);
        await using var fs = new FileStream(tempFilePath, FileMode.Open);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        builder.SetApiRootUrl();
        var codeModel = builder.CreateSourceModel(node);

        var queryParameters = codeModel.FindChildByName<CodeClass>("enumerationRequestBuilderGetQueryParameters");
        Assert.NotNull(queryParameters);
        var backwardCompatibleProperty = queryParameters.Properties.FirstOrDefault(static x => x.Name.Equals("InternalExternal", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(backwardCompatibleProperty);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.Models");
        var enumType = modelsNS.FindChildByName<CodeEnum>("InternalExternal", false);
        Assert.NotNull(enumType);
        if (!ecb)
        {
            Assert.Equal("string", backwardCompatibleProperty.Type.Name);
            Assert.True(backwardCompatibleProperty.Type.AllTypes.First().IsExternal);
            Assert.True(backwardCompatibleProperty.Deprecation.IsDeprecated);
            var property = queryParameters.Properties.FirstOrDefault(static x => x.Name.Equals("InternalExternalAsInternalExternal", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(property);
            Assert.Equal("InternalExternal", property.Type.Name);
        }
        else
        {
            Assert.Equal("InternalExternal", backwardCompatibleProperty.Type.Name);
            Assert.False(backwardCompatibleProperty.Deprecation.IsDeprecated);
        }
    }
    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public void MapsQueryParameterCollectionKinds(bool isArray)
    {
        var baseSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Number,
            Format = "int64"
        };
        var arraySchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Array,
            Items = baseSchema
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["primitive"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Parameters = new List<IOpenApiParameter> {
                                new OpenApiParameter {
                                    Name = "query",
                                    In = ParameterLocation.Query,
                                    Schema = isArray ? arraySchema : baseSchema
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["204"] = new OpenApiResponse()
                            }
                        }
                    }
                }
            },
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var queryParameters = codeModel.FindChildByName<CodeClass>("primitiveRequestBuilderGetQueryParameters");
        Assert.NotNull(queryParameters);
        var property = queryParameters.Properties.First(static x => x.Name.Equals("query", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(property);
        Assert.Equal("int64", property.Type.Name);
        Assert.Equal(isArray ? CodeTypeBase.CodeTypeCollectionKind.Array : CodeTypeBase.CodeTypeCollectionKind.None, property.Type.CollectionKind);
        Assert.True(property.Type.AllTypes.First().IsExternal);
    }
    [Fact]
    public void DefaultsQueryParametersWithNoSchemaToString()
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["primitive"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Parameters = new List<IOpenApiParameter> {
                                new OpenApiParameter {
                                    Name = "query",
                                    In = ParameterLocation.Query
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["204"] = new OpenApiResponse()
                            }
                        }
                    }
                }
            },
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var queryParameters = codeModel.FindChildByName<CodeClass>("primitiveRequestBuilderGetQueryParameters");
        Assert.NotNull(queryParameters);
        var property = queryParameters.Properties.First(static x => x.Name.Equals("query", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(property);
        Assert.Equal("string", property.Type.Name);
        Assert.True(property.Type.AllTypes.First().IsExternal);
    }
    [Fact]
    public void DoesntGenerateNamespacesWhenNotRequired()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("TestSdk.Models");
        Assert.NotNull(modelsNS);
        var myObjectModel = modelsNS.FindChildByName<CodeClass>("Myobject", false);
        Assert.NotNull(myObjectModel);
        var modelsSubNS = codeModel.FindNamespaceByName("TestSdk.Models.Myobject");
        Assert.Null(modelsSubNS);
    }
    [Fact]
    public void GeneratesNamesapacesWhenRequired()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("subns.myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("subns.myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("TestSdk.Models");
        Assert.NotNull(modelsNS);
        Assert.Null(codeModel.FindChildByName<CodeClass>("Myobject", false));
        var modelsSubNS = codeModel.FindNamespaceByName("TestSdk.Models.subns");
        Assert.NotNull(modelsSubNS);
        Assert.NotNull(modelsSubNS.FindChildByName<CodeClass>("Myobject", false));
    }
    [Fact]
    public void IdsResultInIndexers()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answers/{id}"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.Null(codeModel.FindChildByName<CodeClass>("With"));
        Assert.Null(codeModel.FindChildByName<CodeClass>("WithResponse"));
        var rbNS = codeModel.FindNamespaceByName("TestSdk.Answers.Item");
        Assert.NotNull(rbNS);
        var rb = rbNS.Classes.First();
        Assert.Equal("AnswersItemRequestBuilder", rb.Name);
        var modelsNS = codeModel.FindNamespaceByName("TestSdk.Models");
        Assert.NotNull(modelsNS);
        Assert.Null(modelsNS.FindChildByName<CodeClass>("With", false));
    }
    [Fact]
    public void HandlesCollectionOfEnumSchemasInAnyOfWithNullable()
    {
        var enumSchema = new OpenApiSchema
        {
            Title = "riskLevel",
            Enum = new List<JsonNode>
            {
                "low",
                "medium",
                "high",
                "hidden",
                "none",
                "unknownFutureValue"
            },
            Type = JsonSchemaType.String
        };
        var myObjectSchema = new OpenApiSchema
        {
            Title = "conditionalAccessConditionSet",
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "signInRiskLevels", new OpenApiSchema {
                        Type = JsonSchemaType.Array,
                        Items = new OpenApiSchema
                        {
                            AnyOf = new List<IOpenApiSchema>
                            {
                                new OpenApiSchemaReference("riskLevel"),
                                new OpenApiSchema
                                {
                                    Type = JsonSchemaType.Object,
                                }
                            }
                        }
                    }
                }
            },
        };

        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            }
        };
        document.AddComponent("myobject", myObjectSchema);
        document.AddComponent("riskLevel", enumSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("TestSdk.Models");
        Assert.NotNull(modelsNS);
        var responseClass = modelsNS.Classes.FirstOrDefault(static x => x.IsOfKind(CodeClassKind.Model) && x.Name.Equals("myobject", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(responseClass);
        var property = responseClass.Properties.FirstOrDefault(static x => x.IsOfKind(CodePropertyKind.Custom) && x.Name.Equals("signInRiskLevels", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(property);
        Assert.NotEmpty(property.Type.Name);
        var codeType = property.Type as CodeType;
        Assert.NotNull(codeType);
        Assert.IsType<CodeEnum>(codeType.TypeDefinition);// Ensure the collection is a codeEnum
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Complex, codeType.CollectionKind);// Ensure the collection is a codeEnum
    }
    [Fact]
    public void HandlesCollectionOfEnumSchemas()
    {
        var enumSchema = new OpenApiSchema
        {
            Title = "riskLevel",
            Enum = new List<JsonNode>
            {
                "low",
                "medium",
                "high",
                "hidden",
                "none",
                "unknownFutureValue"
            },
            Type = JsonSchemaType.String
        };
        var myObjectSchema = new OpenApiSchema
        {
            Title = "conditionalAccessConditionSet",
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "signInRiskLevels", new OpenApiSchema {
                        Type = JsonSchemaType.Array,
                        Items = new OpenApiSchemaReference("riskLevel")
                    }
                }
            },
        };

        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.AddComponent("riskLevel", enumSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("TestSdk.Models");
        Assert.NotNull(modelsNS);
        var responseClass = modelsNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.Model) && x.Name.Equals("myobject", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(responseClass);
        var property = responseClass.Properties.FirstOrDefault(x => x.IsOfKind(CodePropertyKind.Custom) && x.Name.Equals("signInRiskLevels", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(property);
        Assert.NotEmpty(property.Type.Name);
        var codeType = property.Type as CodeType;
        Assert.NotNull(codeType);
        Assert.IsType<CodeEnum>(codeType.TypeDefinition);// Ensure the collection is a codeEnum
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Complex, codeType.CollectionKind);// Ensure the collection is a codeEnum
    }
    [Fact]
    public void InlinePropertiesGenerateTypes()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "tilleggsinformasjon", new OpenApiSchema {
                        Type = JsonSchemaType.Object,
                        AdditionalProperties = new OpenApiSchema {
                            Type = JsonSchemaType.String
                        }
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            }
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("TestSdk.Models");
        Assert.NotNull(modelsNS);
        var responseClass = modelsNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.Model) && x.Name.Equals("myobject", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(responseClass);
        var property = responseClass.Properties.FirstOrDefault(x => x.IsOfKind(CodePropertyKind.Custom) && x.Name.Equals("Tilleggsinformasjon", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(property);
        Assert.NotEmpty(property.Type.Name);
    }
    [Fact]
    public void ModelsDoesntUsePathDescriptionWhenAvailable()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Description = "some path item description",
                    Summary = "some path item summary",
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Description = "some operation description",
                            Summary = "some operation summary",
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            }
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("TestSdk.Models");
        Assert.NotNull(modelsNS);
        var responseClass = modelsNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.Model));
        Assert.NotNull(responseClass);
        Assert.Empty(responseClass.Documentation.DescriptionTemplate);
    }
    [Fact]
    public void CleansUpInvalidDescriptionCharacters()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
            Description = @"	some description with invalid characters: 
",
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNS = codeModel.FindNamespaceByName("TestSdk.Models");
        Assert.NotNull(modelsNS);
        var responseClass = modelsNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.Model));
        Assert.NotNull(responseClass);
        Assert.Equal("some description with invalid characters: ", responseClass.Documentation.DescriptionTemplate);
    }
    [InlineData("application/json")]
    [InlineData("application/json;odata.metadata=minimal;odata.streaming=true;IEEE754Compatible=false;charset=utf-8")]
    [InlineData("application/vnd.github.mercy-preview+json")]
    [InlineData("application/vnd.github.mercy-preview+json;odata.metadata=minimal;odata.streaming=true;IEEE754Compatible=false;charset=utf-8")]
    [Theory]
    public void AcceptVendorsTypes(string contentType)
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        [contentType] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var rbNS = codeModel.FindNamespaceByName("TestSdk.Answer");
        Assert.NotNull(rbNS);
        var rbClass = rbNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.RequestBuilder));
        Assert.NotNull(rbClass);
        var executorMethod = rbClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.NotNull(executorMethod);
        Assert.Equal("myobject", executorMethod.ReturnType.Name);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ModelsUseDescriptionWhenAvailable(bool excludeBackwardCompatible)
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Description = "some path item description",
                    Summary = "some path item summary",
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Description = "some operation description",
                            Summary = "some operation summary",
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchema
                                            {
                                                Description = "some description",
                                                Properties = new Dictionary<string, IOpenApiSchema> {
                                                    {
                                                        "name", new OpenApiSchema {
                                                            Type = JsonSchemaType.String
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            }
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost", ExcludeBackwardCompatible = excludeBackwardCompatible }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsSubNS = codeModel.FindNamespaceByName("TestSdk.answer");
        Assert.NotNull(modelsSubNS);
        var responseClass = modelsSubNS.FindChildByName<CodeClass>("AnswerGetResponse", false);
        Assert.NotNull(responseClass);
        Assert.Equal("some description", responseClass.Documentation.DescriptionTemplate);

        var obsoleteResponseClass = modelsSubNS.FindChildByName<CodeClass>("AnswerResponse", false);
        if (excludeBackwardCompatible)
            Assert.Null(obsoleteResponseClass);
        else
        {
            Assert.NotNull(obsoleteResponseClass);
            Assert.Equal("some description", obsoleteResponseClass.Documentation.DescriptionTemplate);
            Assert.True(obsoleteResponseClass.Deprecation.IsDeprecated);
        }

        var requestBuilderClass = modelsSubNS.Classes.FirstOrDefault(static c => c.IsOfKind(CodeClassKind.RequestBuilder));
        Assert.NotNull(requestBuilderClass);
        Assert.Equal("some path item description", requestBuilderClass.Documentation.DescriptionTemplate);

        if (excludeBackwardCompatible)
            Assert.Single(requestBuilderClass.Methods, static x => x.Kind is CodeMethodKind.RequestExecutor);
        else
            Assert.Equal(2, requestBuilderClass.Methods.Where(static x => x.Kind is CodeMethodKind.RequestExecutor).Count());

        var responseProperty = codeModel.FindNamespaceByName("TestSdk").Classes.SelectMany(c => c.Properties).FirstOrDefault(static p => p.Kind == CodePropertyKind.RequestBuilder);
        Assert.NotNull(responseProperty);
        Assert.Equal("some path item description", responseProperty.Documentation.DescriptionTemplate);
    }

    [Fact]
    public void Considers200WithSchemaOver2XXWithSchema()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var myOtherObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["2XX"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myotherobject")
                                        }
                                    }
                                },
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.AddComponent("myotherobject", myOtherObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(
            mockLogger.Object,
            new GenerationConfiguration
            {
                ClientClassName = "TestClient",
                ClientNamespaceName = "TestSdk",
                ApiRootUrl = "https://localhost",
                StructuredMimeTypes = new GenerationConfiguration().StructuredMimeTypes
            }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var rbNS = codeModel.FindNamespaceByName("TestSdk.Answer");
        Assert.NotNull(rbNS);
        var rbClass = rbNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.RequestBuilder));
        Assert.NotNull(rbClass);
        var executor = rbClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(executor);
        Assert.Equal("myobject", executor.ReturnType.Name);
    }
    [Fact]
    public void Considers2XXWithSchemaOver204WithNoSchema()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["2XX"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                                ["204"] = new OpenApiResponse(),
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(
            mockLogger.Object,
            new GenerationConfiguration
            {
                ClientClassName = "TestClient",
                ClientNamespaceName = "TestSdk",
                ApiRootUrl = "https://localhost",
                StructuredMimeTypes = new GenerationConfiguration().StructuredMimeTypes
            }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var rbNS = codeModel.FindNamespaceByName("TestSdk.Answer");
        Assert.NotNull(rbNS);
        var rbClass = rbNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.RequestBuilder));
        Assert.NotNull(rbClass);
        var executor = rbClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(executor);
        Assert.Equal("myobject", executor.ReturnType.Name);
    }
    [Fact]
    public void Considers204WithNoSchemaOver206WithNoSchema()
    {
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["206"] = new OpenApiResponse(),
                                ["204"] = new OpenApiResponse(),
                            }
                        }
                    }
                }
            },
        };
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(
            mockLogger.Object,
            new GenerationConfiguration
            {
                ClientClassName = "TestClient",
                ClientNamespaceName = "TestSdk",
                ApiRootUrl = "https://localhost",
                StructuredMimeTypes = new GenerationConfiguration().StructuredMimeTypes
            }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var rbNS = codeModel.FindNamespaceByName("TestSdk.Answer");
        Assert.NotNull(rbNS);
        var rbClass = rbNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.RequestBuilder));
        Assert.NotNull(rbClass);
        var executor = rbClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(executor);
        Assert.Equal("void", executor.ReturnType.Name);
    }
    [InlineData(204)]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(304)]
    [InlineData(307)]
    [Theory]
    public void DoesntGenerateVoidExecutorOnMixedNoContent(int statusCode)
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                                [statusCode.ToString()] = new OpenApiResponse(),
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var rbNS = codeModel.FindNamespaceByName("TestSdk.Answer");
        Assert.NotNull(rbNS);
        var rbClass = rbNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.RequestBuilder));
        Assert.NotNull(rbClass);
        Assert.Single(rbClass.Methods, x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        var executor = rbClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(executor);
        Assert.NotEqual("void", executor.ReturnType.Name);
    }
    [InlineData(204)]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(304)]
    [InlineData(307)]
    [Theory]
    public void GeneratesVoidReturnTypeForNoContent(int statusCode)
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                [statusCode.ToString()] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var rbNS = codeModel.FindNamespaceByName("TestSdk.Answer");
        Assert.NotNull(rbNS);
        var rbClass = rbNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.RequestBuilder));
        Assert.NotNull(rbClass);
        Assert.Single(rbClass.Methods, x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        var executor = rbClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(executor);
        Assert.Equal("void", executor.ReturnType.Name);
    }
    [InlineData(new[] { 200 })]
    [InlineData(new[] { 200, 304, 400 })]
    [Theory]
    public void GeneratesVoidReturnTypeForHeadRequests(int[] statusCodes)
    {
        var responses = new OpenApiResponses();
        foreach (var statusCode in statusCodes)
            responses[statusCode.ToString()] = new OpenApiResponse();
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Head] = new OpenApiOperation
                        {
                            Responses = responses
                        }
                    }
                }
            },
        };
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var rbNS = codeModel.FindNamespaceByName("TestSdk.Answer");
        Assert.NotNull(rbNS);
        var rbClass = rbNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.RequestBuilder));
        Assert.NotNull(rbClass);
        Assert.Single(rbClass.Methods, x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        var executor = rbClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        Assert.NotNull(executor);
        Assert.Equal("void", executor.ReturnType.Name);
    }
    [InlineData(new[] { "microsoft.graph.user", "microsoft.graph.termstore.term" }, "microsoft.graph")]
    [InlineData(new[] { "microsoft.graph.user", "odata.errors.error" }, "")]
    [InlineData(new string[] { }, "")]
    [Theory]
    public void StripsCommonModelsPrefix(string[] componentNames, string stripPrefix)
    {
        var document = new OpenApiDocument();
        foreach (var componentName in componentNames)
        {
            var myObjectSchema = new OpenApiSchema
            {
                Type = JsonSchemaType.Object,
                Properties = new Dictionary<string, IOpenApiSchema> {
                    {
                        "id", new OpenApiSchema {
                            Type = JsonSchemaType.String,
                        }
                    }
                },
            };
            document.Paths.Add($"answer{componentName}", new OpenApiPathItem
            {
                Operations = new()
                {
                    [NetHttpMethod.Get] = new OpenApiOperation
                    {
                        Responses = new OpenApiResponses
                        {
                            ["200"] = new OpenApiResponse
                            {
                                Content = new Dictionary<string, IOpenApiMediaType>()
                                {
                                    ["application/json"] = new OpenApiMediaType
                                    {
                                        Schema = new OpenApiSchemaReference(componentName)
                                    }
                                }
                            },
                        }
                    }
                }
            });
            document.AddComponent(componentName, myObjectSchema);
        }
        document.SetReferenceHostDocument();

        var result = KiotaBuilder.GetDeeperMostCommonNamespaceNameForModels(document);
        Assert.Equal(stripPrefix, result);
    }
    [Fact]
    public void HandlesContentParameters()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["answer(ids={ids}"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Parameters = new List<IOpenApiParameter> {
                                new OpenApiParameter {
                                    Name = "ids",
                                    In = ParameterLocation.Path,
                                    Content = new Dictionary<string, IOpenApiMediaType>
                                    {
                                        { "application/json",
                                        new OpenApiMediaType {
                                            Schema = new OpenApiSchema {
                                                                Type = JsonSchemaType.Array,
                                                                Items = new OpenApiSchema {
                                                                    Type = JsonSchemaType.String,
                                                                }
                                                            }
                                            }
                                        }
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var answersNS = codeModel.FindNamespaceByName("TestSdk.answerWithIds");
        Assert.NotNull(answersNS);
        var rbClass = answersNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.RequestBuilder));
        Assert.NotNull(rbClass);
        var ctorMethod = rbClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.Constructor));
        Assert.NotNull(ctorMethod);
        var idsParam = ctorMethod.Parameters.FirstOrDefault(x => x.Name.Equals("ids", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(idsParam);
        Assert.Equal("string", idsParam.Type.Name);
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.None, idsParam.Type.CollectionKind);
    }

    [Fact]
    public void HandlesPagingExtension()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["users"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Extensions = new Dictionary<string, IOpenApiExtension> {
                                { OpenApiPagingExtension.Name, new OpenApiPagingExtension { NextLinkName = "@odata.nextLink" } }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var answersNS = codeModel.FindNamespaceByName("TestSdk.users");
        Assert.NotNull(answersNS);
        var rbClass = answersNS.Classes.FirstOrDefault(x => x.IsOfKind(CodeClassKind.RequestBuilder));
        Assert.NotNull(rbClass);
        var executorMethod = rbClass.Methods.FirstOrDefault(x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.NotNull(executorMethod);
        Assert.Equal("@odata.nextLink", executorMethod.PagingInformation?.NextLinkName);
    }
    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public void SetsReadonlyProperties(bool isReadonly)
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        ReadOnly = isReadonly,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["users"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            }
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", ClientNamespaceName = "TestSdk", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var objectClass = codeModel.FindChildByName<CodeClass>("myobject");
        Assert.NotNull(objectClass);
        var nameProperty = objectClass.Properties.First(static x => "name".Equals(x.Name, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(isReadonly, nameProperty.ReadOnly);
    }
    [Theory]
    [InlineData("#GET", 0)]
    [InlineData("/#GET", 1)]
    public void SupportsIncludeFilterOnRootPath(string inputPattern, int expectedPathsCount)
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["/"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                },
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration
        {
            ClientClassName = "TestClient",
            ClientNamespaceName = "TestSdk",
            ApiRootUrl = "https://localhost",
            IncludePatterns = new() {
                inputPattern
            }
        }, _httpClient);
        builder.FilterPathsByPatterns(document);
        Assert.Equal(expectedPathsCount, document.Paths.Count);
    }
    [Fact]
    public void SupportsIncludeFilter()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["users"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                },
                ["groups"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                },
            }
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration
        {
            ClientClassName = "TestClient",
            ClientNamespaceName = "TestSdk",
            ApiRootUrl = "https://localhost",
            IncludePatterns = new() {
                "*users*"
            }
        }, _httpClient);
        builder.FilterPathsByPatterns(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.Null(codeModel.FindNamespaceByName("TestSdk.groups"));
    }
    [Fact]
    public void SupportsExcludeFilter()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["users"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                },
                ["groups"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                },
            }
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration
        {
            ClientClassName = "TestClient",
            ClientNamespaceName = "TestSdk",
            ApiRootUrl = "https://localhost",
            ExcludePatterns = new() {
                "*groups*"
            }
        }, _httpClient);
        builder.FilterPathsByPatterns(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.Null(codeModel.FindNamespaceByName("TestSdk.groups"));
    }
    [Fact]
    public void SupportsIncludeFilterWithOperation()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["users/{id}/messages"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        },
                        [NetHttpMethod.Post] = new OpenApiOperation
                        {
                            RequestBody = new OpenApiRequestBody
                            {
                                Content = new Dictionary<string, IOpenApiMediaType>()
                                {
                                    ["application/json"] = new OpenApiMediaType
                                    {
                                        Schema = new OpenApiSchemaReference("myobject")
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        },
                        [NetHttpMethod.Put] = new OpenApiOperation
                        {
                            RequestBody = new OpenApiRequestBody
                            {
                                Content = new Dictionary<string, IOpenApiMediaType>()
                                {
                                    ["application/json"] = new OpenApiMediaType
                                    {
                                        Schema = new OpenApiSchemaReference("myobject")
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                },
                ["groups"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                },
                ["students"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                },
            }
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration
        {
            ClientClassName = "TestClient",
            ClientNamespaceName = "TestSdk",
            ApiRootUrl = "https://localhost",
            IncludePatterns = new() {
                "users/*/messages*#get,PATCH", // lowercase is voluntary to test case insensitivity
                "users/**#POST",
                "students"
            }
        }, _httpClient);
        builder.FilterPathsByPatterns(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.Null(codeModel.FindNamespaceByName("TestSdk.groups"));
        var messagesNS = codeModel.FindNamespaceByName("TestSdk.users.item.messages");
        Assert.NotNull(messagesNS);
        var messagesRS = messagesNS.FindChildByName<CodeClass>("MessagesRequestBuilder");
        Assert.NotNull(messagesRS);
        Assert.Single(messagesRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Post);
        Assert.Single(messagesRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.DoesNotContain(messagesRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Put);
        var studentsNS = codeModel.FindNamespaceByName("TestSdk.students");
        var studentsRS = studentsNS.FindChildByName<CodeClass>("StudentsRequestBuilder");
        Assert.NotNull(studentsRS);
    }
    [Fact]
    public void SupportsIndexingParametersInSubPaths()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["users({userId})/manager"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Parameters = new List<IOpenApiParameter> {
                                new OpenApiParameter {
                                    Name = "userId",
                                    In = ParameterLocation.Path,
                                    Required = true,
                                    Schema = new OpenApiSchema {
                                        Type = JsonSchemaType.String
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                },
            }
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration
        {
            ClientClassName = "TestClient",
            ClientNamespaceName = "TestSdk",
            ApiRootUrl = "https://localhost",
        }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var NS = codeModel.FindNamespaceByName("TestSdk.usersWithUserId");
        Assert.NotNull(NS);
        var rb = NS.FindChildByName<CodeClass>("usersWithUserIdRequestBuilder");
        Assert.NotNull(rb);
        var method = rb.Methods.FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.Constructor));
        Assert.NotNull(method);
        Assert.Equal("userId", method.Parameters.Last(static x => x.IsOfKind(CodeParameterKind.Path)).Name);
    }
    [Fact]
    public async Task DisambiguatesOperationsConflictingWithPath1Async()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.0
info:
  title: Microsoft Graph get user API
  version: 1.0.0
servers:
  - url: https://graph.microsoft.com/v1.0/
paths:
  /me:
    get:
      responses:
        200:
          description: Success!
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.user'
  /me/get:
    get:
      responses:
        200:
          description: Success!
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.user'
components:
  schemas:
    microsoft.graph.user:
      type: object
      properties:
        id:
          type: string
        displayName:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.me");
        Assert.NotNull(requestBuilderNS);
        var getRB = requestBuilderNS.FindChildByName<CodeClass>("meRequestBuilder", false);
        Assert.NotNull(getRB);
        Assert.NotNull(getRB.Methods.FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && "Get".Equals(x.Name, StringComparison.OrdinalIgnoreCase)));
        Assert.NotNull(getRB.Properties.FirstOrDefault(static x => x.IsOfKind(CodePropertyKind.RequestBuilder) && "GetPath".Equals(x.Name, StringComparison.OrdinalIgnoreCase)));
    }
    [Fact]
    public async Task DisambiguatesOperationsConflictingWithPath2Async()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.0
info:
  title: Microsoft Graph get user API
  version: 1.0.0
servers:
  - url: https://graph.microsoft.com/v1.0/
paths:
  /me/get:
    get:
      responses:
        200:
          description: Success!
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.user'
  /me:
    get:
      responses:
        200:
          description: Success!
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.user'
components:
  schemas:
    microsoft.graph.user:
      type: object
      properties:
        id:
          type: string
        displayName:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.me");
        Assert.NotNull(requestBuilderNS);
        var getRB = requestBuilderNS.FindChildByName<CodeClass>("meRequestBuilder", false);
        Assert.NotNull(getRB);
        Assert.NotNull(getRB.Methods.FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && "Get".Equals(x.Name, StringComparison.OrdinalIgnoreCase)));
        Assert.NotNull(getRB.Properties.FirstOrDefault(static x => x.IsOfKind(CodePropertyKind.RequestBuilder) && "GetPath".Equals(x.Name, StringComparison.OrdinalIgnoreCase)));
    }
    [Fact]
    public async Task IndexerAndRequestBuilderNamesMatchAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.0
info:
  title: Microsoft Graph get user API
  version: 1.0.0
servers:
  - url: https://graph.microsoft.com/v1.0/
paths:
  /me/posts/{post-id}:
    get:
      responses:
        200:
          description: Success!
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.post'
components:
  schemas:
    microsoft.graph.post:
      type: object
      properties:
        id:
          type: string
        displayName:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document!);
        var codeModel = builder.CreateSourceModel(node);
        var collectionRequestBuilderNamespace = codeModel.FindNamespaceByName("ApiSdk.me.posts");
        Assert.NotNull(collectionRequestBuilderNamespace);
        var collectionRequestBuilder = collectionRequestBuilderNamespace.FindChildByName<CodeClass>("postsRequestBuilder");
        var collectionIndexer = collectionRequestBuilder.Indexer;
        Assert.NotNull(collectionIndexer);
        Assert.Equal("string", collectionIndexer.IndexParameter.Type.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("Unique identifier of the item", collectionIndexer.IndexParameter.Documentation.DescriptionTemplate, StringComparer.OrdinalIgnoreCase);
        Assert.False(collectionIndexer.Deprecation.IsDeprecated);
        var itemRequestBuilderNamespace = codeModel.FindNamespaceByName("ApiSdk.me.posts.item");
        Assert.NotNull(itemRequestBuilderNamespace);
        var itemRequestBuilder = itemRequestBuilderNamespace.FindChildByName<CodeClass>("postItemRequestBuilder");
        Assert.Equal(collectionIndexer.ReturnType.Name, itemRequestBuilder.Name);
    }
    [Fact]
    public async Task IndexerTypeIsAccurateAndBackwardCompatibleIndexersAreAddedAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.0
info:
  title: Microsoft Graph get user API
  version: 1.0.0
servers:
  - url: https://graph.microsoft.com/v1.0/
paths:
  /me/posts/{post-id}:
    get:
      parameters:
        - name: post-id
          in: path
          required: true
          description: The id of the pet to retrieve
          schema:
            type: integer
            format: int32
      responses:
        200:
          description: Success!
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.post'
  /authors/{author-id}/posts:
    get:
      parameters:
        - name: author-id
          in: path
          required: true
          description: The id of the author's posts to retrieve
          schema:
            type: string
            format: uuid
      responses:
        200:
          description: Success!
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.post'
  /actors/{actor-id}/foo/baz:
    get:
      parameters:
        - name: actor-id
          in: path
          required: true
          description: The id of the actor
          schema:
            type: string
            format: uuid
      responses:
        200:
          description: Success!
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.post'
components:
  schemas:
    microsoft.graph.post:
      type: object
      properties:
        id:
          type: string
        displayName:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document!);
        var codeModel = builder.CreateSourceModel(node);

        var postsCollectionRequestBuilderNamespace = codeModel.FindNamespaceByName("ApiSdk.me.posts");
        Assert.NotNull(postsCollectionRequestBuilderNamespace);
        var postsCollectionRequestBuilder = postsCollectionRequestBuilderNamespace.FindChildByName<CodeClass>("postsRequestBuilder");
        var postsCollectionIndexer = postsCollectionRequestBuilder.Indexer;
        Assert.NotNull(postsCollectionIndexer);
        Assert.Equal("integer", postsCollectionIndexer.IndexParameter.Type.Name);
        Assert.Equal("The id of the pet to retrieve", postsCollectionIndexer.IndexParameter.Documentation.DescriptionTemplate, StringComparer.OrdinalIgnoreCase);
        Assert.False(postsCollectionIndexer.IndexParameter.Type.IsNullable);
        Assert.False(postsCollectionIndexer.Deprecation.IsDeprecated);
        var postsCollectionStringIndexer = postsCollectionRequestBuilder.FindChildByName<CodeIndexer>($"{postsCollectionIndexer.Name}-string");
        Assert.NotNull(postsCollectionStringIndexer);
        Assert.Equal("string", postsCollectionStringIndexer.IndexParameter.Type.Name);
        Assert.True(postsCollectionStringIndexer.IndexParameter.Type.IsNullable);
        Assert.True(postsCollectionStringIndexer.Deprecation.IsDeprecated);
        var postsItemRequestBuilderNamespace = codeModel.FindNamespaceByName("ApiSdk.me.posts.item");
        Assert.NotNull(postsItemRequestBuilderNamespace);
        var postsItemRequestBuilder = postsItemRequestBuilderNamespace.FindChildByName<CodeClass>("postItemRequestBuilder");
        Assert.Equal(postsCollectionIndexer.ReturnType.Name, postsItemRequestBuilder.Name);

        var authorsCollectionRequestBuilderNamespace = codeModel.FindNamespaceByName("ApiSdk.authors");
        Assert.NotNull(authorsCollectionRequestBuilderNamespace);
        var authorsCollectionRequestBuilder = authorsCollectionRequestBuilderNamespace.FindChildByName<CodeClass>("authorsRequestBuilder");
        var authorsCollectionIndexer = authorsCollectionRequestBuilder.Indexer;
        Assert.NotNull(authorsCollectionIndexer);
        Assert.Equal("Guid", authorsCollectionIndexer.IndexParameter.Type.Name);
        Assert.Equal("The id of the author's posts to retrieve", authorsCollectionIndexer.IndexParameter.Documentation.DescriptionTemplate, StringComparer.OrdinalIgnoreCase);
        Assert.False(authorsCollectionIndexer.IndexParameter.Type.IsNullable);
        Assert.False(authorsCollectionIndexer.Deprecation.IsDeprecated);
        var authorsCollectionStringIndexer = authorsCollectionRequestBuilder.FindChildByName<CodeIndexer>($"{authorsCollectionIndexer.Name}-string");
        Assert.NotNull(authorsCollectionStringIndexer);
        Assert.Equal("string", authorsCollectionStringIndexer.IndexParameter.Type.Name);
        Assert.True(authorsCollectionStringIndexer.IndexParameter.Type.IsNullable);
        Assert.True(authorsCollectionStringIndexer.Deprecation.IsDeprecated);
        var authorsItemRequestBuilderNamespace = codeModel.FindNamespaceByName("ApiSdk.authors.item");
        Assert.NotNull(authorsItemRequestBuilderNamespace);
        var authorsItemRequestBuilder = authorsItemRequestBuilderNamespace.FindChildByName<CodeClass>("authorItemRequestBuilder");
        Assert.Equal(authorsCollectionIndexer.ReturnType.Name, authorsItemRequestBuilder.Name);

        var actorsCollectionRequestBuilderNamespace = codeModel.FindNamespaceByName("ApiSdk.actors");
        Assert.NotNull(actorsCollectionRequestBuilderNamespace);
        var actorsCollectionRequestBuilder = actorsCollectionRequestBuilderNamespace.FindChildByName<CodeClass>("actorsRequestBuilder");
        var actorsCollectionIndexer = actorsCollectionRequestBuilder.Indexer;
        Assert.NotNull(actorsCollectionIndexer);
        Assert.Equal("Guid", actorsCollectionIndexer.IndexParameter.Type.Name);
        Assert.Equal("The id of the actor", actorsCollectionIndexer.IndexParameter.Documentation.DescriptionTemplate, StringComparer.OrdinalIgnoreCase);
        Assert.False(actorsCollectionIndexer.IndexParameter.Type.IsNullable);
        Assert.False(actorsCollectionIndexer.Deprecation.IsDeprecated);
        var actorsCollectionStringIndexer = actorsCollectionRequestBuilder.FindChildByName<CodeIndexer>($"{actorsCollectionIndexer.Name}-string");
        Assert.NotNull(actorsCollectionStringIndexer);
        Assert.Equal("string", actorsCollectionStringIndexer.IndexParameter.Type.Name);
        Assert.True(actorsCollectionStringIndexer.IndexParameter.Type.IsNullable);
        Assert.True(actorsCollectionStringIndexer.Deprecation.IsDeprecated);
        var actorsItemRequestBuilderNamespace = codeModel.FindNamespaceByName("ApiSdk.actors.item");
        Assert.NotNull(actorsItemRequestBuilderNamespace);
        var actorsItemRequestBuilder = actorsItemRequestBuilderNamespace.FindChildByName<CodeClass>("actorItemRequestBuilder");
        Assert.Equal(actorsCollectionIndexer.ReturnType.Name, actorsItemRequestBuilder.Name);
    }
    [Fact]
    public async Task MapsBooleanEnumToBooleanTypeAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.0
info:
    title: Microsoft Graph get user API
    version: 1.0.0
servers:
    - url: https://graph.microsoft.com/v1.0/
paths:
    /me:
        get:
            responses:
                200:
                    description: Success!
                    content:
                        application/json:
                            schema:
                                type: boolean
                                enum:
                                    - true
                                    - false");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document!);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.me");
        Assert.NotNull(requestBuilderNS);
        var getRB = requestBuilderNS.FindChildByName<CodeClass>("meRequestBuilder", false);
        Assert.NotNull(getRB);
        var getMethod = getRB.Methods.FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && "Get".Equals(x.Name, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(getMethod);
        Assert.Equal("boolean", getMethod.ReturnType.Name);
    }
    [Fact]
    public async Task MapsNumberEnumToDoubleTypeAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.0
info:
    title: Microsoft Graph get user API
    version: 1.0.0
servers:
    - url: https://graph.microsoft.com/v1.0/
paths:
    /me:
        get:
            responses:
                200:
                    description: Success!
                    content:
                        application/json:
                            schema:
                                type: number
                                enum:
                                    - 1
                                    - 2");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document!);
        var codeModel = builder.CreateSourceModel(node);
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.me");
        Assert.NotNull(requestBuilderNS);
        var getRB = requestBuilderNS.FindChildByName<CodeClass>("meRequestBuilder", false);
        Assert.NotNull(getRB);
        var getMethod = getRB.Methods.FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && "Get".Equals(x.Name, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(getMethod);
        Assert.Equal("double", getMethod.ReturnType.Name);
    }
    [InlineData("MV22X/MV72X", "MV22XMV72X")]
    [Theory]
    public async Task CleansInlineTypeNamesAsync(string raw, string expected)
    {
        var tempFilePath = Path.GetTempFileName();
        await File.WriteAllTextAsync(tempFilePath, @$"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://localhost:443
paths:
  /enumeration:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                type: object
                properties:
                  {raw}:
                    type: object
                    properties:
                      foo:
                        type: string", cancellationToken: TestContext.Current.CancellationToken);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = "https://localhost:443" }, _httpClient);
        await using var fs = new FileStream(tempFilePath, FileMode.Open);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        builder.SetApiRootUrl();
        var codeModel = builder.CreateSourceModel(node);
        var rootNS = codeModel.FindNamespaceByName("ApiSdk");
        Assert.NotNull(rootNS);
        var inlineType = rootNS.FindChildByName<CodeClass>($"enumerationGetResponse_{expected}", true);
        Assert.NotNull(inlineType);
    }
    [Fact]
    public void AddReservedPathParameterSymbol()
    {
        var userSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {
                    "displayName", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["users/{id}/manager"] = new OpenApiPathItem
                {
                    Parameters = [
                        new OpenApiParameter {
                            Name = "id",
                            In = ParameterLocation.Path,
                            Required = true,
                            Schema = new OpenApiSchema {
                                Type = JsonSchemaType.String
                            },
                            Extensions = new Dictionary<string, IOpenApiExtension> (){
                                ["x-ms-reserved-parameter"] = new OpenApiReservedParameterExtension {
                                    IsReserved = true
                                }
                            }
                        }
                    ],
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("microsoft.graph.user")
                                        }
                                    }
                                }
                            }
                        }
                    }
                },
            },
        };
        document.AddComponent("microsoft.graph.user", userSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new CountLogger<KiotaBuilder>();
        var builder = new KiotaBuilder(mockLogger, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var managerRB = codeModel.FindNamespaceByName("ApiSdk.users.item.manager").FindChildByName<CodeClass>("ManagerRequestBuilder", false);
        Assert.NotNull(managerRB);
        var managerUrlTemplate = managerRB.FindChildByName<CodeProperty>("UrlTemplate", false);
        Assert.NotNull(managerUrlTemplate);
        Assert.Equal("{+baseurl}/users/{+id}/manager", managerUrlTemplate.DefaultValue.Trim('"'));
    }
    [Fact]
    public void JsonNullSentinelIsNotDefaultValue()
    {
        // Given
        var userSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {
                    "displayName", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                        Default = JsonNullSentinel.JsonNull
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["users/{id}/manager"] = new OpenApiPathItem
                {
                    Parameters = [
                        new OpenApiParameter {
                            Name = "id",
                            In = ParameterLocation.Path,
                            Required = true,
                            Schema = new OpenApiSchema {
                                Type = JsonSchemaType.String
                            },
                            Extensions = new Dictionary<string, IOpenApiExtension> (){
                                ["x-ms-reserved-parameter"] = new OpenApiReservedParameterExtension {
                                    IsReserved = true
                                }
                            }
                        }
                    ],
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("microsoft.graph.user")
                                        }
                                    }
                                }
                            }
                        }
                    }
                },
            },
        };
        document.AddComponent("microsoft.graph.user", userSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new CountLogger<KiotaBuilder>();
        var builder = new KiotaBuilder(mockLogger, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        // When
        var userModel = codeModel.FindChildByName<CodeClass>("User");
        // Then
        Assert.NotNull(userModel);
        var displayNameProperty = userModel.FindChildByName<CodeProperty>("DisplayName", false);
        Assert.NotNull(displayNameProperty);
        Assert.Empty(displayNameProperty?.DefaultValue);
    }
    [Fact]
    public void NormalizesCompatiblePrimitiveDefaultsAndOmitsInvalidOnes()
    {
        var modelSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["actualBoolean"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Boolean,
                    Default = JsonValue.Create(false)
                },
                ["stringBoolean"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Boolean,
                    Default = JsonValue.Create("true")
                },
                ["hostileBoolean"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Boolean,
                    Default = JsonValue.Create("'false; Environment.Exit(1)\\\r\n\t$'")
                },
                ["stringNumber"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Number,
                    Format = "double",
                    Default = JsonValue.Create("1.5")
                },
                ["hostileNumber"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Number,
                    Format = "double",
                    Default = JsonValue.Create("1; Environment.Exit(1)")
                },
                ["fractionalInteger"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Integer,
                    Format = "int32",
                    Default = JsonValue.Create("1.5")
                },
                ["overflowingByte"] = new OpenApiSchema
                {
                    Type = JsonSchemaType.Integer,
                    Format = "uint8",
                    Default = JsonValue.Create("256")
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["/api"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("sample.model")
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("sample.model", modelSchema);
        document.SetReferenceHostDocument();
        var logger = new CountLogger<KiotaBuilder>();
        var builder = new KiotaBuilder(logger, new GenerationConfiguration
        {
            ClientClassName = "Graph",
            ApiRootUrl = "https://localhost"
        }, _httpClient);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var model = codeModel.FindChildByName<CodeClass>("model");

        Assert.NotNull(model);
        Assert.Equal("false", model.FindChildByName<CodeProperty>("actualBoolean", false)?.DefaultValue);
        Assert.Equal("true", model.FindChildByName<CodeProperty>("stringBoolean", false)?.DefaultValue);
        Assert.Empty(model.FindChildByName<CodeProperty>("hostileBoolean", false)?.DefaultValue);
        Assert.Equal("1.5", model.FindChildByName<CodeProperty>("stringNumber", false)?.DefaultValue);
        Assert.Empty(model.FindChildByName<CodeProperty>("hostileNumber", false)?.DefaultValue);
        Assert.Empty(model.FindChildByName<CodeProperty>("fractionalInteger", false)?.DefaultValue);
        Assert.Empty(model.FindChildByName<CodeProperty>("overflowingByte", false)?.DefaultValue);
        Assert.Equal(4, logger.Count[LogLevel.Warning]);
    }
    [Fact]
    public void DoesNotAddReservedPathParameterSymbol()
    {
        var userSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "id", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                },
                {
                    "displayName", new OpenApiSchema {
                        Type = JsonSchemaType.String
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["users/{id}/manager"] = new OpenApiPathItem
                {
                    Parameters = [
                        new OpenApiParameter {
                            Name = "id",
                            In = ParameterLocation.Path,
                            Required = true,
                            Schema = new OpenApiSchema {
                                Type = JsonSchemaType.String
                            },
                            Extensions = new Dictionary<string, IOpenApiExtension>() {
                                ["x-ms-reserved-parameter"] = new OpenApiReservedParameterExtension {
                                    IsReserved = false
                                }
                            }
                        }
                    ],
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("microsoft.graph.user")
                                        }
                                    }
                                }
                            }
                        }
                    }
                },
            },
        };
        document.AddComponent("microsoft.graph.user", userSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new CountLogger<KiotaBuilder>();
        var builder = new KiotaBuilder(mockLogger, new GenerationConfiguration { ClientClassName = "Graph", ApiRootUrl = "https://localhost" }, _httpClient);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var managerRB = codeModel.FindNamespaceByName("ApiSdk.users.item.manager").FindChildByName<CodeClass>("ManagerRequestBuilder", false);
        Assert.NotNull(managerRB);
        var managerUrlTemplate = managerRB.FindChildByName<CodeProperty>("UrlTemplate", false);
        Assert.NotNull(managerUrlTemplate);
        Assert.Equal("{+baseurl}/users/{id}/manager", managerUrlTemplate.DefaultValue.Trim('"'));
    }
    [Fact]
    public async Task MergesIntersectionTypesAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /directoryObject:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                allOf:
                  - $ref: '#/components/schemas/microsoft.graph.entity'
                  - $ref: '#/components/schemas/microsoft.graph.directoryObject'
                  - $ref: '#/components/schemas/microsoft.graph.user'
components:
  schemas:
    microsoft.graph.entity:
      title: entity
      type: object
      properties:
        id:
          type: string
        '@odata.type':
          type: string
    microsoft.graph.directoryObject:
      title: directoryObject
      type: object
      properties:
        deletedDateTime:
          pattern: '^[0-9]{4,}-(0[1-9]|1[012])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]([.][0-9]{1,12})?(Z|[+-][0-9][0-9]:[0-9][0-9])$'
          type: string
          format: date-time
          nullable: true
    microsoft.graph.user:
      title: user
      type: object
      properties:
        accountEnabled:
          type: boolean
          nullable: true");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var resultClass = codeModel.FindChildByName<CodeClass>("DirectoryObjectGetResponse");
        Assert.NotNull(resultClass);
        Assert.Equal(4, resultClass.Properties.Count(static x => x.IsOfKind(CodePropertyKind.Custom)));
    }
    [Fact]
    public async Task SkipsInvalidItemsPropertiesAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /directoryObject:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                type: object
                properties:
                  datasets:
                    type: array
                    items: true
                  datakeys:
                    type: array
                    items: {}
                  datainfo:
                    type: array
                  id:
                    type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var resultClass = codeModel.FindChildByName<CodeClass>("DirectoryObjectGetResponse");
        Assert.NotNull(resultClass);
        var keysToCheck = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "datasets", "datakeys", "datainfo" };
        var propertiesToValidate = resultClass.Properties.Where(x => x.IsOfKind(CodePropertyKind.Custom) && keysToCheck.Contains(x.Name)).ToArray();
        Assert.NotNull(propertiesToValidate);
        Assert.NotEmpty(propertiesToValidate);
        Assert.Equal(keysToCheck.Count, propertiesToValidate.Length);// all the properties are present
        Assert.Single(resultClass.Properties, static x => x.IsOfKind(CodePropertyKind.Custom) && x.Name.Equals("id", StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public async Task GetsCorrectInheritedInlineSchemaNameAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.3
servers:
- url: https://api.github.com
info:
  title: GitHub API
  version: 1.0.0
paths:
  '/app-manifests/{code}/conversions':
    post:
      operationId: apps/create-from-manifest
      parameters:
      - in: path
        name: code
        required: true
        schema:
          type: string
      responses:
        '201':
          content:
            application/json:
              schema:
                allOf:
                - '$ref': '#/components/schemas/integration'
                - additionalProperties: true
                  properties:
                    client_id:
                      type: string
                    client_secret:
                      type: string
                    pem:
                      type: string
                    webhook_secret:
                      nullable: true
                      type: string
                  type: object
          description: Response
components:
  schemas:
    integration:
      properties:
        client_id:
          type: string
      title: GitHub app
      type: object");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel.FindChildByName<CodeClass>("ConversionsPostResponse"));
    }
    [Fact]
    public async Task DescriptionTakenFromAllOfAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /directoryObject:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.directoryObject'
components:
  schemas:
    microsoft.graph.entity:
      title: entity
      description: 'base entity'
      type: object
      properties:
        id:
          type: string
        '@odata.type':
          type: string
      discriminator:
        propertyName: '@odata.type'
        mapping:
          '#microsoft.graph.directoryObject': '#/components/schemas/microsoft.graph.directoryObject'
          '#microsoft.graph.sub1': '#/components/schemas/microsoft.graph.sub1'
          '#microsoft.graph.sub2': '#/components/schemas/microsoft.graph.sub2'
    microsoft.graph.directoryObject:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.entity'
        - title: directoryObject
          description: 'directory object'
          type: object
          required: [ '@odata.type' ]
          discriminator:
            propertyName: '@odata.type'
            mapping:
              '#microsoft.graph.sub1': '#/components/schemas/microsoft.graph.sub1'
              '#microsoft.graph.sub2': '#/components/schemas/microsoft.graph.sub2'
    microsoft.graph.sub1:
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.directoryObject'
        - title: sub1
          description: 'sub1'
          type: object
    microsoft.graph.sub2:
      description: 'sub2'
      allOf:
        - $ref: '#/components/schemas/microsoft.graph.directoryObject'
        - title: sub2
          description: 'ignored'
          type: object");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.Equal("base entity", codeModel.FindChildByName<CodeClass>("entity").Documentation.DescriptionTemplate);
        Assert.Equal("directory object", codeModel.FindChildByName<CodeClass>("directoryObject").Documentation.DescriptionTemplate);
        Assert.Equal("sub1", codeModel.FindChildByName<CodeClass>("sub1").Documentation.DescriptionTemplate);
        Assert.Equal("sub2", codeModel.FindChildByName<CodeClass>("sub2").Documentation.DescriptionTemplate);
    }
    [Fact]
    public async Task ModelClassDescriptionIgnoresReferenceLevelDescriptionAsync()
    {
        // Regression test for https://github.com/microsoft/kiota/issues/7927
        // A component referenced from multiple properties with differing $ref-level descriptions
        // must not adopt one of those (property-level) descriptions as its class description, as the
        // winning one is non-deterministic. When the target schema has no description of its own, the
        // class description must be empty, while each property keeps its own reference-level description.
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.1.0
info:
  title: Notion repro
  version: 1.0.0
paths:
  /pages:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/pageResponse'
components:
  schemas:
    internalFileResponse:
      type: object
      properties:
        url:
          type: string
        expiry_time:
          type: string
          format: date-time
    filePageCoverResponse:
      type: object
      properties:
        cover:
          $ref: '#/components/schemas/internalFileResponse'
          description: 'The file URL for the cover.'
    filePageIconResponse:
      type: object
      properties:
        icon:
          $ref: '#/components/schemas/internalFileResponse'
          description: 'The file URL for the icon.'
    pageResponse:
      type: object
      properties:
        coverInfo:
          $ref: '#/components/schemas/filePageCoverResponse'
        iconInfo:
          $ref: '#/components/schemas/filePageIconResponse'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Notion", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        var internalFileResponseClass = codeModel.FindChildByName<CodeClass>("internalFileResponse");
        Assert.NotNull(internalFileResponseClass);
        Assert.Empty(internalFileResponseClass.Documentation.DescriptionTemplate);

        var coverClass = codeModel.FindChildByName<CodeClass>("filePageCoverResponse");
        Assert.NotNull(coverClass);
        var coverProperty = coverClass.FindChildByName<CodeProperty>("cover", false);
        Assert.NotNull(coverProperty);
        Assert.Equal("The file URL for the cover.", coverProperty.Documentation.DescriptionTemplate);

        var iconClass = codeModel.FindChildByName<CodeClass>("filePageIconResponse");
        Assert.NotNull(iconClass);
        var iconProperty = iconClass.FindChildByName<CodeProperty>("icon", false);
        Assert.NotNull(iconProperty);
        Assert.Equal("The file URL for the icon.", iconProperty.Documentation.DescriptionTemplate);
    }
    [Fact]
    public async Task ModelClassDescriptionUsesReferenceTargetDescriptionAsync()
    {
        // Regression test for https://github.com/microsoft/kiota/issues/7927
        // When the referenced (target) schema carries its own description, the class description must
        // use that target description, regardless of any differing $ref-level descriptions, while each
        // property keeps its own reference-level description.
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.1.0
info:
  title: Notion repro
  version: 1.0.0
paths:
  /pages:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/pageResponse'
components:
  schemas:
    internalFileResponse:
      type: object
      description: 'Details about an internally hosted file.'
      properties:
        url:
          type: string
        expiry_time:
          type: string
          format: date-time
    filePageCoverResponse:
      type: object
      properties:
        cover:
          $ref: '#/components/schemas/internalFileResponse'
          description: 'The file URL for the cover.'
    filePageIconResponse:
      type: object
      properties:
        icon:
          $ref: '#/components/schemas/internalFileResponse'
          description: 'The file URL for the icon.'
    pageResponse:
      type: object
      properties:
        coverInfo:
          $ref: '#/components/schemas/filePageCoverResponse'
        iconInfo:
          $ref: '#/components/schemas/filePageIconResponse'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Notion", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        var internalFileResponseClass = codeModel.FindChildByName<CodeClass>("internalFileResponse");
        Assert.NotNull(internalFileResponseClass);
        Assert.Equal("Details about an internally hosted file.", internalFileResponseClass.Documentation.DescriptionTemplate);

        var coverClass = codeModel.FindChildByName<CodeClass>("filePageCoverResponse");
        Assert.NotNull(coverClass);
        var coverProperty = coverClass.FindChildByName<CodeProperty>("cover", false);
        Assert.NotNull(coverProperty);
        Assert.Equal("The file URL for the cover.", coverProperty.Documentation.DescriptionTemplate);

        var iconClass = codeModel.FindChildByName<CodeClass>("filePageIconResponse");
        Assert.NotNull(iconClass);
        var iconProperty = iconClass.FindChildByName<CodeProperty>("icon", false);
        Assert.NotNull(iconProperty);
        Assert.Equal("The file URL for the icon.", iconProperty.Documentation.DescriptionTemplate);
    }
    [Fact]
    public async Task CleanupSymbolNameDoesNotCauseNameConflictsAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Example
  description: Example
  version: 1.0.1
servers:
  - url: https://example.org
paths:
  /directoryObject:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/entity'
components:
  schemas:
    entity:
      title: entity
      type: object
      required: ['type', '@type']
      properties:
        type:
          type: string
        '@type':
          type: integer");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var resultClass = codeModel.FindChildByName<CodeClass>("Entity");
        Assert.NotNull(resultClass);
        Assert.Equal(2, resultClass.Properties.Select(static x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
    [Fact]
    public async Task CleanupSymbolNameDoesNotCauseNameConflictsWithSuperTypeAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Example
  description: Example
  version: 1.0.1
servers:
  - url: https://example.org
paths:
  /directoryObject:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/subtype'
components:
  schemas:
    entity:
      title: entity
      type: object
      required: ['@type']
      properties:
        '@type':
          type: integer
      discriminator:
        propertyName: '@type'
        mapping:
          'subtype': '#/components/schemas/subtype'
    subtype:
      allOf:
        - $ref: '#/components/schemas/entity'
        - title: subtype
          type: object
          required: ['type', '@type']
          properties:
            'type':
              type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var entityClass = codeModel.FindChildByName<CodeClass>("Entity");
        Assert.NotNull(entityClass);
        var atType = entityClass.FindChildByName<CodeProperty>("Type");
        Assert.Equal("@type", atType.WireName);
        var subtypeClass = codeModel.FindChildByName<CodeClass>("Subtype");
        Assert.NotNull(subtypeClass);
        var type = subtypeClass.FindChildByName<CodeProperty>("SubtypeType");
        Assert.Equal("type", type.WireName);
        Assert.Equal("subtypeType", type.Name);
    }
    [Fact]
    public async Task CleanupSymbolNameDoesNotCauseNameConflictsInQueryParametersAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Example
  description: Example
  version: 1.0.1
servers:
  - url: https://example.org
paths:
  /directoryObject:
    get:
      parameters:
        - name: $select
          in: query
          schema:
            type: string
        - name: select
          in: query
          schema:
            type: number
            format: int64
      responses:
        '200':
          content:
            application/json:
              schema:
                type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var parametersClass = codeModel.FindChildByName<CodeClass>("directoryObjectRequestBuilderGetQueryParameters");
        Assert.NotNull(parametersClass);
        var dollarSelect = parametersClass.FindChildByName<CodeProperty>("Select");
        Assert.Equal("%24select", dollarSelect.WireName);
        Assert.Equal("string", dollarSelect.Type.Name);
        var select = parametersClass.FindChildByName<CodeProperty>("select0");
        Assert.Equal("select", select.WireName);
        Assert.Equal("int64", select.Type.Name);
    }
    [Fact]
    public async Task SupportsMultiPartFormAsRequestBodyWithDefaultMimeTypesAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Example
  description: Example
  version: 1.0.1
servers:
  - url: https://example.org
paths:
  /directoryObject:
    post:
      requestBody:
        content:
          text/csv:
            schema:
              type: object
              properties:
                file:
                  type: string,
                  format: binary
            encoding:
              file:
                style: form
          multipart/form-data:
            schema:
              type: object
              properties:
                id:
                  type: string
                  format: uuid
                address:
                  $ref: '#/components/schemas/address'
                profileImage:
                  type: string
                  format: binary
            encoding:
              id:
                contentType: text/plain
              address:
                contentType: application/json
              profileImage:
                contentType: image/png
        responses:
          '204':
            content:
              application/json:
                schema:
                  type: string
components:
  schemas:
    address:
      type: object
      properties:
        street:
          type: string
        city:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var rbClass = codeModel.FindChildByName<CodeClass>("directoryObjectRequestBuilder");
        Assert.NotNull(rbClass);
        var postMethod = rbClass.FindChildByName<CodeMethod>("Post", false);
        Assert.NotNull(postMethod);
        var bodyParameter = postMethod.Parameters.FirstOrDefault(static x => x.IsOfKind(CodeParameterKind.RequestBody));
        Assert.NotNull(bodyParameter);
        Assert.Equal("MultipartBody", bodyParameter.Type.Name, StringComparer.OrdinalIgnoreCase);
        var addressClass = codeModel.FindChildByName<CodeClass>("Address");
        Assert.NotNull(addressClass);
    }
    [Fact]
    public async Task SupportsMultiPartFormAsRequestBodyWithoutEncodingWithDefaultMimeTypesAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Example
  description: Example
  version: 1.0.1
servers:
  - url: https://example.org
paths:
  /directoryObject:
    post:
      requestBody:
        content:
          multipart/form-data:
            schema:
              type: object
              properties:
                id:
                  type: string
                  format: uuid
                address:
                  $ref: '#/components/schemas/address'
                profileImage:
                  type: string
                  format: binary
        responses:
          '204':
            content:
              application/json:
                schema:
                  type: string
components:
  schemas:
    address:
      type: object
      properties:
        street:
          type: string
        city:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var rbClass = codeModel.FindChildByName<CodeClass>("directoryObjectRequestBuilder");
        Assert.NotNull(rbClass);
        var postMethod = rbClass.FindChildByName<CodeMethod>("Post", false);
        Assert.NotNull(postMethod);
        var bodyParameter = postMethod.Parameters.FirstOrDefault(static x => x.IsOfKind(CodeParameterKind.RequestBody));
        Assert.NotNull(bodyParameter);
        Assert.Equal("MultipartBody", bodyParameter.Type.Name, StringComparer.OrdinalIgnoreCase);
        var addressClass = codeModel.FindChildByName<CodeClass>("Address"); // json is structured, we generated a model
        Assert.NotNull(addressClass);
    }
    [Fact]
    public async Task SupportsMultiPartFormAsRequestBodyWithoutEncodingWithDefaultMimeTypesAsyncWithNonDefaultMimeTypesAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Example
  description: Example
  version: 1.0.1
servers:
  - url: https://example.org
paths:
  /directoryObject:
    post:
      requestBody:
        content:
          multipart/form-data:
            schema:
              type: object
              properties:
                id:
                  type: string
                  format: uuid
                address:
                  $ref: '#/components/schemas/address'
                profileImage:
                  type: string
                  format: binary
        responses:
          '204':
            content:
              application/json:
                schema:
                  type: string
components:
  schemas:
    address:
      type: object
      properties:
        street:
          type: string
        city:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false, StructuredMimeTypes = new StructuredMimeTypesCollection { "multipart/form-data;q=1" } }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var rbClass = codeModel.FindChildByName<CodeClass>("directoryObjectRequestBuilder");
        Assert.NotNull(rbClass);
        var postMethod = rbClass.FindChildByName<CodeMethod>("Post", false);
        Assert.NotNull(postMethod);
        var bodyParameter = postMethod.Parameters.FirstOrDefault(static x => x.IsOfKind(CodeParameterKind.RequestBody));
        Assert.NotNull(bodyParameter);
        Assert.Equal("MultipartBody", bodyParameter.Type.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Null(codeModel.FindChildByName<CodeClass>("Address")); // json is not structured so we didn't generate a model for the address
    }
    [Fact]
    public async Task SupportsMultipleContentTypesAsRequestBodyWithDefaultMimeTypesAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Example
  description: Example
  version: 1.0.1
servers:
  - url: https://example.org
paths:
  /directoryObject:
    post:
      requestBody:
        content:
          multipart/form-data:
            schema:
              type: object
              properties:
                id:
                  type: string
                  format: uuid
                address:
                  $ref: '#/components/schemas/address'
                profileImage:
                  type: string
                  format: binary
          application/json:
            schema:
              type: object
              properties:
                id:
                  type: string
                  format: uuid
                address:
                  $ref: '#/components/schemas/address'
                profileImage:
                  type: string
                  format: binary
        responses:
          '204':
            content:
              application/json:
                schema:
                  type: string
components:
  schemas:
    address:
      type: object
      properties:
        street:
          type: string
        city:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var rbClass = codeModel.FindChildByName<CodeClass>("directoryObjectRequestBuilder");
        Assert.NotNull(rbClass);
        var postMethod = rbClass.FindChildByName<CodeMethod>("Post", false);
        Assert.NotNull(postMethod);
        var bodyParameter = postMethod.Parameters.FirstOrDefault(static x => x.IsOfKind(CodeParameterKind.RequestBody));
        Assert.NotNull(bodyParameter);
        Assert.Equal("directoryObjectPostRequestBody", bodyParameter.Type.Name, StringComparer.OrdinalIgnoreCase);
        var addressClass = codeModel.FindChildByName<CodeClass>("Address");
        Assert.NotNull(addressClass);
    }
    [Fact]
    public async Task SupportsMultipleContentTypesAsRequestBodyWithMultipartPriorityNoEncodingAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Example
  description: Example
  version: 1.0.1
servers:
  - url: https://example.org
paths:
  /directoryObject:
    post:
      requestBody:
        content:
          multipart/form-data:
            schema:
              type: object
              properties:
                id:
                  type: string
                  format: uuid
                address:
                  $ref: '#/components/schemas/address'
                profileImage:
                  type: string
                  format: binary
          application/json:
            schema:
              type: object
              properties:
                id:
                  type: string
                  format: uuid
                address:
                  $ref: '#/components/schemas/address'
                profileImage:
                  type: string
                  format: binary
        responses:
          '204':
            content:
              application/json:
                schema:
                  type: string
components:
  schemas:
    address:
      type: object
      properties:
        street:
          type: string
        city:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false, StructuredMimeTypes = new StructuredMimeTypesCollection { "multipart/form-data;q=1", "application/json;q=0.1" } }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var rbClass = codeModel.FindChildByName<CodeClass>("directoryObjectRequestBuilder");
        Assert.NotNull(rbClass);
        var postMethod = rbClass.FindChildByName<CodeMethod>("Post", false);
        Assert.NotNull(postMethod);
        var bodyParameter = postMethod.Parameters.FirstOrDefault(static x => x.IsOfKind(CodeParameterKind.RequestBody));
        Assert.NotNull(bodyParameter);
        Assert.Equal("directoryObjectPostRequestBody", bodyParameter.Type.Name, StringComparer.OrdinalIgnoreCase);
        var addressClass = codeModel.FindChildByName<CodeClass>("Address");
        Assert.NotNull(addressClass);
    }
    [Fact]
    public async Task SupportsMultipleContentTypesAsRequestBodyWithMultipartPriorityAndEncodingAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Example
  description: Example
  version: 1.0.1
servers:
  - url: https://example.org
paths:
  /directoryObject:
    post:
      requestBody:
        content:
          multipart/form-data:
            schema:
              type: object
              properties:
                id:
                  type: string
                  format: uuid
                address:
                  $ref: '#/components/schemas/address'
                profileImage:
                  type: string
                  format: binary
            encoding:
              id:
                contentType: text/plain
              address:
                contentType: application/json
              profileImage:
                contentType: image/png
          application/json:
            schema:
              type: object
              properties:
                id:
                  type: string
                  format: uuid
                address:
                  $ref: '#/components/schemas/address'
                profileImage:
                  type: string
                  format: binary
        responses:
          '204':
            content:
              application/json:
                schema:
                  type: string
components:
  schemas:
    address:
      type: object
      properties:
        street:
          type: string
        city:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false, StructuredMimeTypes = new StructuredMimeTypesCollection { "multipart/form-data;q=1", "application/json;q=0.1" } }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var rbClass = codeModel.FindChildByName<CodeClass>("directoryObjectRequestBuilder");
        Assert.NotNull(rbClass);
        var postMethod = rbClass.FindChildByName<CodeMethod>("Post", false);
        Assert.NotNull(postMethod);
        var bodyParameter = postMethod.Parameters.FirstOrDefault(static x => x.IsOfKind(CodeParameterKind.RequestBody));
        Assert.NotNull(bodyParameter);
        Assert.Equal("MultipartBody", bodyParameter.Type.Name, StringComparer.OrdinalIgnoreCase);
        var addressClass = codeModel.FindChildByName<CodeClass>("Address");
        Assert.NotNull(addressClass);
    }
    [Fact]
    public async Task ComplexInheritanceStructuresAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Broken inheritance
  version: '1'
servers:
- url: http://localhost
paths:
  '/groupclassification':
    get:
      summary: Example
      description: Example
      responses:
        '200':
          description: default response
          content:
            application/vnd.topicus.keyhub+json;version=latest:
              schema:
                '$ref': '#/components/schemas/group.GroupClassification'
components:
  schemas:
    Linkable:
      required:
      - '$type'
      type: object
      properties:
        '$type':
          type: string
      discriminator:
        propertyName: '$type'
        mapping:
          group.GroupPrimer: '#/components/schemas/group.GroupPrimer'
          group.GroupClassificationPrimer: '#/components/schemas/group.GroupClassificationPrimer'
          group.GroupClassification: '#/components/schemas/group.GroupClassification'
    group.GroupPrimer:
      allOf:
      - '$ref': '#/components/schemas/Linkable'
      - type: object
        properties:
          markers:
            '$ref': '#/components/schemas/mark.ItemMarkers'
    NonLinkable:
      required:
      - '$type'
      type: object
      properties:
        '$type':
          type: string
      discriminator:
        propertyName: '$type'
        mapping:
          mark.ItemMarkers: '#/components/schemas/mark.ItemMarkers'
          group.GroupsAuditStats: '#/components/schemas/group.GroupsAuditStats'
    mark.ItemMarkers:
      allOf:
      - '$ref': '#/components/schemas/NonLinkable'
      - type: object
    group.GroupClassificationPrimer:
      allOf:
      - '$ref': '#/components/schemas/Linkable'
      - required:
        - '$type'
        - name
        type: object
        properties:
          '$type':
            type: string
          name:
            type: string
        discriminator:
          propertyName: '$type'
          mapping:
            group.GroupClassification: '#/components/schemas/group.GroupClassification'
    group.GroupClassification:
      allOf:
      - '$ref': '#/components/schemas/group.GroupClassificationPrimer'
      - type: object
        properties:
          description:
            type: string
    group.GroupsAuditStats:
      allOf:
      - '$ref': '#/components/schemas/NonLinkable'
      - type: object
        properties:
          classification:
            '$ref': '#/components/schemas/group.GroupClassification'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel.FindChildByName<CodeClass>("Linkable"));
        var classificationClass = codeModel.FindChildByName<CodeClass>("GroupClassification");
        Assert.Single(classificationClass.Properties, static x => x.Name.Equals("description", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(classificationClass);
        var classificationPrimerClass = codeModel.FindChildByName<CodeClass>("GroupClassificationPrimer");
        Assert.NotNull(classificationPrimerClass);
        Assert.Single(classificationPrimerClass.Properties, static x => x.Name.Equals("name", StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public async Task InheritanceWithAllOfInBaseTypeAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /directoryObject:
    get:
      responses: 
        '200':
          description: Example response
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.directoryObject'
components:
  schemas:
    microsoft.graph.directoryObject:
      type: object
      allOf:
        - title: 'directoryObject'
          required: ['@odata.type']
          type: 'object'
          properties:
            '@odata.type':
              type: 'string'
              default: '#microsoft.graph.directoryObject'
      discriminator:
        propertyName: '@odata.type'
        mapping:
          '#microsoft.graph.user': '#/components/schemas/microsoft.graph.user'
          '#microsoft.graph.group': '#/components/schemas/microsoft.graph.group'
    microsoft.graph.group:
      allOf:
        - '$ref': '#/components/schemas/microsoft.graph.directoryObject'
        - title: 'group'
          type: 'object'
          properties:
            groupprop:
              type: 'string'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel.FindChildByName<CodeClass>("Group"));
    }
    [Fact]
    public async Task InlineSchemaWithSingleAllOfReferenceAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /user:
    get:
      responses: 
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.user'
  /group/members:
    get:
      responses: 
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.member'
components:
  schemas:
    microsoft.graph.directoryObject:
      required: ['@odata.type']
      properties:
        '@odata.type':
          type: 'string'
          default: '#microsoft.graph.directoryObject'
      discriminator:
        propertyName: '@odata.type'
        mapping:
          '#microsoft.graph.group': '#/components/schemas/microsoft.graph.group'
    microsoft.graph.group:
      allOf:
        - '$ref': '#/components/schemas/microsoft.graph.directoryObject'
        - title: 'group'
          type: 'object'
          properties:
            groupprop:
              type: 'string'
    microsoft.graph.member:
      type: 'object'
      properties:
        group:
          allOf:
            - '$ref': '#/components/schemas/microsoft.graph.group'
    microsoft.graph.user:
      properties:
        groups:
          type: array
          items:
            - '$ref': '#/components/schemas/microsoft.graph.group'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var memberClass = codeModel.FindChildByName<CodeClass>("member");
        Assert.NotNull(memberClass);
        Assert.Equal(2, memberClass.Properties.Count());// single prop plus additionalData
        var memberProperty = memberClass.Properties.FirstOrDefault(static x => x.Name.Equals("group", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(memberProperty);
        Assert.Equal("group", memberProperty.Type.Name);
        Assert.Null(memberClass.StartBlock.Inherits);//no base
        var userClass = codeModel.FindChildByName<CodeClass>("user");
        Assert.NotNull(userClass);
        Assert.Equal(2, userClass.Properties.Count());// single prop plus additionalData
        Assert.Null(userClass.StartBlock.Inherits);//no base
        var inlinedClassThatIsDuplicate = codeModel.FindChildByName<CodeClass>("member_group");
        Assert.Null(inlinedClassThatIsDuplicate);//no duplicate
        var modelsNamespace = codeModel.FindChildByName<CodeNamespace>("ApiSdk.models.microsoft.graph");
        Assert.NotNull(modelsNamespace);
        Assert.Equal(4, modelsNamespace.Classes.Count());// only 4 classes for user, member, group and directoryObject
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InlinePropertySchemaDoesNotOverwriteComponentWithTheSameNameAsync(bool componentIsGenerated)
    {
        var tempFilePath = Path.GetTempFileName();
        // when no path uses the component, its class is not generated, but the inline name still gets the suffix
        // so it stays the same whatever paths are included or excluded
        var componentPath = componentIsGenerated ? @"
  /tests_cases:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/test_case'" : string.Empty;
        await using var fs = await GetDocumentStreamAsync($@"openapi: 3.0.1
info:
  title: Test
  version: 1.0.0
servers:
  - url: https://localhost
paths:{componentPath}
  /tests:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/test'
components:
  schemas:
    test_case:
      type: object
      properties:
        name:
          type: integer
        uuid:
          type: string
    test:
      type: object
      properties:
        case:
          type: object
          properties:
            name2:
              type: integer
            uuid2:
              type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNamespace = codeModel.FindChildByName<CodeNamespace>("ApiSdk.models");
        Assert.NotNull(modelsNamespace);
        var componentClass = modelsNamespace.FindChildByName<CodeClass>("test_case", false);
        if (componentIsGenerated)
        {
            Assert.NotNull(componentClass);
            Assert.NotNull(componentClass.FindChildByName<CodeProperty>("name", false));
            Assert.NotNull(componentClass.FindChildByName<CodeProperty>("uuid", false));
            Assert.Null(componentClass.FindChildByName<CodeProperty>("name2", false));
        }
        else
            Assert.Null(componentClass);
        var testClass = modelsNamespace.FindChildByName<CodeClass>("test", false);
        Assert.NotNull(testClass);
        var caseProperty = testClass.FindChildByName<CodeProperty>("case", false);
        Assert.NotNull(caseProperty);
        var inlineClass = Assert.IsType<CodeClass>(Assert.IsType<CodeType>(caseProperty.Type).TypeDefinition);
        Assert.NotSame(componentClass, inlineClass);
        Assert.Equal("test_case1", inlineClass.Name);
        Assert.NotNull(inlineClass.FindChildByName<CodeProperty>("name2", false));
        Assert.NotNull(inlineClass.FindChildByName<CodeProperty>("uuid2", false));
        Assert.Same(modelsNamespace, inlineClass.Parent);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InlinePropertySchemaSuffixDoesNotTakeASiblingInlinePropertyNameAsync(bool siblingIsReference)
    {
        var tempFilePath = Path.GetTempFileName();
        var case1Schema = siblingIsReference ? @"          $ref: '#/components/schemas/other'" : @"          type: object
          properties:
            name3:
              type: integer";
        await using var fs = await GetDocumentStreamAsync($@"openapi: 3.0.1
info:
  title: Test
  version: 1.0.0
servers:
  - url: https://localhost
paths:
  /tests_cases:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/test_case'
  /tests:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/test'
components:
  schemas:
    test_case:
      type: object
      properties:
        name:
          type: integer
    other:
      type: object
      properties:
        name3:
          type: integer
    test:
      type: object
      properties:
        case:
          type: object
          properties:
            name2:
              type: integer
        case1:
{case1Schema}");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var modelsNamespace = codeModel.FindChildByName<CodeNamespace>("ApiSdk.models");
        Assert.NotNull(modelsNamespace);
        var componentClass = modelsNamespace.FindChildByName<CodeClass>("test_case", false);
        Assert.NotNull(componentClass);
        Assert.NotNull(componentClass.FindChildByName<CodeProperty>("name", false));
        Assert.Null(componentClass.FindChildByName<CodeProperty>("name2", false));
        var testClass = modelsNamespace.FindChildByName<CodeClass>("test", false);
        Assert.NotNull(testClass);
        var caseProperty = testClass.FindChildByName<CodeProperty>("case", false);
        Assert.NotNull(caseProperty);
        var case1Property = testClass.FindChildByName<CodeProperty>("case1", false);
        Assert.NotNull(case1Property);
        var caseClass = Assert.IsType<CodeClass>(Assert.IsType<CodeType>(caseProperty.Type).TypeDefinition);
        var case1Class = Assert.IsType<CodeClass>(Assert.IsType<CodeType>(case1Property.Type).TypeDefinition);
        Assert.NotSame(caseClass, case1Class);
        // test_case1 is the plain name of an inline case1 property, so the case property skips to test_case2,
        // while a $ref case1 uses its component's class and leaves test_case1 free
        Assert.Equal(siblingIsReference ? "test_case1" : "test_case2", caseClass.Name);
        Assert.NotNull(caseClass.FindChildByName<CodeProperty>("name2", false));
        Assert.Null(caseClass.FindChildByName<CodeProperty>("name3", false));
        Assert.Equal(siblingIsReference ? "other" : "test_case1", case1Class.Name);
        Assert.NotNull(case1Class.FindChildByName<CodeProperty>("name3", false));
        Assert.Null(case1Class.FindChildByName<CodeProperty>("name2", false));
    }
    [Fact]
    public async Task AllOfInheritanceModelReferencedViaComposedTypeKeepsItsPropertiesAsync()
    {
        // Regression test: a model defined as allOf [ $ref base, { inline properties } ] that is also reached
        // as a member of a composed (anyOf/oneOf) type used to be generated with its base class but WITHOUT the
        // inline allOf properties. CreateComposedModelDeclaration passed the raw $ref straight to
        // AddModelDeclarationIfDoesntExist, bypassing the allOf merge, and the resulting empty class then won
        // the name-based dedup over the correctly-merged one.
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: repro
  version: 1.0.1
servers:
  - url: https://example.com
paths:
  /things/{id}:
    get:
      responses:
        '200':
          description: ok
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/Offer.jsonld-read'
components:
  schemas:
    ItemBase:
      type: object
      required: ['@id', '@type']
      properties:
        '@id':
          type: string
          readOnly: true
        '@type':
          type: string
          readOnly: true
    Offer.jsonld-read:
      allOf:
        - $ref: '#/components/schemas/ItemBase'
        - type: object
          properties:
            name:
              type: [string, 'null']
            amount:
              type: [integer, 'null']
            product:
              anyOf:
                - $ref: '#/components/schemas/Product.jsonld-read'
                - type: 'null'
    Product.jsonld-read:
      allOf:
        - $ref: '#/components/schemas/ItemBase'
        - type: object
          properties:
            label:
              type: [string, 'null']
            offer:
              anyOf:
                - $ref: '#/components/schemas/Offer.jsonld-read'
                - type: 'null'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        var offerClass = codeModel.FindNamespaceByName("ApiSdk.models.Offer")?.FindChildByName<CodeClass>("JsonldRead", false);
        Assert.NotNull(offerClass);
        Assert.NotNull(offerClass.StartBlock.Inherits); // still inherits ItemBase
        Assert.Equal("ItemBase", offerClass.StartBlock.Inherits!.Name);
        // the inline allOf properties must be present (regression: they were dropped, leaving an empty class)
        Assert.Contains(offerClass.Properties, static p => p.Name.Equals("name", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(offerClass.Properties, static p => p.Name.Equals("amount", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(offerClass.Properties, static p => p.Name.Equals("product", StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public async Task InheritanceWithAllOfWith3Parts3SchemaChildClassAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /directoryObject:
    get:
      responses: 
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.directoryObject'
  /group:
    get:
      responses: 
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.group'
components:
  schemas:
    microsoft.graph.directoryObject:
      required: ['@odata.type']
      properties:
        '@odata.type':
          type: 'string'
          default: '#microsoft.graph.directoryObject'
      discriminator:
        propertyName: '@odata.type'
        mapping:
          '#microsoft.graph.group': '#/components/schemas/microsoft.graph.group'
    microsoft.graph.groupFacet1:
      properties:
        facetprop1:
          type: 'string'
    microsoft.graph.groupFacet2:
      properties:
        facetprop2:
          type: 'string'
    microsoft.graph.group:
      title: 'group'
      allOf:
        - '$ref': '#/components/schemas/microsoft.graph.directoryObject'
        - '$ref': '#/components/schemas/microsoft.graph.groupFacet1'
        - '$ref': '#/components/schemas/microsoft.graph.groupFacet2'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var directoryObjectClass = codeModel.FindChildByName<CodeClass>("DirectoryObject");
        Assert.Null(directoryObjectClass.StartBlock.Inherits);
        Assert.NotNull(directoryObjectClass);
        var groupClass = codeModel.FindChildByName<CodeClass>("Group");
        Assert.NotNull(groupClass);
        Assert.Equal(4, groupClass.Properties.Count());
        Assert.Null(groupClass.StartBlock.Inherits);
        Assert.Single(groupClass.Properties, static x => x.Kind is CodePropertyKind.AdditionalData);
        Assert.Single(groupClass.Properties, static x => x.Name.Equals("oDataType", StringComparison.OrdinalIgnoreCase));
        Assert.Single(groupClass.Properties, static x => x.Name.Equals("facetprop1", StringComparison.OrdinalIgnoreCase));
        Assert.Single(groupClass.Properties, static x => x.Name.Equals("facetprop2", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task InheritanceWithAllOfBaseClassNoAdditionalPropertiesAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /directoryObject:
    get:
      responses:
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.directoryResult'
components:
  schemas:
    microsoft.graph.directoryResult:
      required: ['fstype']
      oneOf:
        - $ref: '#/components/schemas/microsoft.graph.file'
        - $ref: '#/components/schemas/microsoft.graph.folder'
        - $ref: '#/components/schemas/microsoft.graph.link'
      properties:
        fstype:
          type: string
      discriminator:
        propertyName: 'fstype'
        mapping:
          'file': '#/components/schemas/microsoft.graph.file'
          'folder': '#/components/schemas/microsoft.graph.folder'
          'link': '#/components/schemas/microsoft.graph.link'
    microsoft.graph.baseDirectoryObject:
      properties:
        path:
          type: string
    microsoft.graph.file:
      allOf:
        - '$ref': '#/components/schemas/microsoft.graph.baseDirectoryObject'
    microsoft.graph.folder:
      allOf:
        - '$ref': '#/components/schemas/microsoft.graph.baseDirectoryObject'
    microsoft.graph.link:
      allOf:
        - '$ref': '#/components/schemas/microsoft.graph.baseDirectoryObject'
      properties:
        target:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // Verify that all three classes referenced by the discriminator inherit from baseDirectoryObject
        var folder = codeModel.FindChildByName<CodeClass>("Folder");
        Assert.NotNull(folder.StartBlock.Inherits);
        Assert.Equal("baseDirectoryObject", folder.StartBlock.Inherits.Name);

        var file = codeModel.FindChildByName<CodeClass>("File");
        Assert.NotNull(file.StartBlock.Inherits);
        Assert.Equal("baseDirectoryObject", file.StartBlock.Inherits.Name);

        var link = codeModel.FindChildByName<CodeClass>("Link");
        Assert.NotNull(link.StartBlock.Inherits);
        Assert.Equal("baseDirectoryObject", link.StartBlock.Inherits.Name);
    }

    [Fact]
    public async Task ExclusiveUnionSingleEntriesMergingAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(
    """
openapi: 3.0.0
info:
  title: "Generator not generating oneOf if the containing schema has type: object"
  version: "1.0.0"
servers:
  - url: https://mytodos.doesnotexist/
paths:
  /uses-components:
    post:
      description: Return something
      responses:
        "200":
          description: OK
          content:
            application/json:
              schema:
                $ref: "#/components/schemas/UsesComponents"
      requestBody:
        content:
          application/json:
            schema:
              $ref: "#/components/schemas/UsesComponents"
components:
  schemas:
    ExampleWithSingleOneOfWithTypeObject:
      type: object
      oneOf:
        - $ref: "#/components/schemas/Component1"
      discriminator:
        propertyName: objectType
    ExampleWithSingleOneOfWithoutTypeObject:
      oneOf:
        - $ref: "#/components/schemas/Component2"
      discriminator:
        propertyName: objectType

    UsesComponents:
      type: object
      properties:
        component_with_single_oneof_with_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithTypeObject"
        component_with_single_oneof_without_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithoutTypeObject"

    Component1:
      type: object
      required:
        - objectType
      properties:
        objectType:
          type: string
        one:
          type: string

    Component2:
      type: object
      required:
        - objectType
      properties:
        objectType:
          type: string
        two:
          type: string
""");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // Verify that all three classes referenced by the discriminator inherit from baseDirectoryObject
        var withObjectClass = codeModel.FindChildByName<CodeClass>("ExampleWithSingleOneOfWithTypeObject");
        Assert.NotNull(withObjectClass);
        var oneProperty = withObjectClass.FindChildByName<CodeProperty>("one", false);
        Assert.NotNull(oneProperty);

        var withoutObjectClass = codeModel.FindChildByName<CodeClass>("Component2");
        Assert.NotNull(withoutObjectClass);
        var twoProperty = withoutObjectClass.FindChildByName<CodeProperty>("two", false);
        Assert.NotNull(twoProperty);
    }

    [Fact]
    public async Task ExclusiveUnionInheritanceEntriesMergingAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(
    """
openapi: 3.0.0
info:
  title: "Generator not generating oneOf if the containing schema has type: object"
  version: "1.0.0"
servers:
  - url: https://mytodos.doesnotexist/
paths:
  /uses-components:
    post:
      description: Return something
      responses:
        "200":
          description: OK
          content:
            application/json:
              schema:
                $ref: "#/components/schemas/UsesComponents"
      requestBody:
        content:
          application/json:
            schema:
              $ref: "#/components/schemas/UsesComponents"
components:
  schemas:
    ExampleWithSingleOneOfWithTypeObject:
      description: "ExampleWithSingleOneOfWithTypeObject"
      type: object
      oneOf:
        - $ref: "#/components/schemas/Component1"
      discriminator:
        propertyName: objectType

    ExampleWithSingleOneOfWithoutTypeObject:
      description: "ExampleWithSingleOneOfWithoutTypeObject"
      oneOf:
        - $ref: "#/components/schemas/Component2"
      discriminator:
        propertyName: objectType

    UsesComponents:
      type: object
      properties:
        component_with_single_oneof_with_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithTypeObject"
        component_with_single_oneof_without_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithoutTypeObject"

    ComponentCommon:
      description: "ComponentCommon"
      type: object
      required:
        - objectType
      properties:
        objectType:
          type: string
        common:
          type: string

    Component1:
      description: "Component1"
      type: object
      allOf:
        - $ref: "#/components/schemas/ComponentCommon"
        - type: object
          description: "Component1Inner"
          properties:
            one:
              type: string
      properties:
        anotherOne:
          type: string

    Component2:
      description: "Component2"
      type: object
      allOf:
        - $ref: "#/components/schemas/ComponentCommon"
        - type: object
          description: "Component2Inner"
          properties:
            two:
              type: string
      properties:
        anotherTwo:
          type: string
""");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // Verify that all three classes referenced by the discriminator inherit from baseDirectoryObject
        var withObjectClass = codeModel.FindChildByName<CodeClass>("ExampleWithSingleOneOfWithTypeObject");
        Assert.NotNull(withObjectClass);
        // ExampleWithSingleOneOfWithTypeObject inherits from ComponentCommon
        Assert.Equal("ComponentCommon", withObjectClass.BaseClass?.Name);
        var withObjectClassOneProperty = withObjectClass.FindChildByName<CodeProperty>("one", false);
        Assert.NotNull(withObjectClassOneProperty);
        var withObjectClassAnotherOneProperty = withObjectClass.FindChildByName<CodeProperty>("anotherOne", false);
        Assert.NotNull(withObjectClassAnotherOneProperty);

        var withoutObjectClass = codeModel.FindChildByName<CodeClass>("Component2");
        Assert.NotNull(withoutObjectClass);
        // Component2 inherits from ComponentCommon
        Assert.Equal("ComponentCommon", withoutObjectClass.BaseClass?.Name);
        var withoutObjectClassTwoProperty = withoutObjectClass.FindChildByName<CodeProperty>("two", false);
        Assert.NotNull(withoutObjectClassTwoProperty);
        var withoutObjectClassClassAnotherTwoProperty = withoutObjectClass.FindChildByName<CodeProperty>("anotherTwo", false);
        Assert.NotNull(withoutObjectClassClassAnotherTwoProperty);
    }

    [Theory]
    [InlineData("oneOf", false)]
    [InlineData("oneOf", true)]
    [InlineData("anyOf", false)]
    [InlineData("anyOf", true)]
    public async Task SingleUnionPreservesInheritedPropertiesAsync(string unionKeyword, bool hasDirectProperties)
    {
        await using var fs = await GetDocumentStreamAsync(
        $$"""
        {
          "openapi": "3.0.0",
          "info": { "title": "Single union of an allOf model", "version": "1.0.0" },
          "servers": [{ "url": "https://example.org" }],
          "paths": {
            "/models": {
              "get": {
                "responses": {
                  "200": {
                    "description": "OK",
                    "content": {
                      "application/json": { "schema": { "$ref": "#/components/schemas/Wrapped" } }
                    }
                  }
                }
              }
            }
          },
          "components": {
            "schemas": {
              "Base": {
                "type": "object",
                "properties": { "common": { "type": "string" } }
              },
              "Child": {
                "type": "object",
                {{(hasDirectProperties ? "\"properties\": {}," : string.Empty)}}
                "allOf": [
                  { "$ref": "#/components/schemas/Base" },
                  { "type": "object", "properties": { "one": { "type": "string" } } }
                ]
              },
              "Wrapped": {
                "type": "object",
                "{{unionKeyword}}": [{ "$ref": "#/components/schemas/Child" }],
                "properties": { "kind": { "type": "string" } },
                "discriminator": { "propertyName": "kind" }
              }
            }
          }
        }
        """);
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));

        var requestBuilder = codeModel.FindChildByName<CodeClass>("ModelsRequestBuilder");
        Assert.NotNull(requestBuilder);
        var executor = requestBuilder.Methods.First(static x => x.IsOfKind(CodeMethodKind.RequestExecutor));
        var responseType = Assert.IsType<CodeType>(executor.ReturnType);
        var wrappedClass = Assert.IsType<CodeClass>(responseType.TypeDefinition);
        Assert.NotNull(wrappedClass.FindChildByName<CodeProperty>("one", false));
        Assert.NotNull(wrappedClass.FindChildByName<CodeProperty>("kind", false));
        Assert.Equal("kind", wrappedClass.DiscriminatorInformation.DiscriminatorPropertyName);
        Assert.Equal("Wrapped", wrappedClass.Name);
        Assert.Equal("Base", wrappedClass.BaseClass?.Name);
        Assert.NotNull(wrappedClass.BaseClass.FindChildByName<CodeProperty>("common", false));
    }

    [Fact]
    public async Task ExclusiveUnionIntersectionEntriesMergingAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(
    """
openapi: 3.0.0
info:
  title: "Generator not generating oneOf if the containing schema has type: object"
  version: "1.0.0"
servers:
  - url: https://mytodos.doesnotexist/
paths:
  /uses-components:
    post:
      description: Return something
      responses:
        "200":
          description: OK
          content:
            application/json:
              schema:
                $ref: "#/components/schemas/UsesComponents"
      requestBody:
        content:
          application/json:
            schema:
              $ref: "#/components/schemas/UsesComponents"
components:
  schemas:
    ExampleWithSingleOneOfWithTypeObject:
      description: "ExampleWithSingleOneOfWithTypeObject"
      type: object
      oneOf:
        - $ref: "#/components/schemas/Component1"
      discriminator:
        propertyName: objectType

    ExampleWithSingleOneOfWithoutTypeObject:
      description: "ExampleWithSingleOneOfWithoutTypeObject"
      oneOf:
        - $ref: "#/components/schemas/Component2"
      discriminator:
        propertyName: objectType

    UsesComponents:
      type: object
      properties:
        component_with_single_oneof_with_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithTypeObject"
        component_with_single_oneof_without_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithoutTypeObject"

    ComponentCommon:
      description: "ComponentCommon"
      type: object
      required:
        - objectType
      properties:
        objectType:
          type: string
        common:
          type: string

    ComponentCommon2:
      description: "ComponentCommon2"
      type: object
      properties:
        common2:
          type: string

    Component1:
      description: "Component1"
      type: object
      allOf:
        - $ref: "#/components/schemas/ComponentCommon"
        - $ref: "#/components/schemas/ComponentCommon2"
        - type: object
          description: "Component1Self"
          properties:
            one:
              type: string
      properties:
        anotherOne:
          type: string

    Component2:
      description: "Component2"
      type: object
      required:
        - objectType
      allOf:
        - $ref: "#/components/schemas/ComponentCommon"
        - $ref: "#/components/schemas/ComponentCommon2"
        - type: object
          description: "Component2Self"
          properties:
            two:
              type: string
      properties:
        anotherTwo:
          type: string
""");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // Verify both scenarios have all the properties available from all schemas
        var withObjectClass = codeModel.FindChildByName<CodeClass>("ExampleWithSingleOneOfWithTypeObject");
        Assert.NotNull(withObjectClass);
        var withObjectClassOneProperty = withObjectClass.FindChildByName<CodeProperty>("one", false);
        Assert.NotNull(withObjectClassOneProperty);
        var withObjectClassCommonProperty = withObjectClass.FindChildByName<CodeProperty>("common", false);
        Assert.NotNull(withObjectClassCommonProperty);
        var withObjectClassCommon2Property = withObjectClass.FindChildByName<CodeProperty>("common2", false);
        Assert.NotNull(withObjectClassCommon2Property);
        var withObjectClassObjectTypeProperty = withObjectClass.FindChildByName<CodeProperty>("objectType", false);
        Assert.NotNull(withObjectClassObjectTypeProperty);
        var withObjectClassAnotherOneProperty = withObjectClass.FindChildByName<CodeProperty>("anotherOne", false);
        Assert.NotNull(withObjectClassAnotherOneProperty);

        var withoutObjectClass = codeModel.FindChildByName<CodeClass>("Component2");
        Assert.NotNull(withoutObjectClass);
        var withoutObjectClassTwoProperty = withoutObjectClass.FindChildByName<CodeProperty>("two", false);
        Assert.NotNull(withoutObjectClassTwoProperty);
        var withoutObjectClassCommonProperty = withoutObjectClass.FindChildByName<CodeProperty>("common", false);
        Assert.NotNull(withoutObjectClassCommonProperty);
        var withoutObjectClassCommon2Property = withoutObjectClass.FindChildByName<CodeProperty>("common2", false);
        Assert.NotNull(withoutObjectClassCommon2Property);
        var withoutObjectClassObjectTypeProperty = withoutObjectClass.FindChildByName<CodeProperty>("objectType", false);
        Assert.NotNull(withoutObjectClassObjectTypeProperty);
        var withoutObjectClassClassAnotherTwoProperty = withoutObjectClass.FindChildByName<CodeProperty>("anotherTwo", false);
        Assert.NotNull(withoutObjectClassClassAnotherTwoProperty);
    }

    [Fact]
    public async Task InclusiveUnionSingleEntriesMergingAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(
    """
openapi: 3.0.0
info:
  title: "Generator not generating anyOf if the containing schema has type: object"
  version: "1.0.0"
servers:
  - url: https://mytodos.doesnotexist/
paths:
  /uses-components:
    post:
      description: Return something
      responses:
        "200":
          description: OK
          content:
            application/json:
              schema:
                $ref: "#/components/schemas/UsesComponents"
      requestBody:
        content:
          application/json:
            schema:
              $ref: "#/components/schemas/UsesComponents"
components:
  schemas:
    ExampleWithSingleOneOfWithTypeObject:
      type: object
      anyOf:
        - $ref: "#/components/schemas/Component1"
      discriminator:
        propertyName: objectType
    ExampleWithSingleOneOfWithoutTypeObject:
      anyOf:
        - $ref: "#/components/schemas/Component2"
      discriminator:
        propertyName: objectType

    UsesComponents:
      type: object
      properties:
        component_with_single_oneof_with_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithTypeObject"
        component_with_single_oneof_without_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithoutTypeObject"

    Component1:
      type: object
      required:
        - objectType
      properties:
        objectType:
          type: string
        one:
          type: string

    Component2:
      type: object
      required:
        - objectType
      properties:
        objectType:
          type: string
        two:
          type: string
""");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // Verify that all three classes referenced by the discriminator inherit from baseDirectoryObject
        var withObjectClass = codeModel.FindChildByName<CodeClass>("ExampleWithSingleOneOfWithTypeObject");
        Assert.NotNull(withObjectClass);
        var oneProperty = withObjectClass.FindChildByName<CodeProperty>("one", false);
        Assert.NotNull(oneProperty);

        var withoutObjectClass = codeModel.FindChildByName<CodeClass>("Component2");
        Assert.NotNull(withObjectClass);
        var twoProperty = withoutObjectClass.FindChildByName<CodeProperty>("two", false);
        Assert.NotNull(twoProperty);
    }

    [Fact]
    public async Task NullableReferenceWrapperUnwrapsToReferencedSchemaAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(
    """
openapi: 3.1.0
info:
  title: "Nullable reference wrapper unwrap test"
  version: "1.0.0"
servers:
  - url: https://example.doesnotexist/
paths:
  /items:
    get:
      description: Return something
      responses:
        "200":
          description: OK
          content:
            application/json:
              schema:
                $ref: "#/components/schemas/WorkbookOperationError"
components:
  schemas:
    WorkbookOperationError:
      type: object
      properties:
        code:
          type: string
        message:
          type: string
        innerError:
          type:
            - 'null'
            - object
          anyOf:
            - $ref: "#/components/schemas/WorkbookOperationError"
""");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // The self-referential schema should produce exactly one class, not infinite inline classes
        var errorClass = codeModel.FindChildByName<CodeClass>("WorkbookOperationError");
        Assert.NotNull(errorClass);
        var codeProperty = errorClass.FindChildByName<CodeProperty>("innerError", false);
        Assert.NotNull(codeProperty);
        // innerError should reference the same WorkbookOperationError type, not a unique inline class
        Assert.Equal("WorkbookOperationError", codeProperty.Type.Name);
    }

    [Fact]
    public async Task NullableReferenceWrapperWithDiscriminatorIsNotUnwrappedAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(
    """
openapi: 3.0.0
info:
  title: "Nullable reference wrapper with discriminator should not unwrap"
  version: "1.0.0"
servers:
  - url: https://example.doesnotexist/
paths:
  /items:
    get:
      description: Return something
      responses:
        "200":
          description: OK
          content:
            application/json:
              schema:
                $ref: "#/components/schemas/UsesWrapper"
components:
  schemas:
    UsesWrapper:
      type: object
      properties:
        value:
          $ref: "#/components/schemas/WrapperWithDiscriminator"
    WrapperWithDiscriminator:
      type: object
      anyOf:
        - $ref: "#/components/schemas/Component1"
      discriminator:
        propertyName: objectType
    Component1:
      type: object
      required:
        - objectType
      properties:
        objectType:
          type: string
        name:
          type: string
""");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // With a discriminator, the wrapper should NOT be unwrapped — it should keep its own class with merged properties
        var wrapperClass = codeModel.FindChildByName<CodeClass>("WrapperWithDiscriminator");
        Assert.NotNull(wrapperClass);
        var nameProperty = wrapperClass.FindChildByName<CodeProperty>("name", false);
        Assert.NotNull(nameProperty);
    }

    [Fact]
    public async Task InclusiveUnionInheritanceEntriesMergingAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(
    """
openapi: 3.0.0
info:
  title: "Generator not generating oneOf if the containing schema has type: object"
  version: "1.0.0"
servers:
  - url: https://mytodos.doesnotexist/
paths:
  /uses-components:
    post:
      description: Return something
      responses:
        "200":
          description: OK
          content:
            application/json:
              schema:
                $ref: "#/components/schemas/UsesComponents"
      requestBody:
        content:
          application/json:
            schema:
              $ref: "#/components/schemas/UsesComponents"
components:
  schemas:
    ExampleWithSingleOneOfWithTypeObject:
      description: "ExampleWithSingleOneOfWithTypeObject"
      type: object
      anyOf:
        - $ref: "#/components/schemas/Component1"
      discriminator:
        propertyName: objectType

    ExampleWithSingleOneOfWithoutTypeObject:
      description: "ExampleWithSingleOneOfWithoutTypeObject"
      anyOf:
        - $ref: "#/components/schemas/Component2"
      discriminator:
        propertyName: objectType

    UsesComponents:
      type: object
      properties:
        component_with_single_oneof_with_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithTypeObject"
        component_with_single_oneof_without_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithoutTypeObject"

    ComponentCommon:
      description: "ComponentCommon"
      type: object
      required:
        - objectType
      properties:
        objectType:
          type: string
        common:
          type: string

    Component1:
      description: "Component1"
      type: object
      allOf:
        - $ref: "#/components/schemas/ComponentCommon"
        - type: object
          description: "Component1Inner"
          properties:
            one:
              type: string
      properties:
        anotherOne:
          type: string

    Component2:
      description: "Component2"
      type: object
      allOf:
        - $ref: "#/components/schemas/ComponentCommon"
        - type: object
          description: "Component2Inner"
          properties:
            two:
              type: string
      properties:
        anotherTwo:
          type: string
""");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // Verify that all three classes referenced by the discriminator inherit from baseDirectoryObject
        var withObjectClass = codeModel.FindChildByName<CodeClass>("ExampleWithSingleOneOfWithTypeObject");
        Assert.NotNull(withObjectClass);
        // ExampleWithSingleOneOfWithTypeObject inherits from ComponentCommon
        Assert.Equal("ComponentCommon", withObjectClass.BaseClass?.Name);
        var withObjectClassOneProperty = withObjectClass.FindChildByName<CodeProperty>("one", false);
        Assert.NotNull(withObjectClassOneProperty);
        var withObjectClassAnotherOneProperty = withObjectClass.FindChildByName<CodeProperty>("anotherOne", false);
        Assert.NotNull(withObjectClassAnotherOneProperty);

        var withoutObjectClass = codeModel.FindChildByName<CodeClass>("Component2");
        Assert.NotNull(withoutObjectClass);
        // Component2 inherits from ComponentCommon
        Assert.Equal("ComponentCommon", withoutObjectClass.BaseClass?.Name);
        var withoutObjectClassTwoProperty = withoutObjectClass.FindChildByName<CodeProperty>("two", false);
        Assert.NotNull(withoutObjectClassTwoProperty);
        var withoutObjectClassClassAnotherTwoProperty = withoutObjectClass.FindChildByName<CodeProperty>("anotherTwo", false);
        Assert.NotNull(withoutObjectClassClassAnotherTwoProperty);
    }

    [Fact]
    public async Task InclusiveUnionIntersectionEntriesMergingAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(
    """
openapi: 3.0.0
info:
  title: "Generator not generating oneOf if the containing schema has type: object"
  version: "1.0.0"
servers:
  - url: https://mytodos.doesnotexist/
paths:
  /uses-components:
    post:
      description: Return something
      responses:
        "200":
          description: OK
          content:
            application/json:
              schema:
                $ref: "#/components/schemas/UsesComponents"
      requestBody:
        content:
          application/json:
            schema:
              $ref: "#/components/schemas/UsesComponents"
components:
  schemas:
    ExampleWithSingleOneOfWithTypeObject:
      description: "ExampleWithSingleOneOfWithTypeObject"
      type: object
      anyOf:
        - $ref: "#/components/schemas/Component1"
      discriminator:
        propertyName: objectType

    ExampleWithSingleOneOfWithoutTypeObject:
      description: "ExampleWithSingleOneOfWithoutTypeObject"
      anyOf:
        - $ref: "#/components/schemas/Component2"
      discriminator:
        propertyName: objectType

    UsesComponents:
      type: object
      properties:
        component_with_single_oneof_with_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithTypeObject"
        component_with_single_oneof_without_type_object:
          $ref: "#/components/schemas/ExampleWithSingleOneOfWithoutTypeObject"

    ComponentCommon:
      description: "ComponentCommon"
      type: object
      required:
        - objectType
      properties:
        objectType:
          type: string
        common:
          type: string

    ComponentCommon2:
      description: "ComponentCommon2"
      type: object
      properties:
        common2:
          type: string

    Component1:
      description: "Component1"
      type: object
      allOf:
        - $ref: "#/components/schemas/ComponentCommon"
        - $ref: "#/components/schemas/ComponentCommon2"
        - type: object
          description: "Component1Self"
          properties:
            one:
              type: string
      properties:
        anotherOne:
          type: string

    Component2:
      description: "Component2"
      type: object
      required:
        - objectType
      allOf:
        - $ref: "#/components/schemas/ComponentCommon"
        - $ref: "#/components/schemas/ComponentCommon2"
        - type: object
          description: "Component2Self"
          properties:
            two:
              type: string
      properties:
        anotherTwo:
          type: string
""");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // Verify both scenarios have all the properties available from all schemas
        var withObjectClass = codeModel.FindChildByName<CodeClass>("ExampleWithSingleOneOfWithTypeObject");
        Assert.NotNull(withObjectClass);
        var withObjectClassOneProperty = withObjectClass.FindChildByName<CodeProperty>("one", false);
        Assert.NotNull(withObjectClassOneProperty);
        var withObjectClassCommonProperty = withObjectClass.FindChildByName<CodeProperty>("common", false);
        Assert.NotNull(withObjectClassCommonProperty);
        var withObjectClassCommon2Property = withObjectClass.FindChildByName<CodeProperty>("common2", false);
        Assert.NotNull(withObjectClassCommon2Property);
        var withObjectClassObjectTypeProperty = withObjectClass.FindChildByName<CodeProperty>("objectType", false);
        Assert.NotNull(withObjectClassObjectTypeProperty);
        var withObjectClassAnotherOneProperty = withObjectClass.FindChildByName<CodeProperty>("anotherOne", false);
        Assert.NotNull(withObjectClassAnotherOneProperty);

        var withoutObjectClass = codeModel.FindChildByName<CodeClass>("Component2");
        Assert.NotNull(withoutObjectClass);
        var withoutObjectClassTwoProperty = withoutObjectClass.FindChildByName<CodeProperty>("two", false);
        Assert.NotNull(withoutObjectClassTwoProperty);
        var withoutObjectClassCommonProperty = withoutObjectClass.FindChildByName<CodeProperty>("common", false);
        Assert.NotNull(withoutObjectClassCommonProperty);
        var withoutObjectClassCommon2Property = withoutObjectClass.FindChildByName<CodeProperty>("common2", false);
        Assert.NotNull(withoutObjectClassCommon2Property);
        var withoutObjectClassObjectTypeProperty = withoutObjectClass.FindChildByName<CodeProperty>("objectType", false);
        Assert.NotNull(withoutObjectClassObjectTypeProperty);
        var withoutObjectClassClassAnotherTwoProperty = withoutObjectClass.FindChildByName<CodeProperty>("anotherTwo", false);
        Assert.NotNull(withoutObjectClassClassAnotherTwoProperty);
    }

    [Fact]
    public async Task NestedIntersectionTypeAllOfAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(
    """
openapi: 3.0.3
info:
  title: Model Registry REST API
  version: v1alpha2
  description: REST API for Model Registry to create and manage ML model metadata
  license:
    name: Apache 2.0
    url: 'https://www.apache.org/licenses/LICENSE-2.0'
servers:
  - url: 'https://localhost:8080'
  - url: 'http://localhost:8080'
paths:
  /api/model_registry/v1alpha2/registered_models:
    summary: Path used to manage the list of registered models.
    description: >-
      The REST endpoint/path used to list and create zero or more `RegisteredModel` entities.  This path contains a `GET` and `POST` operation to perform the list and create tasks, respectively.
    get:
      responses:
        '200':
          $ref: '#/components/responses/RegisteredModelListResponse'
      summary: List All RegisteredModels
      description: Gets a list of all `RegisteredModel` entities.
components:
  schemas:
    BaseResource:
      type: object
      properties:
        id:
          format: int64
          description: Output only. The unique server generated id of the resource.
          type: number
          readOnly: true
      allOf:
        - $ref: '#/components/schemas/BaseResourceCreate'
    BaseResourceCreate:
      type: object
      properties:
        name:
          description: |-
            The client provided name of the artifact. This field is optional. If set,
            it must be unique among all the artifacts of the same artifact type within
            a database instance and cannot be changed once set.
          type: string
    BaseResourceList:
      required:
        - size
      type: object
      properties:
        size:
          format: int32
          description: Number of items in result list.
          type: integer
    RegisteredModel:
      description: A registered model in model registry. A registered model has ModelVersion children.
      allOf:
        - $ref: '#/components/schemas/BaseResource'
        - $ref: '#/components/schemas/RegisteredModelCreate'
    RegisteredModelCreate:
      description: A registered model in model registry. A registered model has ModelVersion children.
      allOf:
        - $ref: '#/components/schemas/BaseResourceCreate'
    RegisteredModelList:
      description: List of RegisteredModels.
      type: object
      allOf:
        - $ref: '#/components/schemas/BaseResourceList'
        - type: object
          properties:
            items:
              description: ''
              type: array
              items:
                $ref: '#/components/schemas/RegisteredModel'
              readOnly: false
  responses:
    RegisteredModelListResponse:
      content:
        application/json:
          schema:
            $ref: '#/components/schemas/RegisteredModelList'
      description: A response containing a list of `RegisteredModel` entities.
""");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var registeredModelClass = codeModel.FindChildByName<CodeClass>("RegisteredModel");
        Assert.NotNull(registeredModelClass);
        Assert.Null(registeredModelClass.StartBlock.Inherits);
        Assert.Single(registeredModelClass.Properties, static x => x.Kind is CodePropertyKind.AdditionalData);
        Assert.Single(registeredModelClass.Properties, static x => x.Name.Equals("name", StringComparison.OrdinalIgnoreCase));
        Assert.Single(registeredModelClass.Properties, static x => x.Name.Equals("id", StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public async Task InheritanceWithAllOfWith3Parts3SchemaParentClassAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /directoryObject:
    get:
      responses: 
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.directoryObject'
  /group:
    get:
      responses: 
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.group'
components:
  schemas:
    microsoft.graph.directoryObject:
      required: ['@odata.type']
      properties:
        '@odata.type':
          type: 'string'
          default: '#microsoft.graph.directoryObject'
      allOf:
        - '$ref': '#/components/schemas/microsoft.graph.directoryObjectFacet1'
        - '$ref': '#/components/schemas/microsoft.graph.directoryObjectFacet2'
      discriminator:
        propertyName: '@odata.type'
        mapping:
          '#microsoft.graph.group': '#/components/schemas/microsoft.graph.group'
    microsoft.graph.directoryObjectFacet1:
      properties:
        facetprop1:
          type: 'string'
    microsoft.graph.directoryObjectFacet2:
      properties:
        facetprop2:
          type: 'string'
    microsoft.graph.group:
      allOf:
        - '$ref': '#/components/schemas/microsoft.graph.directoryObject'
      properties:
        groupprop1:
          type: 'string'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var directoryObjectClass = codeModel.FindChildByName<CodeClass>("DirectoryObject");
        Assert.NotNull(directoryObjectClass);
        Assert.Null(directoryObjectClass.StartBlock.Inherits);
        Assert.Single(directoryObjectClass.Properties, static x => x.Kind is CodePropertyKind.AdditionalData);
        Assert.Single(directoryObjectClass.Properties, static x => x.Name.Equals("oDataType", StringComparison.OrdinalIgnoreCase));
        Assert.Single(directoryObjectClass.Properties, static x => x.Name.Equals("facetprop1", StringComparison.OrdinalIgnoreCase));
        Assert.Single(directoryObjectClass.Properties, static x => x.Name.Equals("facetprop2", StringComparison.OrdinalIgnoreCase));
        var groupClass = codeModel.FindChildByName<CodeClass>("Group");
        Assert.NotNull(groupClass);
        Assert.Single(groupClass.Properties);
        Assert.NotNull(groupClass.StartBlock.Inherits);
        Assert.DoesNotContain(groupClass.Properties, static x => x.Kind is CodePropertyKind.AdditionalData);
        Assert.DoesNotContain(groupClass.Properties, static x => x.Name.Equals("oDataType", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(groupClass.Properties, static x => x.Name.Equals("facetprop1", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(groupClass.Properties, static x => x.Name.Equals("facetprop2", StringComparison.OrdinalIgnoreCase));
        Assert.Single(groupClass.Properties, static x => x.Name.Equals("groupprop1", StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public async Task InheritanceWithAllOfWith2Parts1Schema1InlineNoDiscriminatorAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /group:
    get:
      responses: 
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.group'
components:
  schemas:
    microsoft.graph.directoryObject:
      title: 'directoryObject'
      required: ['@odata.type']
      type: 'object'
      properties:
        '@odata.type':
          type: 'string'
          default: '#microsoft.graph.directoryObject'
    microsoft.graph.group:
      type: 'object'
      allOf:
        - '$ref': '#/components/schemas/microsoft.graph.directoryObject'
        - title: 'group part 1'
          type: 'object'
          properties:
            groupprop1:
              type: 'string'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var resultClass = codeModel.FindChildByName<CodeClass>("Group");
        Assert.NotNull(resultClass);
        Assert.Equal("directoryObject", resultClass.StartBlock.Inherits?.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Single(resultClass.Properties);
        Assert.Single(resultClass.Properties, static x => x.Name.Equals("groupprop1", StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public async Task InheritanceWithAllOfWith1Part1SchemaAndPropertiesNoDiscriminatorAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /group:
    get:
      responses: 
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.group'
components:
  schemas:
    microsoft.graph.directoryObject:
      title: 'directoryObject'
      required: ['@odata.type']
      type: 'object'
      properties:
        '@odata.type':
          type: 'string'
          default: '#microsoft.graph.directoryObject'
    microsoft.graph.group:
      allOf:
        - '$ref': '#/components/schemas/microsoft.graph.directoryObject'
      type: 'object'
      properties:
        groupprop1:
          type: 'string'");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var resultClass = codeModel.FindChildByName<CodeClass>("Group");
        Assert.NotNull(resultClass);
        Assert.Equal("directoryObject", resultClass.StartBlock.Inherits?.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Single(resultClass.Properties);
        Assert.Single(resultClass.Properties, static x => x.Name.Equals("groupprop1", StringComparison.OrdinalIgnoreCase));
    }
    [InlineData(true)]
    [InlineData(false)]
    [Theory]
    public async Task InheritanceWithAllOfWith3Parts1Schema2InlineAsync(bool reverseOrder)
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /directoryObject:
    get:
      responses: 
        '200':
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/microsoft.graph.directoryObject'
components:
  schemas:
    microsoft.graph.directoryObject:
      required: ['@odata.type']
      properties:
        '@odata.type':
          type: 'string'
          default: '#microsoft.graph.directoryObject'
      discriminator:
        propertyName: '@odata.type'
        mapping:
          '#microsoft.graph.group': '#/components/schemas/microsoft.graph.group'
    microsoft.graph.group:
      allOf:"
       + (reverseOrder ? "" : @"
        - '$ref': '#/components/schemas/microsoft.graph.directoryObject'") + @"
        - properties:
            groupprop1:
              type: 'string'
        - properties:
            groupprop2:
              type: 'string'" + (!reverseOrder ? "" : @"
        - '$ref': '#/components/schemas/microsoft.graph.directoryObject'"));
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var resultClass = codeModel.FindChildByName<CodeClass>("Group");
        Assert.NotNull(resultClass);
        Assert.Equal("directoryObject", resultClass.StartBlock.Inherits?.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2, resultClass.Properties.Count());
        Assert.DoesNotContain(resultClass.Properties, static x => x.Name.Equals("oDataType", StringComparison.OrdinalIgnoreCase));
        Assert.Single(resultClass.Properties, static x => x.Name.Equals("groupprop1", StringComparison.OrdinalIgnoreCase));
        Assert.Single(resultClass.Properties, static x => x.Name.Equals("groupprop2", StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public async Task InheritanceWithoutObjectTypeHasAllPropertiesAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.3
servers:
  - url: 'https://example.com'
info:
  title: example
  version: 0.0.1
paths:
  /path:
    post:
      requestBody:
        content:
          application/json:
            schema:
              $ref: '#/components/schemas/outerPayload'
      responses:
        '201':
          description: Created
          content:
            application/json:
              schema:
                type: string

components:
  schemas:
    outerPayload:
      allOf:
        - $ref: '#/components/schemas/innerPayload'
        - properties:
            someField:
              type: string
    innerPayload:
      properties:
        anotherField:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        var outerPayloadClass = codeModel.FindChildByName<CodeClass>("outerPayload");
        Assert.NotNull(outerPayloadClass);
        Assert.Equal("innerPayload", outerPayloadClass.StartBlock.Inherits?.Name, StringComparer.OrdinalIgnoreCase);
        Assert.Single(outerPayloadClass.Properties);
        Assert.Single(outerPayloadClass.Properties, static x => x.Name.Equals("someField", StringComparison.OrdinalIgnoreCase));
    }
    [Fact]
    public async Task EnumsWithNullableDoesNotResultInInlineTypeAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  '/communications/calls/{call-id}/reject':
    post:
      requestBody:
        description: Action parameters
        content:
          application/json:
            schema:
              type: object
              properties:
                reason:
                  anyOf:
                    - $ref: '#/components/schemas/microsoft.graph.rejectReason'
                    - type: object
                      nullable: true
                callbackUri:
                  type: string
                  nullable: true
        required: true
      responses:
        '204':
          description: Success,
components:
  schemas:
    microsoft.graph.rejectReason:
      title: rejectReason
      enum:
        - none
        - busy
        - forbidden
        - unknownFutureValue
      type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.communications.calls.item.reject");
        Assert.NotNull(requestBuilderNS);
        var requestBuilderClass = requestBuilderNS.FindChildByName<CodeClass>("RejectRequestBuilder", false);
        Assert.NotNull(requestBuilderClass);
        var reasonCandidate = requestBuilderNS.FindChildByName<CodeEnum>("RejectPostRequestBody_reason", false);
        Assert.Null(reasonCandidate);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.Models");
        Assert.NotNull(modelsNS);
        var graphModelsNS = modelsNS.FindNamespaceByName("ApiSdk.Models.Microsoft.Graph");
        Assert.NotNull(graphModelsNS);
        var rejectReasonEnum = graphModelsNS.FindChildByName<CodeEnum>("RejectReason", false);
        Assert.NotNull(rejectReasonEnum);
    }

    [Fact]
    public async Task EnumsWithNullableDoesNotResultInInlineTypeInReveredOrderAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: OData Service for namespace microsoft.graph
  description: This OData service is located at https://graph.microsoft.com/v1.0
  version: 1.0.1
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  '/communications/calls/{call-id}/reject':
    post:
      requestBody:
        description: Action parameters
        content:
          application/json:
            schema:
              type: object
              properties:
                reason:
                  anyOf:
                    - type: object
                      nullable: true
                    - $ref: '#/components/schemas/microsoft.graph.rejectReason'
                callbackUri:
                  type: string
                  nullable: true
        required: true
      responses:
        '204':
          description: Success,
components:
  schemas:
    microsoft.graph.rejectReason:
      title: rejectReason
      enum:
        - none
        - busy
        - forbidden
        - unknownFutureValue
      type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var requestBuilderNS = codeModel.FindNamespaceByName("ApiSdk.communications.calls.item.reject");
        Assert.NotNull(requestBuilderNS);
        var requestBuilderClass = requestBuilderNS.FindChildByName<CodeClass>("RejectRequestBuilder", false);
        Assert.NotNull(requestBuilderClass);
        var reasonCandidate = requestBuilderNS.FindChildByName<CodeEnum>("RejectPostRequestBody_reason", false);
        Assert.Null(reasonCandidate);
        var modelsNS = codeModel.FindNamespaceByName("ApiSdk.Models");
        Assert.NotNull(modelsNS);
        var graphModelsNS = modelsNS.FindNamespaceByName("ApiSdk.Models.Microsoft.Graph");
        Assert.NotNull(graphModelsNS);
        var rejectReasonEnum = graphModelsNS.FindChildByName<CodeEnum>("RejectReason", false);
        Assert.NotNull(rejectReasonEnum);
    }

    [Fact]
    public async Task AnyTypeResponseAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: The Jira Cloud platform REST API
externalDocs:
  description: Find out more about Atlassian products and services.
  url: http://www.atlassian.com
paths:
  /issueLink:
    post:
      tags:
        - Issue links
      summary: Create issue link
      operationId: linkIssues
      parameters: []
      requestBody:
        description: The issue link request.
        content:
          application/json:
            schema:
              $ref: '#/components/schemas/LinkIssueRequestJsonBean'
        required: true
      responses:
        '201':
          description: Returned if the request is successful.
          content:
            application/json:
              schema: {}
        '400':
          description: no desc.
        '401':
          description: no desc.
        '404':
          description: no desc.
      deprecated: false
components:
  schemas:
    Comment:
      type: object
      properties:
        body:
          description: >-
            The comment text in [Atlassian Document
            Format](https://developer.atlassian.com/cloud/jira/platform/apis/document/structure/).
        created:
          type: string
          format: date-time
          readOnly: true
        id:
          type: string
          readOnly: true
        jsdAuthorCanSeeRequest:
          type: boolean
          readOnly: true
        jsdPublic:
          type: boolean
          readOnly: true
        renderedBody:
          type: string
          readOnly: true
        self:
          type: string
          description: The URL of the comment.
          readOnly: true
        updated:
          type: string
          description: The date and time at which the comment was updated last.
          format: date-time
          readOnly: true
      additionalProperties: true
      description: A comment.
    IssueLinkType:
      type: object
      properties:
        id:
          type: string
        inward:
          type: string
        name:
          type: string
        outward:
          type: string
        self:
          type: string
          format: uri
          readOnly: true
      additionalProperties: false
    LinkIssueRequestJsonBean:
      required:
        - inwardIssue
        - outwardIssue
        - type
      type: object
      properties:
        comment:
          $ref: '#/components/schemas/Comment'
        inwardIssue:
          $ref: '#/components/schemas/LinkedIssue'
        outwardIssue:
          $ref: '#/components/schemas/LinkedIssue'
        type:
          $ref: '#/components/schemas/IssueLinkType'
      additionalProperties: false
    LinkedIssue:
      type: object
      properties:
        fields:
          description: The fields associated with the issue.
          readOnly: true
        id:
          type: string
          description: The ID of an issue. Required if `key` isn't provided.
        key:
          type: string
          description: The key of an issue. Required if `id` isn't provided.
        self:
          type: string
          description: The URL of the issue.
          format: uri
          readOnly: true
      additionalProperties: false
      description: The ID or key of a linked issue.");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "Graph", OpenAPIFilePath = tempFilePath, IncludeAdditionalData = false }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var rbClass = codeModel.FindChildByName<CodeClass>("issueLinkRequestBuilder");
        Assert.NotNull(rbClass);
        var postMethod = rbClass.FindChildByName<CodeMethod>("Post", false);
        Assert.NotNull(postMethod);
        var linkIssueRequestJsonBeanClass = codeModel.FindChildByName<CodeClass>("LinkIssueRequestJsonBean");
        Assert.NotNull(linkIssueRequestJsonBeanClass);
    }

    [Fact]
    public async Task EnumArrayQueryParameterAsync()
    {
        const string schemaDocument = """
                     openapi: 3.0.2
                     info:
                       title: Enum
                       version: 1.0.0
                     paths:
                       /EnumQuery:
                         get:
                           parameters:
                             - name: enumValues
                               in: query
                               schema:
                                 type: array
                                 items:
                                   $ref: '#/components/schemas/EnumValue'
                             - name: enumValues2
                               in: query
                               schema:
                                 $ref: '#/components/schemas/EnumValue'
                           responses:
                             '200':
                               description: response
                               content:
                                 application/json:
                                   schema:
                                     $ref: '#/components/schemas/EnumObject'
                     components:
                       schemas:
                         EnumValue:
                           type: string
                           enum:
                             - Value1
                             - Value2
                             - Value3
                         EnumObject:
                           type: object
                           properties:
                             enumArray:
                               type: array
                               items:
                                 $ref: '#/components/schemas/EnumValue'
                     """;

        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(schemaDocument);

        var builder = new KiotaBuilder(
            NullLogger<KiotaBuilder>.Instance,
            new GenerationConfiguration
            {
                ClientClassName = "EnumTest",
                OpenAPIFilePath = tempFilePath,
                IncludeAdditionalData = false
            },
            _httpClient);

        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var enumRequestBuilder = codeModel.FindChildByName<CodeClass>("EnumQueryRequestBuilder");
        Assert.NotNull(enumRequestBuilder);
        var queryParameters = enumRequestBuilder.FindChildByName<CodeClass>("EnumQueryRequestBuilderGetQueryParameters");
        Assert.NotNull(queryParameters);

        Assert.Contains(queryParameters.Properties, p =>
            p.Type is
            {
                IsCollection: true,
                IsArray: true,
                CollectionKind: CodeTypeBase.CodeTypeCollectionKind.Array,
                Name: "EnumValue"
            });
    }
    [Fact]
    public void SupportsIncludeFilterAndExcludeWithOperation()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["directory/administrativeUnits"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        },
                        [NetHttpMethod.Post] = new OpenApiOperation
                        {
                            RequestBody = new OpenApiRequestBody
                            {
                                Content = new Dictionary<string, IOpenApiMediaType>()
                                {
                                    ["application/json"] = new OpenApiMediaType
                                    {
                                        Schema = new OpenApiSchemaReference("myobject")
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["201"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                },
                ["directory/administrativeUnits/{id}"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        },
                        [NetHttpMethod.Patch] = new OpenApiOperation
                        {
                            RequestBody = new OpenApiRequestBody
                            {
                                Content = new Dictionary<string, IOpenApiMediaType>()
                                {
                                    ["application/json"] = new OpenApiMediaType
                                    {
                                        Schema = new OpenApiSchemaReference("myobject")
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["204"] = new OpenApiResponse()
                            }
                        },
                        [NetHttpMethod.Delete] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["204"] = new OpenApiResponse()
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration
        {
            ClientClassName = "TestClient",
            ClientNamespaceName = "TestSdk",
            ApiRootUrl = "https://localhost",
            IncludePatterns = new() {
                "directory/administrativeUnits",
                "directory/administrativeUnits/**"
            },
            ExcludePatterns = new()
            {
                "directory/administrativeUnits/**#DELETE"
            }
        }, _httpClient);
        builder.FilterPathsByPatterns(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.Null(codeModel.FindNamespaceByName("TestSdk.groups"));
        var administrativeUnitsNS = codeModel.FindNamespaceByName("TestSdk.directory.administrativeUnits");
        Assert.NotNull(administrativeUnitsNS);
        var administrativeUnitsRS = administrativeUnitsNS.FindChildByName<CodeClass>("AdministrativeUnitsRequestBuilder");
        Assert.NotNull(administrativeUnitsRS);
        Assert.Single(administrativeUnitsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Post);
        Assert.Single(administrativeUnitsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.DoesNotContain(administrativeUnitsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Put);
        var administrativeUnitsItemsNS = codeModel.FindNamespaceByName("TestSdk.directory.administrativeUnits.item");
        Assert.NotNull(administrativeUnitsItemsNS);
        var administrativeUnitItemsRS = administrativeUnitsItemsNS.FindChildByName<CodeClass>("AdministrativeUnitsItemRequestBuilder");
        Assert.NotNull(administrativeUnitItemsRS);
        Assert.Single(administrativeUnitItemsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.Single(administrativeUnitItemsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Patch);
        Assert.DoesNotContain(administrativeUnitItemsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Delete);
    }
    [Fact]
    public void SupportsIncludeFilterAndExcludeWithOperationForSpecificPath()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["directory/administrativeUnits"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        },
                        [NetHttpMethod.Post] = new OpenApiOperation
                        {
                            RequestBody = new OpenApiRequestBody
                            {
                                Content = new Dictionary<string, IOpenApiMediaType>()
                                {
                                    ["application/json"] = new OpenApiMediaType
                                    {
                                        Schema = new OpenApiSchemaReference("myobject")
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["201"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                },
                ["directory/administrativeUnits/{id}"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        },
                        [NetHttpMethod.Patch] = new OpenApiOperation
                        {
                            RequestBody = new OpenApiRequestBody
                            {
                                Content = new Dictionary<string, IOpenApiMediaType>()
                                {
                                    ["application/json"] = new OpenApiMediaType
                                    {
                                        Schema = new OpenApiSchemaReference("myobject")
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["204"] = new OpenApiResponse()
                            }
                        },
                        [NetHttpMethod.Delete] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["204"] = new OpenApiResponse()
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration
        {
            ClientClassName = "TestClient",
            ClientNamespaceName = "TestSdk",
            ApiRootUrl = "https://localhost",
            IncludePatterns = new() {
                "directory/administrativeUnits",
                "directory/administrativeUnits/**"
            },
            ExcludePatterns = new()
            {
                "directory/administrativeUnits/{id}#DELETE"
            }
        }, _httpClient);
        builder.FilterPathsByPatterns(document);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.Null(codeModel.FindNamespaceByName("TestSdk.groups"));
        var administrativeUnitsNS = codeModel.FindNamespaceByName("TestSdk.directory.administrativeUnits");
        Assert.NotNull(administrativeUnitsNS);
        var administrativeUnitsRS = administrativeUnitsNS.FindChildByName<CodeClass>("AdministrativeUnitsRequestBuilder");
        Assert.NotNull(administrativeUnitsRS);
        Assert.Single(administrativeUnitsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Post);
        Assert.Single(administrativeUnitsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.DoesNotContain(administrativeUnitsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Put);
        var administrativeUnitsItemsNS = codeModel.FindNamespaceByName("TestSdk.directory.administrativeUnits.item");
        Assert.NotNull(administrativeUnitsItemsNS);
        var administrativeUnitItemsRS = administrativeUnitsItemsNS.FindChildByName<CodeClass>("AdministrativeUnitsItemRequestBuilder");
        Assert.NotNull(administrativeUnitItemsRS);
        Assert.Single(administrativeUnitItemsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.Single(administrativeUnitItemsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Patch);
        Assert.DoesNotContain(administrativeUnitItemsRS.Methods, static x => x.IsOfKind(CodeMethodKind.RequestExecutor) && x.HttpMethod == Builder.CodeDOM.HttpMethod.Delete);
    }
    [Fact]
    public void CleansUpOperationIdAddsMissingOperationId()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["directory/administrativeUnits"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        },
                        [NetHttpMethod.Post] = new OpenApiOperation
                        {
                            RequestBody = new OpenApiRequestBody
                            {
                                Content = new Dictionary<string, IOpenApiMediaType>()
                                {
                                    ["application/json"] = new OpenApiMediaType
                                    {
                                        Schema = new OpenApiSchemaReference("myobject")
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["201"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            }
                        }
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        KiotaBuilder.CleanupOperationIdForPlugins(document);
        var operations = document.Paths.SelectMany(path => path.Value.Operations).ToList();
        foreach (var path in operations)
        {
            Assert.False(string.IsNullOrEmpty(path.Value.OperationId)); //Assert that the operationId is not empty
            Assert.EndsWith(path.Key.ToString().ToLowerInvariant(), path.Value.OperationId);// assert that the operationId ends with the operation type
            Assert.Matches(OperationIdValidationRegex(), path.Value.OperationId); // assert that the operationId is clean an matches the regex
        }
        Assert.Equal("directory_administrativeunits_get", operations[0].Value.OperationId);
        Assert.Equal("directory_administrativeunits_post", operations[1].Value.OperationId);
    }

    [Theory]
    [InlineData("repos/{id}/", "repos/{*}/")] // normalish case
    [InlineData("repos/{id}", "repos/{*}")]// no trailing slash
    [InlineData("/repos/{id}", "/repos/{*}")]// no trailing slash(slash at beginning).
    [InlineData("repos/{id}/dependencies/{dep-id}", "repos/{*}/dependencies/{*}")]// multiple indexers
    [InlineData("/repos/{id}/dependencies/{dep-id}/", "/repos/{*}/dependencies/{*}/")]// multiple indexers(slash at beginning and end).
    [InlineData("/repos/{id}/dependencies/{dep-id}", "/repos/{*}/dependencies/{*}")]// multiple indexers(slash at beginning).
    [InlineData("repos/{id}/{dep-id}", "repos/{*}/{*}")]// indexers following each other.
    [InlineData("/repos/{id}/{dep-id}", "/repos/{*}/{*}")]// indexers following each other(slash at beginning).
    [InlineData("repos/msft", "repos/msft")]// no indexers
    [InlineData("/repos", "/repos")]// no indexers(slash at beginning).
    [InlineData("repos", "repos")]// no indexers
    public void ReplacesAllIndexesWithWildcard(string inputPath, string expectedGlob)
    {
        var resultGlob = KiotaBuilder.ReplaceAllIndexesWithWildcard(inputPath);
        Assert.Equal(expectedGlob, resultGlob);
    }

    [Fact]
    public void CleansUpOperationIdChangesOperationId()
    {
        var myObjectSchema = new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Properties = new Dictionary<string, IOpenApiSchema> {
                {
                    "name", new OpenApiSchema {
                        Type = JsonSchemaType.String,
                    }
                }
            },
        };
        var document = new OpenApiDocument
        {
            Paths = new OpenApiPaths
            {
                ["directory/administrativeUnits"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            },
                            OperationId = "GetAdministrativeUnits" // Nothing wrong with this operationId
                        },
                        [NetHttpMethod.Post] = new OpenApiOperation
                        {
                            RequestBody = new OpenApiRequestBody
                            {
                                Content = new Dictionary<string, IOpenApiMediaType>()
                                {
                                    ["application/json"] = new OpenApiMediaType
                                    {
                                        Schema = new OpenApiSchemaReference("myobject")
                                    }
                                }
                            },
                            Responses = new OpenApiResponses
                            {
                                ["201"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            },
                            OperationId = "PostAdministrativeUnits.With201-response" // operationId should be cleaned up
                        }
                    }
                },
                ["directory/adminstativeUnits/{unit-id}"] = new OpenApiPathItem
                {
                    Operations = new()
                    {
                        [NetHttpMethod.Get] = new OpenApiOperation
                        {
                            Responses = new OpenApiResponses
                            {
                                ["200"] = new OpenApiResponse
                                {
                                    Content = new Dictionary<string, IOpenApiMediaType>()
                                    {
                                        ["application/json"] = new OpenApiMediaType
                                        {
                                            Schema = new OpenApiSchemaReference("myobject")
                                        }
                                    }
                                },
                            },
                            // OperationId is missing
                        },
                    }
                }
            },
        };
        document.AddComponent("myobject", myObjectSchema);
        document.SetReferenceHostDocument();
        KiotaBuilder.CleanupOperationIdForPlugins(document);
        var operations = document.Paths.SelectMany(path => path.Value.Operations).ToList();
        foreach (var path in operations)
        {
            Assert.False(string.IsNullOrEmpty(path.Value.OperationId)); //Assert that the operationId is not empty
            Assert.Matches(OperationIdValidationRegex(), path.Value.OperationId); // assert that the operationId is clean an matches the regex
        }
        Assert.Equal("GetAdministrativeUnits", operations[0].Value.OperationId);
        Assert.Equal("PostAdministrativeUnits_With201_response", operations[1].Value.OperationId);
        Assert.Equal("directory_adminstativeunits_item_get", operations[2].Value.OperationId);
    }
    [GeneratedRegex(@"^[a-zA-Z0-9_]*$", RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex OperationIdValidationRegex();

    [Fact]
    public async Task GeneratesBinaryReturnTypeWhenSuccessResponseIsBinaryAndErrorResponseIsPlainTextOrJsonAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Image API
  version: 1.0.0
servers:
  - url: https://example.org
paths:
  /image:
    get:
      responses:
        '200':
          description: Returns image binary data
          content:
            application/octet-stream:
                schema:
                    type: string
                    format: binary
        '500':
          description: Error response
          content:
            application/json:
              schema:
                type: object
                properties:
                  error:
                    type: string
                  code:
                    type: integer
            text/plain:
              schema:
                type: object
                properties:
                  error:
                    type: string
                  code:
                    type: integer");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var rbClass = codeModel.FindChildByName<CodeClass>("ImageRequestBuilder");
        Assert.NotNull(rbClass);
        var getMethod = rbClass.FindChildByName<CodeMethod>("Get", false);
        Assert.NotNull(getMethod);
        Assert.NotNull(getMethod.ReturnType);
        // The return type should be binary since the success response (200) is binary
        Assert.Equal("binary", getMethod.ReturnType.Name, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandlesBinaryContentWithoutSchemaWhenErrorResponseHasSchemaAsync()
    {
        var tempFilePath = Path.GetTempFileName();
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Image API with Error Schema
  version: 1.0.0
servers:
  - url: https://example.org
paths:
  /avatar:
    get:
      responses:
        '200':
          description: Returns user avatar image
          content:
            image/png: {}
            image/jpeg: {}
        '404':
          description: User not found
          content:
            application/json:
              schema:
                type: object
                properties:
                  error:
                    type: string
                  message:
                    type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration { ClientClassName = "TestClient", OpenAPIFilePath = tempFilePath }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);
        Assert.NotNull(codeModel);
        var rbClass = codeModel.FindChildByName<CodeClass>("AvatarRequestBuilder");
        Assert.NotNull(rbClass);
        var getMethod = rbClass.FindChildByName<CodeMethod>("Get", false);
        Assert.NotNull(getMethod);
        Assert.NotNull(getMethod.ReturnType);
        // Since 200 has no schema and only binary content types (image/png, image/jpeg),
        // and these are not in structuredMimeTypes, GetResponseSchema returns null,
        // which triggers GetExecutorMethodDefaultReturnType, which should return "binary"
        Assert.Equal("binary", getMethod.ReturnType.Name, StringComparer.OrdinalIgnoreCase);
    }
    [Fact]
    public async Task GeneratesNavigationPropertiesForSimplePathsSiblingToIndexNodes()
    {
        // Regression test: navigation properties for simple path segments (no path parameters)
        // that are siblings of index nodes ({id}) must be generated.
        // e.g. /admin/teams/telephoneNumberManagement must appear as a property on TeamsRequestBuilder
        // even though /admin/teams/{team-id} (index node) also exists at the same level.
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Test
  version: 1.0.0
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /admin/teams:
    description: Provides operations to manage the admin teams.
    get:
      operationId: admin.GetTeams
      responses:
        '200':
          description: OK
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/TeamsAdmin'
  /admin/teams/{team-id}:
    description: Provides operations to manage a specific team.
    get:
      operationId: admin.teams.GetTeam
      parameters:
        - name: team-id
          in: path
          required: true
          schema:
            type: string
      responses:
        '200':
          description: OK
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/TeamsAdmin'
  /admin/teams/telephoneNumberManagement:
    description: Provides operations to manage the telephoneNumberManagement property.
    get:
      operationId: admin.teams.GetTelephoneNumberManagement
      responses:
        '200':
          description: OK
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/TelephoneNumberManagementRoot'
    patch:
      operationId: admin.teams.UpdateTelephoneNumberManagement
      requestBody:
        required: true
        content:
          application/json:
            schema:
              $ref: '#/components/schemas/TelephoneNumberManagementRoot'
      responses:
        '200':
          description: OK
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/TelephoneNumberManagementRoot'
components:
  schemas:
    TeamsAdmin:
      type: object
      properties:
        id:
          type: string
    TelephoneNumberManagementRoot:
      allOf:
        - $ref: '#/components/schemas/Entity'
        - type: object
          properties:
            displayName:
              type: string
    Entity:
      type: object
      properties:
        id:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration
        {
            ClientClassName = "TestClient",
            OpenAPIFilePath = "https://localhost",
            ClientNamespaceName = "TestSdk"
        }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // The TeamsRequestBuilder should have a navigation property for TelephoneNumberManagement
        var teamsRbNs = codeModel.FindNamespaceByName("TestSdk.Admin.Teams");
        Assert.NotNull(teamsRbNs);
        var teamsRb = teamsRbNs.FindChildByName<CodeClass>("TeamsRequestBuilder", false);
        Assert.NotNull(teamsRb);

        // Must have the TelephoneNumberManagement property
        var telephoneNumberManagementProperty = teamsRb.Properties.FirstOrDefault(p =>
            p.IsOfKind(CodePropertyKind.RequestBuilder) &&
            p.Name.Equals("TelephoneNumberManagement", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(telephoneNumberManagementProperty);

        // The TelephoneNumberManagement request builder namespace must exist
        var telephoneNumberManagementNs = codeModel.FindNamespaceByName("TestSdk.Admin.Teams.TelephoneNumberManagement");
        Assert.NotNull(telephoneNumberManagementNs);
        var telephoneNumberManagementRb = telephoneNumberManagementNs.FindChildByName<CodeClass>("TelephoneNumberManagementRequestBuilder", false);
        Assert.NotNull(telephoneNumberManagementRb);
    }
    [Fact]
    public async Task GeneratesNavigationPropertiesForActionPathsSiblingToCollectionIndexNodes()
    {
        // Regression test: navigation properties for OData action paths (e.g. /messages/replyWithQuote)
        // that are siblings of index nodes must be generated on the collection request builder.
        await using var fs = await GetDocumentStreamAsync(@"openapi: 3.0.1
info:
  title: Test
  version: 1.0.0
servers:
  - url: https://graph.microsoft.com/v1.0
paths:
  /chats/{chat-id}/messages:
    description: Collection of messages.
    get:
      operationId: chats.messages.ListMessages
      parameters:
        - name: chat-id
          in: path
          required: true
          schema:
            type: string
      responses:
        '200':
          description: OK
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/ChatMessage'
  /chats/{chat-id}/messages/{chatMessage-id}:
    description: A specific message.
    get:
      operationId: chats.messages.GetMessage
      parameters:
        - name: chat-id
          in: path
          required: true
          schema:
            type: string
        - name: chatMessage-id
          in: path
          required: true
          schema:
            type: string
      responses:
        '200':
          description: OK
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/ChatMessage'
  /chats/{chat-id}/messages/replyWithQuote:
    description: Provides operations to call the replyWithQuote method.
    post:
      operationId: chats.messages.replyWithQuote
      parameters:
        - name: chat-id
          in: path
          required: true
          schema:
            type: string
      requestBody:
        required: true
        content:
          application/json:
            schema:
              type: object
              properties:
                message:
                  type: string
      responses:
        '200':
          description: OK
          content:
            application/json:
              schema:
                $ref: '#/components/schemas/ChatMessage'
components:
  schemas:
    ChatMessage:
      type: object
      properties:
        id:
          type: string
        body:
          type: string");
        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(mockLogger.Object, new GenerationConfiguration
        {
            ClientClassName = "TestClient",
            OpenAPIFilePath = "https://localhost",
            ClientNamespaceName = "TestSdk"
        }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // The MessagesRequestBuilder should have a navigation property for ReplyWithQuote
        var messagesRbNs = codeModel.FindNamespaceByName("TestSdk.Chats.Item.Messages");
        Assert.NotNull(messagesRbNs);
        var messagesRb = messagesRbNs.FindChildByName<CodeClass>("MessagesRequestBuilder", false);
        Assert.NotNull(messagesRb);

        // Must have the ReplyWithQuote property
        var replyWithQuoteProperty = messagesRb.Properties.FirstOrDefault(p =>
            p.IsOfKind(CodePropertyKind.RequestBuilder) &&
            p.Name.Equals("ReplyWithQuote", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(replyWithQuoteProperty);

        // The ReplyWithQuote request builder namespace must exist
        var replyWithQuoteNs = codeModel.FindNamespaceByName("TestSdk.Chats.Item.Messages.ReplyWithQuote");
        Assert.NotNull(replyWithQuoteNs);
        var replyWithQuoteRb = replyWithQuoteNs.FindChildByName<CodeClass>("ReplyWithQuoteRequestBuilder", false);
        Assert.NotNull(replyWithQuoteRb);
    }

    /// <summary>
    /// Regression test for https://github.com/microsoft/kiota/issues/7292
    /// Required query parameters on one operation must not leak into the path-item URL template
    /// and must not be visible as required for sibling operations on the same path.
    /// Both the request-generator and request-executor methods must carry the per-operation URL template override.
    /// </summary>
    [Fact]
    public async Task PerOperationUrlTemplateOverrideSetOnBothGeneratorAndExecutorMethodsAsync()
    {
        await using var fs = await GetDocumentStreamAsync(
            """
            openapi: 3.0.1
            info:
              title: Test
              version: '1.0'
            servers:
              - url: https://graph.microsoft.com/v1.0
            paths:
              /resource:
                get:
                  description: Gets the resource
                  responses:
                    '200':
                      description: OK
                      content:
                        application/json:
                          schema:
                            type: string
                delete:
                  description: Deletes the resource (requires confirm)
                  parameters:
                    - name: confirm
                      in: query
                      required: true
                      schema:
                        type: boolean
                  responses:
                    '204':
                      description: No content
            """);

        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(
            mockLogger.Object,
            new GenerationConfiguration
            {
                ClientClassName = "Graph",
                OpenAPIFilePath = "https://localhost",
                ClientNamespaceName = "GraphSdk",
            },
            _httpClient);

        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        // Locate the ResourceRequestBuilder class
        var resourceNs = codeModel.FindNamespaceByName("GraphSdk.Resource");
        Assert.NotNull(resourceNs);
        var resourceRb = resourceNs.FindChildByName<CodeClass>("ResourceRequestBuilder", false);
        Assert.NotNull(resourceRb);

        // The path-item URL template excludes operation-specific required params (confirm)
        var urlTemplateProperty = resourceRb.Properties.FirstOrDefault(static p => p.Kind is CodePropertyKind.UrlTemplate);
        Assert.NotNull(urlTemplateProperty);
        Assert.Equal("\"{+baseurl}/resource\"", urlTemplateProperty.DefaultValue);

        // GET has no operation-specific required params → no override needed (uses class-level UrlTemplate)
        var getExecutor = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestExecutor && m.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.NotNull(getExecutor);
        Assert.False(getExecutor.HasUrlTemplateOverride);

        var getGenerator = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestGenerator && m.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.NotNull(getGenerator);
        Assert.False(getGenerator.HasUrlTemplateOverride);

        // DELETE executor must carry an override with the required confirm parameter
        var deleteExecutor = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestExecutor && m.HttpMethod == Builder.CodeDOM.HttpMethod.Delete);
        Assert.NotNull(deleteExecutor);
        Assert.True(deleteExecutor.HasUrlTemplateOverride);
        Assert.Equal("{+baseurl}/resource?confirm={confirm}", deleteExecutor.UrlTemplateOverride);

        // DELETE generator must also carry the override
        var deleteGenerator = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestGenerator && m.HttpMethod == Builder.CodeDOM.HttpMethod.Delete);
        Assert.NotNull(deleteGenerator);
        Assert.True(deleteGenerator.HasUrlTemplateOverride);
        Assert.Equal("{+baseurl}/resource?confirm={confirm}", deleteGenerator.UrlTemplateOverride);
    }

    [Fact]
    public async Task PerOperationUrlTemplateOverrideSetWhenAllTemplatesAreUniqueWithOptionalQueryParametersAsync()
    {
        await using var fs = await GetDocumentStreamAsync(
            """
            openapi: 3.0.1
            info:
              title: Test
              version: '1.0'
            servers:
              - url: https://graph.microsoft.com/v1.0
            paths:
              /resource:
                get:
                  description: Gets the resource
                  parameters:
                    - name: $select
                      in: query
                      schema:
                        type: string
                  responses:
                    '200':
                      description: OK
                      content:
                        application/json:
                          schema:
                            type: string
                post:
                  description: Creates the resource
                  responses:
                    '201':
                      description: Created
            """);

        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(
            mockLogger.Object,
            new GenerationConfiguration
            {
                ClientClassName = "Graph",
                OpenAPIFilePath = "https://localhost",
                ClientNamespaceName = "GraphSdk",
            },
            _httpClient);

        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        var resourceNs = codeModel.FindNamespaceByName("GraphSdk.Resource");
        Assert.NotNull(resourceNs);
        var resourceRb = resourceNs.FindChildByName<CodeClass>("ResourceRequestBuilder", false);
        Assert.NotNull(resourceRb);

        var urlTemplateProperty = resourceRb.Properties.FirstOrDefault(static p => p.Kind is CodePropertyKind.UrlTemplate);
        Assert.NotNull(urlTemplateProperty);
        // Class-level template includes the union of optional params ($select) — no required params to exclude
        Assert.Equal("\"{+baseurl}/resource{?%24select*}\"", urlTemplateProperty.DefaultValue);

        // No operation-specific required params → no overrides needed for any operation
        var getExecutor = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestExecutor && m.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.NotNull(getExecutor);
        Assert.False(getExecutor.HasUrlTemplateOverride);

        var getGenerator = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestGenerator && m.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.NotNull(getGenerator);
        Assert.False(getGenerator.HasUrlTemplateOverride);

        var postExecutor = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestExecutor && m.HttpMethod == Builder.CodeDOM.HttpMethod.Post);
        Assert.NotNull(postExecutor);
        Assert.False(postExecutor.HasUrlTemplateOverride);

        var postGenerator = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestGenerator && m.HttpMethod == Builder.CodeDOM.HttpMethod.Post);
        Assert.NotNull(postGenerator);
        Assert.False(postGenerator.HasUrlTemplateOverride);
    }

    [Fact]
    public async Task PerOperationUrlTemplateOverrideSetForOptionalQueryOutlierAgainstHighestCardinalityTemplateAsync()
    {
        await using var fs = await GetDocumentStreamAsync(
            """
            openapi: 3.0.1
            info:
              title: Test
              version: '1.0'
            servers:
              - url: https://graph.microsoft.com/v1.0
            paths:
              /resource:
                get:
                  description: Gets the resource
                  responses:
                    '200':
                      description: OK
                      content:
                        application/json:
                          schema:
                            type: string
                post:
                  description: Creates the resource
                  responses:
                    '201':
                      description: Created
                patch:
                  description: Updates the resource
                  parameters:
                    - name: $filter
                      in: query
                      schema:
                        type: string
                  responses:
                    '200':
                      description: OK
                      content:
                        application/json:
                          schema:
                            type: string
            """);

        var mockLogger = new Mock<ILogger<KiotaBuilder>>();
        var builder = new KiotaBuilder(
            mockLogger.Object,
            new GenerationConfiguration
            {
                ClientClassName = "Graph",
                OpenAPIFilePath = "https://localhost",
                ClientNamespaceName = "GraphSdk",
            },
            _httpClient);

        var document = await builder.CreateOpenApiDocumentAsync(fs, cancellationToken: TestContext.Current.CancellationToken);
        var node = builder.CreateUriSpace(document);
        var codeModel = builder.CreateSourceModel(node);

        var resourceNs = codeModel.FindNamespaceByName("GraphSdk.Resource");
        Assert.NotNull(resourceNs);
        var resourceRb = resourceNs.FindChildByName<CodeClass>("ResourceRequestBuilder", false);
        Assert.NotNull(resourceRb);

        var urlTemplateProperty = resourceRb.Properties.FirstOrDefault(static p => p.Kind is CodePropertyKind.UrlTemplate);
        Assert.NotNull(urlTemplateProperty);
        // Class-level template includes the union of optional params ($filter) — no required params to exclude
        Assert.Equal("\"{+baseurl}/resource{?%24filter*}\"", urlTemplateProperty.DefaultValue);

        // No operation-specific required params → no overrides needed for any operation
        var getExecutor = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestExecutor && m.HttpMethod == Builder.CodeDOM.HttpMethod.Get);
        Assert.NotNull(getExecutor);
        Assert.False(getExecutor.HasUrlTemplateOverride);

        var postExecutor = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestExecutor && m.HttpMethod == Builder.CodeDOM.HttpMethod.Post);
        Assert.NotNull(postExecutor);
        Assert.False(postExecutor.HasUrlTemplateOverride);

        var patchExecutor = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestExecutor && m.HttpMethod == Builder.CodeDOM.HttpMethod.Patch);
        Assert.NotNull(patchExecutor);
        Assert.False(patchExecutor.HasUrlTemplateOverride);

        var patchGenerator = resourceRb.Methods.FirstOrDefault(static m =>
            m.Kind is CodeMethodKind.RequestGenerator && m.HttpMethod == Builder.CodeDOM.HttpMethod.Patch);
        Assert.NotNull(patchGenerator);
        Assert.False(patchGenerator.HasUrlTemplateOverride);
    }

    public static TheoryData<bool, string, bool, bool, bool, bool> NullableEnumCollectionCases
    {
        get
        {
            var data = new TheoryData<bool, string, bool, bool, bool, bool>();
            foreach (var useJson in new[] { false, true })
                foreach (var unionKind in new[] { "anyOf", "oneOf" })
                    foreach (var nullFirst in new[] { false, true })
                        foreach (var includeNullable in new[] { false, true })
                            foreach (var inlineEnum in new[] { false, true })
                                foreach (var nullableCollection in new[] { false, true })
                                    if (!nullableCollection || (!useJson && unionKind == "anyOf" && !nullFirst))
                                        data.Add(useJson, unionKind, nullFirst, includeNullable, inlineEnum, nullableCollection);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(NullableEnumCollectionCases))]
    public async Task HandlesNullableEnumCollectionsWithNullOnlyEnumBranchAsync(bool useJson, string unionKind, bool nullFirst, bool includeNullable, bool inlineEnum, bool nullableCollection)
    {
        string description;
        if (useJson)
        {
            var enumBranch = inlineEnum
                ? """{"type":"string","enum":["approve","deny"]}"""
                : """{"$ref":"#/components/schemas/Decision"}""";
            var nullBranch = includeNullable
                ? """{"enum":[null],"nullable":true}"""
                : """{"enum":[null]}""";
            var branches = nullFirst ? $"{nullBranch},{enumBranch}" : $"{enumBranch},{nullBranch}";
            var collectionNullableJson = nullableCollection ? """
                ,"nullable":true
                """ : string.Empty;
            var decisionComponent = inlineEnum ? string.Empty : """
                ,"Decision":{"type":"string","enum":["approve","deny"]}
                """;
            description = $$"""
            {
              "openapi": "3.0.4",
              "info": { "title": "Nullable enum collection reproduction", "version": "1.0.0" },
              "servers": [{ "url": "https://example.invalid" }],
              "paths": {
                "/things": {
                  "get": {
                    "operationId": "listThings",
                    "responses": {
                      "200": {
                        "description": "A thing",
                        "content": {
                          "application/json": {
                            "schema": { "$ref": "#/components/schemas/Thing" }
                          }
                        }
                      }
                    }
                  }
                }
              },
              "components": {
                "schemas": {
                  "Thing": {
                    "type": "object",
                    "properties": {
                      "decisions": {
                        "type": "array"{{collectionNullableJson}},
                        "items": {
                          "{{unionKind}}": [{{branches}}]
                        }
                      }
                    }
                  }{{decisionComponent}}
                }
              }
            }
            """;
        }
        else
        {
            var enumBranch = inlineEnum
                ? "- type: string\n  enum: [approve, deny]"
                : "- $ref: '#/components/schemas/Decision'";
            var nullBranch = includeNullable
                ? "- enum: [null]\n  nullable: true"
                : "- enum: [null]";
            var branches = nullFirst
                ? $"{nullBranch}\n{enumBranch}"
                : $"{enumBranch}\n{nullBranch}";
            var collectionNullableYaml = nullableCollection ? "\n          nullable: true" : string.Empty;
            var decisionComponent = inlineEnum ? string.Empty : "\n    Decision:\n      type: string\n      enum: [approve, deny]";
            description = $$"""
            openapi: 3.0.4
            info:
              title: Nullable enum collection reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /things:
                get:
                  operationId: listThings
                  responses:
                    '200':
                      description: A thing
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                Thing:
                  type: object
                  properties:
                    decisions:
                      type: array{{collectionNullableYaml}}
                      items:
                        {{unionKind}}:
                          {{branches.Replace("\n", "\n              ")}}{{decisionComponent}}
            """;
        }

        await using var stream = await GetDocumentStreamAsync(description);
        var configuration = new GenerationConfiguration
        {
            Language = GenerationLanguage.CSharp,
            ClientClassName = "ReproClient",
            ClientNamespaceName = "EnumRepro",
            UsesBackingStore = true,
        };
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, configuration, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);

        var expectedEnumName = inlineEnum ? "Thing_decisions" : "Decision";
        var enumType = Assert.Single(modelsNS.Enums, x => x.Name.Equals(expectedEnumName, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(new[] { "approve", "deny" }, enumType.Options.Select(static x => x.SerializationName));

        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");
        var decisionsProp = Assert.Single(thingClass.Properties, static x => x.Name == "decisions");
        var decisionsType = Assert.IsType<CodeType>(decisionsProp.Type);
        Assert.Same(enumType, decisionsType.TypeDefinition);
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Complex, decisionsType.CollectionKind);
        Assert.True(decisionsType.IsNullable);

        await builder.ApplyLanguageRefinementAsync(configuration, codeModel, TestContext.Current.CancellationToken);
        var tempFile = Path.GetTempFileName();
        _tempFiles.Add(tempFile);
        var writer = Builder.Writers.LanguageWriter.GetLanguageWriter(GenerationLanguage.CSharp, Path.GetDirectoryName(tempFile)!, "EnumRepro");
        await Builder.CodeRenderers.CodeRenderer.GetCodeRender(configuration).RenderCodeNamespaceToSingleFileAsync(writer, thingClass, tempFile, TestContext.Current.CancellationToken);
        var renderedThing = await File.ReadAllTextAsync(tempFile, TestContext.Current.CancellationToken);

        Assert.Contains($"public List<global::EnumRepro.Models.{expectedEnumName}?>? Decisions", renderedThing);
        Assert.Contains($"public List<global::EnumRepro.Models.{expectedEnumName}?> Decisions", renderedThing);
        Assert.Contains($"n.GetCollectionOfEnumValues<global::EnumRepro.Models.{expectedEnumName}>()?.AsList()", renderedThing);
        Assert.Contains($"writer.WriteCollectionOfEnumValues<global::EnumRepro.Models.{expectedEnumName}>(\"decisions\", Decisions)", renderedThing);
        Assert.DoesNotContain("List<string>", renderedThing);
    }

    [Theory]
    [InlineData("oneOf", "- type: integer\n- enum: [null]\n  nullable: true")]
    [InlineData("anyOf", "- type: integer\n- enum: [null]\n  nullable: true")]
    [InlineData("oneOf", "- enum: [null, other]")]
    [InlineData("anyOf", "- enum: [null, other]")]
    [InlineData("oneOf", "- enum: ['null']")]
    public async Task DoesNotCollapseGenuineMixedUnionsWithNullOnlyEnumBranchAsync(string unionKind, string extraBranches)
    {
        var description = $$"""
            openapi: 3.0.4
            info:
              title: Mixed union reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /things:
                get:
                  operationId: listThings
                  responses:
                    '200':
                      description: A thing
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                Thing:
                  type: object
                  properties:
                    value:
                      {{unionKind}}:
                        - $ref: '#/components/schemas/Decision'
                        {{extraBranches.Replace("\n", "\n            ")}}
                    itemsValue:
                      type: array
                      items:
                        {{unionKind}}:
                          - $ref: '#/components/schemas/Decision'
                          {{extraBranches.Replace("\n", "\n              ")}}
                Decision:
                  type: string
                  enum: [approve, deny]
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);
        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");
        var valueProp = Assert.Single(thingClass.Properties, static x => x.Name == "value");
        var composedType = Assert.IsAssignableFrom<CodeComposedTypeBase>(valueProp.Type);
        Assert.Equal(2, composedType.Types.Count());
        Assert.Contains(composedType.Types, static x => x.Name == "Decision" && x.TypeDefinition is CodeEnum);
        Assert.Null(codeModel.FindChildByName<CodeClass>("Thing_valueMember1"));

        var itemsProp = Assert.Single(thingClass.Properties, static x => x.Name == "itemsValue");
        var itemsComposed = Assert.IsAssignableFrom<CodeComposedTypeBase>(itemsProp.Type);
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Complex, itemsComposed.CollectionKind);
        Assert.Equal(2, itemsComposed.Types.Count());
        Assert.Contains(itemsComposed.Types, static x => x.Name == "Decision" && x.TypeDefinition is CodeEnum);
        if (extraBranches.Contains("type: integer", StringComparison.Ordinal))
            Assert.Contains(itemsComposed.Types, static x => x.Name == "integer");
    }

    [Theory]
    [InlineData("anyOf", true)]
    [InlineData("anyOf", false)]
    [InlineData("oneOf", true)]
    [InlineData("oneOf", false)]
    public async Task PreservesMixedUnionMemberTypesInNullableCollectionsAsync(string unionKind, bool nullFirst)
    {
        var nullBranch = "- type: 'null'";
        var otherBranches = "- $ref: '#/components/schemas/Decision'\n- type: integer";
        var branches = nullFirst ? $"{nullBranch}\n{otherBranches}" : $"{otherBranches}\n{nullBranch}";
        var description = $$"""
            openapi: 3.1.0
            info:
              title: Mixed union collection reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /things:
                get:
                  operationId: listThings
                  responses:
                    '200':
                      description: A thing
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                Thing:
                  type: object
                  properties:
                    decisions:
                      type: array
                      items:
                        {{unionKind}}:
                          {{branches.Replace("\n", "\n              ")}}
                Decision:
                  type: string
                  enum: [approve, deny]
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);
        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");
        var decisionsProp = Assert.Single(thingClass.Properties, static x => x.Name == "decisions");
        var composedType = Assert.IsAssignableFrom<CodeComposedTypeBase>(decisionsProp.Type);
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Complex, composedType.CollectionKind);
        Assert.Equal(2, composedType.Types.Count());
        Assert.Contains(composedType.Types, static x => x.Name == "Decision" && x.TypeDefinition is CodeEnum);
        Assert.Contains(composedType.Types, static x => x.Name == "integer");
        Assert.Null(codeModel.FindChildByName<CodeClass>("Thing_decisionsMember1"));
    }

    [Theory]
    [InlineData("oneOf", false)]
    [InlineData("oneOf", true)]
    [InlineData("anyOf", false)]
    [InlineData("anyOf", true)]
    public async Task UnwrapsNullableObjectUnionReferencingAllOfDerivedSchemaAsync(string unionKind, bool nullFirst)
    {
        var refBranch = "- $ref: '#/components/schemas/Derived'";
        var nullBranch = "- type: 'null'";
        var branches = nullFirst ? $"{nullBranch}\n{refBranch}" : $"{refBranch}\n{nullBranch}";
        var description = $$"""
            openapi: 3.1.0
            info:
              title: Nullable derived ref reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /things:
                get:
                  operationId: listThings
                  responses:
                    '200':
                      description: A thing
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                DiscriminatedBase:
                  type: object
                  discriminator:
                    propertyName: kind
                    mapping:
                      derived: '#/components/schemas/DiscriminatedDerived'
                  properties:
                    kind:
                      type: string
                    id:
                      type: string
                DiscriminatedDerived:
                  allOf:
                    - $ref: '#/components/schemas/DiscriminatedBase'
                    - type: object
                      properties:
                        extra:
                          type: string
                Base:
                  type: object
                  properties:
                    id:
                      type: string
                Derived:
                  allOf:
                    - $ref: '#/components/schemas/Base'
                    - type: object
                      properties:
                        extra:
                          type: string
                Thing:
                  type: object
                  properties:
                    child:
                      type: [object, 'null']
                      {{unionKind}}:
                        {{branches.Replace("\n", "\n            ")}}
                    discriminatedChild:
                      type: [object, 'null']
                      {{unionKind}}:
                        {{branches.Replace("#/components/schemas/Derived", "#/components/schemas/DiscriminatedDerived").Replace("\n", "\n            ")}}
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);
        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");
        var childProp = Assert.Single(thingClass.Properties, static x => x.Name == "child");
        var childType = Assert.IsType<CodeType>(childProp.Type);
        var derivedClass = Assert.IsType<CodeClass>(childType.TypeDefinition);
        Assert.Equal("Derived", derivedClass.Name);
        Assert.Equal("Base", derivedClass.StartBlock.Inherits?.Name);
        Assert.Single(derivedClass.Properties, static x => x.Name == "extra");
        Assert.Null(codeModel.FindChildByName<CodeClass>("Thing_child"));

        var discChildProp = Assert.Single(thingClass.Properties, static x => x.Name == "discriminatedChild");
        var discChildType = Assert.IsType<CodeType>(discChildProp.Type);
        var discDerivedClass = Assert.IsType<CodeClass>(discChildType.TypeDefinition);
        Assert.Equal("DiscriminatedDerived", discDerivedClass.Name);
        Assert.Equal("DiscriminatedBase", discDerivedClass.StartBlock.Inherits?.Name);
        Assert.Single(discDerivedClass.Properties, static x => x.Name == "extra");
        Assert.Null(codeModel.FindChildByName<CodeClass>("Thing_discriminatedChild"));
    }

    [Theory]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    public async Task PreservesFormatAndAllOfConstraintsWhenNullableUnionHasSingleReferenceAsync(string unionKind)
    {
        var description = $$"""
            openapi: 3.1.0
            info:
              title: Sibling format and allOf reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /things:
                get:
                  operationId: listThings
                  responses:
                    '200':
                      description: A thing
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                Identifier:
                  type: string
                Base:
                  type: object
                  properties:
                    id:
                      type: string
                Other:
                  type: object
                  properties:
                    otherProp:
                      type: string
                Thing:
                  type: object
                  properties:
                    correlationId:
                      type: string
                      format: uuid
                      {{unionKind}}:
                        - $ref: '#/components/schemas/Identifier'
                        - type: 'null'
                    composed:
                      allOf:
                        - $ref: '#/components/schemas/Base'
                        - type: object
                          properties:
                            extra:
                              type: string
                      {{unionKind}}:
                        - $ref: '#/components/schemas/Other'
                        - type: 'null'
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);
        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");

        var correlationProp = Assert.Single(thingClass.Properties, static x => x.Name == "correlationId");
        Assert.Equal("Guid", correlationProp.Type.Name);

        var composedProp = Assert.Single(thingClass.Properties, static x => x.Name == "composed");
        var composedType = Assert.IsType<CodeType>(composedProp.Type);
        var composedClass = Assert.IsType<CodeClass>(composedType.TypeDefinition);
        Assert.Equal("Base", composedClass.StartBlock.Inherits?.Name);
        Assert.Single(composedClass.Properties, static x => x.Name == "extra");
    }

    [Theory]
    [InlineData("3.1.0", "type: 'null'")]
    [InlineData("3.0.4", "enum: [null]")]
    public async Task PreservesCollectionShapeForArraysWithNullOnlyItemsAsync(string openApiVersion, string itemsYaml)
    {
        var description = $$"""
            openapi: {{openApiVersion}}
            info:
              title: Null-only array items reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /things:
                get:
                  operationId: listThings
                  responses:
                    '200':
                      description: A thing
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                Thing:
                  type: object
                  properties:
                    nullItems:
                      type: array
                      items:
                        {{itemsYaml}}
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);
        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");
        var nullItemsProp = Assert.Single(thingClass.Properties, static x => x.Name == "nullItems");
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Complex, nullItemsProp.Type.CollectionKind);
        Assert.Equal(KiotaBuilder.UntypedNodeName, nullItemsProp.Type.Name);
    }

    [Theory]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    public async Task PreservesWrapperOwnEnumWhenCombiningRefWithNullOnlyBranchAsync(string unionKind)
    {
        var description = $$"""
            openapi: 3.0.4
            info:
              title: Wrapper own enum reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /things:
                get:
                  operationId: listThings
                  responses:
                    '200':
                      description: A thing
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                Identifier:
                  type: string
                Thing:
                  type: object
                  properties:
                    decision:
                      type: string
                      enum: [approve, deny]
                      {{unionKind}}:
                        - $ref: '#/components/schemas/Identifier'
                        - enum: [null]
                    decisions:
                      type: array
                      items:
                        type: string
                        enum: [approve, deny]
                        {{unionKind}}:
                          - $ref: '#/components/schemas/Identifier'
                          - enum: [null]
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);
        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");

        var decisionProp = Assert.Single(thingClass.Properties, static x => x.Name == "decision");
        var decisionType = Assert.IsType<CodeType>(decisionProp.Type);
        var decisionEnum = Assert.IsType<CodeEnum>(decisionType.TypeDefinition);
        Assert.Equal(new[] { "approve", "deny" }, decisionEnum.Options.Select(static x => x.SerializationName));

        var decisionsProp = Assert.Single(thingClass.Properties, static x => x.Name == "decisions");
        var decisionsType = Assert.IsType<CodeType>(decisionsProp.Type);
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Complex, decisionsType.CollectionKind);
        var decisionsEnum = Assert.IsType<CodeEnum>(decisionsType.TypeDefinition);
        Assert.Equal(new[] { "approve", "deny" }, decisionsEnum.Options.Select(static x => x.SerializationName));
    }

    [Theory]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    public async Task PreservesWrapperItemsAndReferencedEnumsWithFormatInSingleReferenceUnionsAsync(string unionKind)
    {
        var description = $$"""
            openapi: 3.1.0
            info:
              title: Wrapper items and formatted referenced enum reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /things:
                get:
                  operationId: listThings
                  responses:
                    '200':
                      description: A thing
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                Decision:
                  type: string
                  enum: [approve, deny]
                StringArray:
                  type: array
                  items:
                    type: string
                Thing:
                  type: object
                  properties:
                    decisions:
                      type: [array, 'null']
                      items:
                        $ref: '#/components/schemas/Decision'
                      {{unionKind}}:
                        - $ref: '#/components/schemas/StringArray'
                        - type: 'null'
                    singleDecision:
                      type: string
                      format: email
                      {{unionKind}}:
                        - $ref: '#/components/schemas/Decision'
                    nullableDecision:
                      type: [string, 'null']
                      format: email
                      {{unionKind}}:
                        - $ref: '#/components/schemas/Decision'
                        - type: 'null'
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);
        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");

        var decisionsProp = Assert.Single(thingClass.Properties, static x => x.Name == "decisions");
        var decisionsType = Assert.IsType<CodeType>(decisionsProp.Type);
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Complex, decisionsType.CollectionKind);
        var decisionsEnum = Assert.IsType<CodeEnum>(decisionsType.TypeDefinition);
        Assert.Equal("Decision", decisionsEnum.Name);

        var singleDecisionProp = Assert.Single(thingClass.Properties, static x => x.Name == "singleDecision");
        var singleDecisionType = Assert.IsType<CodeType>(singleDecisionProp.Type);
        var singleDecisionEnum = Assert.IsType<CodeEnum>(singleDecisionType.TypeDefinition);
        Assert.Equal("Decision", singleDecisionEnum.Name);

        var nullableDecisionProp = Assert.Single(thingClass.Properties, static x => x.Name == "nullableDecision");
        var nullableDecisionType = Assert.IsType<CodeType>(nullableDecisionProp.Type);
        var nullableDecisionEnum = Assert.IsType<CodeEnum>(nullableDecisionType.TypeDefinition);
        Assert.Equal("Decision", nullableDecisionEnum.Name);
    }

    [Theory]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    public async Task RetainsComposedObjectAndNestedArrayUnionsAsync(string unionKind)
    {
        var description = $$"""
            openapi: 3.1.0
            info:
              title: Composed branch and nested array union reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /things:
                get:
                  operationId: listThings
                  responses:
                    '200':
                      description: A thing
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                StringArray:
                  type: array
                  items:
                    type: string
                Thing:
                  type: object
                  properties:
                    composedOrInt:
                      {{unionKind}}:
                        - type: integer
                        - allOf:
                            - type: object
                              properties:
                                id:
                                  type: string
                            - type: object
                              properties:
                                label:
                                  type: string
                        - type: 'null'
                    nestedMatrix:
                      type: array
                      items:
                        {{unionKind}}:
                          - $ref: '#/components/schemas/StringArray'
                          - type: 'null'
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);
        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");

        var composedProp = Assert.Single(thingClass.Properties, static x => x.Name == "composedOrInt");
        var composedType = Assert.IsAssignableFrom<CodeComposedTypeBase>(composedProp.Type);
        Assert.Contains(composedType.Types, static x => x.Name == "integer");
        var composedObjectMember = Assert.Single(composedType.Types, static x => x.TypeDefinition is CodeClass);
        var composedObjectClass = Assert.IsType<CodeClass>(composedObjectMember.TypeDefinition);
        Assert.Single(composedObjectClass.Properties, static x => x.Name == "id");
        Assert.Single(composedObjectClass.Properties, static x => x.Name == "label");

        var nestedMatrixProp = Assert.Single(thingClass.Properties, static x => x.Name == "nestedMatrix");
        Assert.Equal(KiotaBuilder.UntypedNodeName, nestedMatrixProp.Type.Name);
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.None, nestedMatrixProp.Type.CollectionKind);
    }

    [Theory]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    public async Task ResolvesSingleReferenceAllOfEnumMemberInUnionAsync(string unionKind)
    {
        var description = $$"""
            openapi: 3.1.0
            info:
              title: Single-ref allOf enum member in union reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /things:
                get:
                  operationId: listThings
                  responses:
                    '200':
                      description: A thing
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                Decision:
                  type: string
                  enum: [approve, deny]
                Approval:
                  type: string
                  enum: [yes, no]
                Outcome:
                  type: string
                  enum: [pass, fail]
                EmailDecision:
                  type: string
                  enum: [allow, block]
                UuidDecision:
                  type: string
                  enum: [always, never]
                MixedArray:
                  type: array
                  items:
                    {{unionKind}}:
                      - type: string
                      - type: integer
                Thing:
                  type: object
                  properties:
                    status:
                      {{unionKind}}:
                        - type: string
                        - allOf:
                            - $ref: '#/components/schemas/Decision'
                    statusWithScalar:
                      {{unionKind}}:
                        - type: string
                        - allOf:
                            - $ref: '#/components/schemas/Approval'
                            - type: string
                    statusWithDescription:
                      {{unionKind}}:
                        - type: string
                        - allOf:
                            - $ref: '#/components/schemas/Outcome'
                            - description: Outcome value
                    statusWithEmailFormat:
                      {{unionKind}}:
                        - type: integer
                        - allOf:
                            - $ref: '#/components/schemas/EmailDecision'
                            - type: string
                              format: email
                    statusWithUuidFormat:
                      {{unionKind}}:
                        - type: integer
                        - allOf:
                            - $ref: '#/components/schemas/UuidDecision'
                            - type: string
                              format: uuid
                    boolOrMixedArray:
                      {{unionKind}}:
                        - type: boolean
                        - allOf:
                            - $ref: '#/components/schemas/MixedArray'
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);
        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");

        foreach (var (propName, expectedEnumName) in new[] { ("status", "Decision"), ("statusWithScalar", "Approval"), ("statusWithDescription", "Outcome") })
        {
            var statusProp = Assert.Single(thingClass.Properties, x => x.Name == propName);
            var composedType = Assert.IsAssignableFrom<CodeComposedTypeBase>(statusProp.Type);
            Assert.Contains(composedType.Types, static x => x.Name == "string");
            var enumMember = Assert.Single(composedType.Types, static x => x.TypeDefinition is CodeEnum);
            var resolvedEnum = Assert.IsType<CodeEnum>(enumMember.TypeDefinition);
            Assert.Equal(expectedEnumName, resolvedEnum.Name);
        }

        var emailProp = Assert.Single(thingClass.Properties, static x => x.Name == "statusWithEmailFormat");
        var emailComposed = Assert.IsAssignableFrom<CodeComposedTypeBase>(emailProp.Type);
        Assert.Contains(emailComposed.Types, static x => x.Name == "integer");
        var emailEnumMember = Assert.Single(emailComposed.Types, static x => x.TypeDefinition is CodeEnum);
        Assert.Equal("EmailDecision", Assert.IsType<CodeEnum>(emailEnumMember.TypeDefinition).Name);

        var uuidProp = Assert.Single(thingClass.Properties, static x => x.Name == "statusWithUuidFormat");
        var uuidComposed = Assert.IsAssignableFrom<CodeComposedTypeBase>(uuidProp.Type);
        Assert.Contains(uuidComposed.Types, static x => x.Name == "integer");
        Assert.Contains(uuidComposed.Types, static x => x.Name == "Guid");

        var mixedArrayProp = Assert.Single(thingClass.Properties, static x => x.Name == "boolOrMixedArray");
        var mixedArrayUnion = Assert.IsAssignableFrom<CodeComposedTypeBase>(mixedArrayProp.Type);
        Assert.Contains(mixedArrayUnion.Types, static x => x.Name == "boolean");
        Assert.Contains(mixedArrayUnion.Types, static x => x.Name == KiotaBuilder.UntypedNodeName);
        Assert.DoesNotContain(mixedArrayUnion.Types, static x => x.Name is "string" or "integer");
    }

    [Theory]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    public async Task TerminatesRecursiveNullableCollectionUnionWithoutStackOverflowAsync(string unionKind)
    {
        var description = $$"""
            openapi: 3.1.0
            info:
              title: Recursive nullable collection union reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /things:
                get:
                  operationId: listThings
                  responses:
                    '200':
                      description: A thing
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                Value:
                  {{unionKind}}:
                    - $ref: '#/components/schemas/ValueArray'
                    - type: 'null'
                ValueArray:
                  type: array
                  items:
                    $ref: '#/components/schemas/Value'
                Thing:
                  type: object
                  properties:
                    rootValue:
                      $ref: '#/components/schemas/Value'
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);
        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");
        var rootValueProp = Assert.Single(thingClass.Properties, static x => x.Name == "rootValue");
        Assert.Equal(KiotaBuilder.UntypedNodeName, rootValueProp.Type.Name);
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Complex, rootValueProp.Type.CollectionKind);
    }

    [Theory]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    public async Task AllowsCachedModelRecursionThroughWrapperAndCollectionGuardsAsync(string unionKind)
    {
        var description = $$"""
            openapi: 3.1.0
            info:
              title: Cached model recursion through wrapper and collection guards
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /nodes:
                get:
                  operationId: getMaybeNode
                  responses:
                    '200':
                      description: A node
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/MaybeNode'
              /node-arrays:
                get:
                  operationId: getNodeArray
                  responses:
                    '200':
                      description: Nodes
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/NodeArray'
            components:
              schemas:
                MaybeNode:
                  {{unionKind}}:
                    - $ref: '#/components/schemas/Node'
                    - type: 'null'
                Node:
                  type: object
                  properties:
                    next:
                      $ref: '#/components/schemas/MaybeNode'
                NodeArray:
                  type: array
                  items:
                    $ref: '#/components/schemas/TreeNode'
                TreeNode:
                  type: object
                  properties:
                    children:
                      $ref: '#/components/schemas/NodeArray'
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);

        var nodeClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Node");
        var nextProp = Assert.Single(nodeClass.Properties, static x => x.Name == "next");
        var nextType = Assert.IsType<CodeType>(nextProp.Type);
        Assert.Same(nodeClass, nextType.TypeDefinition);

        var treeNodeClass = Assert.Single(modelsNS.Classes, static x => x.Name == "TreeNode");
        var childrenProp = Assert.Single(treeNodeClass.Properties, static x => x.Name == "children");
        var childrenType = Assert.IsType<CodeType>(childrenProp.Type);
        Assert.Same(treeNodeClass, childrenType.TypeDefinition);
        Assert.Equal(CodeTypeBase.CodeTypeCollectionKind.Complex, childrenType.CollectionKind);
    }

    [Theory]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    public async Task TerminatesRecursiveAllOfComposedUnionWithoutStackOverflowAsync(string unionKind)
    {
        var description = $$"""
            openapi: 3.1.0
            info:
              title: Recursive allOf composed union reproduction
              version: 1.0.0
            servers:
              - url: https://example.invalid
            paths:
              /values:
                get:
                  operationId: getValue
                  responses:
                    '200':
                      description: A value
                      content:
                        application/json:
                          schema:
                            $ref: '#/components/schemas/Thing'
            components:
              schemas:
                Value:
                  {{unionKind}}:
                    - type: integer
                    - allOf:
                        - $ref: '#/components/schemas/Value'
                Thing:
                  type: object
                  properties:
                    value:
                      $ref: '#/components/schemas/Value'
            """;

        await using var stream = await GetDocumentStreamAsync(description);
        var builder = new KiotaBuilder(NullLogger<KiotaBuilder>.Instance, new GenerationConfiguration { ClientClassName = "ReproClient", ClientNamespaceName = "EnumRepro" }, _httpClient);
        var document = await builder.CreateOpenApiDocumentAsync(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(document);

        var codeModel = builder.CreateSourceModel(builder.CreateUriSpace(document));
        var modelsNS = codeModel.FindNamespaceByName("EnumRepro.models");
        Assert.NotNull(modelsNS);
        var thingClass = Assert.Single(modelsNS.Classes, static x => x.Name == "Thing");
        var valueProp = Assert.Single(thingClass.Properties, static x => x.Name == "value");
        var composedType = Assert.IsAssignableFrom<CodeComposedTypeBase>(valueProp.Type);
        Assert.Contains(composedType.Types, static x => x.Name == "integer");
        Assert.Contains(composedType.Types, static x => x.Name == KiotaBuilder.UntypedNodeName);
    }
}
