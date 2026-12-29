using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Kiota.Builder.CodeDOM;
using Kiota.Builder.Configuration;
using Kiota.Builder.OrderComparers;
using Kiota.Builder.Refiners;
using Kiota.Builder.Writers;
using Xunit;

namespace Kiota.Builder.Tests.Writers.TypeScript;

public sealed class CodeFileWriterTests : IDisposable
{
    private const string DefaultPath = "./";
    private const string DefaultName = "name";
    private readonly StringWriter tw;
    private readonly LanguageWriter writer;
    private readonly CodeNamespace root;
    public CodeFileWriterTests()
    {
        writer = LanguageWriter.GetLanguageWriter(GenerationLanguage.TypeScript, DefaultPath, DefaultName);
        tw = new StringWriter();
        writer.SetTextWriter(tw);
        root = CodeNamespace.InitRootNamespace();
    }

    public void Dispose()
    {
        tw?.Dispose();
        GC.SuppressFinalize(this);
    }

    private void WriteCode(LanguageWriter writer, CodeElement element)
    {
        writer.Write(element);
        if (element is not CodeNamespace)
            foreach (var childElement in element.GetChildElements()
                         .Order(new CodeElementOrderComparer()))
            {
                WriteCode(writer, childElement);
            }

    }

    [Fact]
    public async Task WritesAutoGenerationStartAsync()
    {
        var generationConfiguration = new GenerationConfiguration { Language = GenerationLanguage.TypeScript };
        var parentClass = TestHelper.CreateModelClassInModelsNamespace(generationConfiguration, root, "parentClass", true);
        TestHelper.AddSerializationPropertiesToModelClass(parentClass);
        await ILanguageRefiner.RefineAsync(generationConfiguration, root, cancellationToken: TestContext.Current.CancellationToken);
        var modelsNS = root.FindChildByName<CodeNamespace>(generationConfiguration.ModelsNamespaceName);
        var codeFile = modelsNS.FindChildByName<CodeFile>("index", false);
        WriteCode(writer, codeFile);

        var result = tw.ToString();
        Assert.Contains("/* eslint-disable */", result);
        Assert.Contains("/* tslint:disable */", result);
        Assert.Contains("export function deserializeIntoParentClass", result);
        Assert.Contains("export interface ParentClass", result);
        Assert.Contains("export function serializeParentClass", result);
        Assert.Contains("/* eslint-enable */", result);
        Assert.Contains("/* tslint:enable */", result);
    }

    [Fact]
    public async Task WritesValueImportForRuntimePrimitiveInComposedTypeAsync()
    {
        var generationConfiguration = new GenerationConfiguration { Language = GenerationLanguage.TypeScript };
        var parentClass = TestHelper.CreateModelClassInModelsNamespace(generationConfiguration, root, "parentClass", false);
        var composedType = new CodeUnionType { Name = "expiresAt" };
        composedType.AddType(new CodeType { Name = "DateOnly" }, new CodeType { Name = "Guid" }, new CodeType { Name = "string" });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "expiresAt",
            Kind = CodePropertyKind.Custom,
            Type = composedType,
        });
        TestHelper.AddSerializationPropertiesToModelClass(parentClass);
        await ILanguageRefiner.RefineAsync(generationConfiguration, root, cancellationToken: TestContext.Current.CancellationToken);
        var modelsNS = root.FindChildByName<CodeNamespace>(generationConfiguration.ModelsNamespaceName);
        var codeFile = modelsNS.FindChildByName<CodeFile>("index", false);
        WriteCode(writer, codeFile);

        var result = tw.ToString();
        // the composed type is narrowed with "instanceof", which is a value usage, so the imports cannot be erased
        Assert.Contains("import { DateOnly, Guid, ", result);
        Assert.Contains("instanceof DateOnly", result);
        Assert.Contains("instanceof Guid", result);
        Assert.DoesNotContain("type DateOnly", result);
        Assert.DoesNotContain("type Guid", result);
    }

    [Fact]
    public async Task WritesValueImportForRuntimePrimitiveCollectionInComposedTypeAsync()
    {
        var generationConfiguration = new GenerationConfiguration { Language = GenerationLanguage.TypeScript };
        var parentClass = TestHelper.CreateModelClassInModelsNamespace(generationConfiguration, root, "parentClass", false);
        var composedType = new CodeUnionType { Name = "expiresAt" };
        composedType.AddType(
            new CodeType { Name = "DateOnly", CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array },
            new CodeType { Name = "Guid", CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array },
            new CodeType { Name = "string" });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "expiresAt",
            Kind = CodePropertyKind.Custom,
            Type = composedType,
        });
        TestHelper.AddSerializationPropertiesToModelClass(parentClass);
        await ILanguageRefiner.RefineAsync(generationConfiguration, root, cancellationToken: TestContext.Current.CancellationToken);
        var modelsNS = root.FindChildByName<CodeNamespace>(generationConfiguration.ModelsNamespaceName);
        var codeFile = modelsNS.FindChildByName<CodeFile>("index", false);
        WriteCode(writer, codeFile);

        var result = tw.ToString();
        // collection branches are narrowed with "instanceof" on each item, which is a value usage, so the imports cannot be erased
        Assert.Contains("import { DateOnly, Guid, ", result);
        Assert.Contains("(parentClass.expiresAt).every(item => item instanceof DateOnly)", result);
        Assert.Contains("(parentClass.expiresAt).every(item => item instanceof Guid)", result);
        Assert.Contains("writer.writeCollectionOfPrimitiveValues<DateOnly>(\"expiresAt\", parentClass.expiresAt as DateOnly[]);", result);
        Assert.DoesNotContain("type DateOnly", result);
        Assert.DoesNotContain("type Guid", result);
    }

    [Fact]
    public async Task WritesAliasedExternalApiErrorAndPreservesLocalModelReferencesAsync()
    {
        var generationConfiguration = new GenerationConfiguration { Language = GenerationLanguage.TypeScript };
        var apiErrorClass = TestHelper.CreateModelClassInModelsNamespace(generationConfiguration, root, "ApiError");
        apiErrorClass.IsErrorDefinition = true;
        apiErrorClass.AddProperty(new CodeProperty
        {
            Name = "error",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = "string" },
        });

        var derivedErrorClass = TestHelper.CreateModelClassInModelsNamespace(generationConfiguration, root, "ValidationApiError");
        derivedErrorClass.IsErrorDefinition = false;
        derivedErrorClass.StartBlock.Inherits = new CodeType
        {
            Name = apiErrorClass.Name,
            TypeDefinition = apiErrorClass,
        };
        derivedErrorClass.AddProperty(new CodeProperty
        {
            Name = "field",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = "string" },
        });

        var siblingErrorClass = TestHelper.CreateModelClassInModelsNamespace(generationConfiguration, root, "ServerError");
        siblingErrorClass.IsErrorDefinition = true;
        siblingErrorClass.AddProperty(new CodeProperty
        {
            Name = "traceId",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = "string" },
        });

        await ILanguageRefiner.RefineAsync(generationConfiguration, root, cancellationToken: TestContext.Current.CancellationToken);
        var modelsNS = root.FindChildByName<CodeNamespace>(generationConfiguration.ModelsNamespaceName);
        var codeFile = modelsNS.FindChildByName<CodeFile>("index", false);
        WriteCode(writer, codeFile);

        var result = tw.ToString();
        var importMatch = Regex.Match(result, @"import \{[^}]*\btype ApiError as ([A-Za-z0-9_]+)\b[^}]*\} from '@microsoft/kiota-abstractions';");
        Assert.True(importMatch.Success, $"Expected aliased external ApiError import in:{Environment.NewLine}{result}");
        var emittedAlias = importMatch.Groups[1].Value;

        Assert.NotEqual("ApiError", emittedAlias, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("type ApiError,", result);
        Assert.DoesNotContain("type ApiError }", result);
        Assert.Contains($"export interface ApiError extends {emittedAlias}, Parsable {{", result);
        Assert.Contains($"export interface ServerError extends {emittedAlias}, Parsable {{", result);
        Assert.Contains("export interface ValidationApiError extends ApiError, Parsable {", result);
        Assert.Contains("export function deserializeIntoApiError(apiError: Partial<ApiError> | undefined = {})", result);
        Assert.Contains("export function serializeApiError(apiError: Partial<ApiError> | undefined | null = {}, isSerializingDerivedType: boolean = false)", result);
    }

    [Fact]
    public async Task DoesNotAliasExternalApiErrorWhenNoModelCollidesAsync()
    {
        var generationConfiguration = new GenerationConfiguration { Language = GenerationLanguage.TypeScript };
        var exampleErrorClass = TestHelper.CreateModelClassInModelsNamespace(generationConfiguration, root, "ExampleError");
        exampleErrorClass.IsErrorDefinition = true;
        exampleErrorClass.AddProperty(new CodeProperty
        {
            Name = "error",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = "string" },
        });

        await ILanguageRefiner.RefineAsync(generationConfiguration, root, cancellationToken: TestContext.Current.CancellationToken);
        var modelsNS = root.FindChildByName<CodeNamespace>(generationConfiguration.ModelsNamespaceName);
        var codeFile = modelsNS.FindChildByName<CodeFile>("index", false);
        WriteCode(writer, codeFile);

        var result = tw.ToString();
        Assert.Contains("import { type ApiError, type Parsable, type ParseNode, type SerializationWriter } from '@microsoft/kiota-abstractions';", result);
        Assert.DoesNotContain("type ApiError as ", result);
        Assert.Contains("export interface ExampleError extends ApiError, Parsable {", result);
    }

}
