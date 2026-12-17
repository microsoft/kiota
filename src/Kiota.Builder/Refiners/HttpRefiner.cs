using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kiota.Builder.CodeDOM;
using Kiota.Builder.Configuration;
using Kiota.Builder.Extensions;
using Kiota.Builder.Writers.Http;
using Microsoft.Extensions.Logging;

namespace Kiota.Builder.Refiners;

public class HttpRefiner(GenerationConfiguration configuration, ILogger? logger) : CommonLanguageRefiner(configuration, logger)
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    public HttpRefiner(GenerationConfiguration configuration) : this(configuration, null) { }

    private const string BaseUrl = "BaseUrl";
    private const string BaseUrlName = "string";
    public override Task RefineAsync(CodeNamespace generatedCode, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            CapitalizeNamespacesFirstLetters(generatedCode);
            ReplaceIndexersByMethodsWithParameter(
                generatedCode,
                false,
                static x => $"By{x.ToFirstCharacterUpperCase()}",
                static x => x.ToFirstCharacterUpperCase(),
                GenerationLanguage.HTTP);
            cancellationToken.ThrowIfCancellationRequested();
            ReplaceReservedNames(
                generatedCode,
                new HttpReservedNamesProvider(),
                x => $"{x}_escaped");
            RemoveCancellationParameter(generatedCode);
            ConvertUnionTypesToWrapper(
                generatedCode,
                _configuration.UsesBackingStore,
                static s => s
            );
            cancellationToken.ThrowIfCancellationRequested();
            SetBaseUrlForRequestBuilderMethods(generatedCode, GetBaseUrl(generatedCode));
            RefineHttpParameters(generatedCode);
            // Remove unused code from the DOM e.g Models, BarrelInitializers, e.t.c
            RemoveUnusedCodeElements(generatedCode);
        }, cancellationToken);
    }

    private string? GetBaseUrl(CodeElement element)
    {
        return element.GetImmediateParentOfType<CodeNamespace>()
                      .GetRootNamespace()?
                      .FindChildByName<CodeClass>(_configuration.ClientClassName)?
                      .Methods?
                      .FirstOrDefault(static x => x.IsOfKind(CodeMethodKind.ClientConstructor))?
                      .BaseUrl;
    }

    private static void CapitalizeNamespacesFirstLetters(CodeElement current)
    {
        if (current is CodeNamespace currentNamespace)
            currentNamespace.Name = currentNamespace.Name.Split('.').Select(static x => x.ToFirstCharacterUpperCase()).Aggregate(static (x, y) => $"{x}.{y}");
        CrawlTree(current, CapitalizeNamespacesFirstLetters);
    }

    private static void SetBaseUrlForRequestBuilderMethods(CodeElement current, string? baseUrl)
    {
        if (baseUrl is not null && current is CodeClass codeClass && codeClass.IsOfKind(CodeClassKind.RequestBuilder))
        {
            // Add a new property named BaseUrl and set its value to the baseUrl string
            var baseUrlProperty = new CodeProperty
            {
                Name = BaseUrl,
                Kind = CodePropertyKind.Custom,
                Access = AccessModifier.Private,
                DefaultValue = baseUrl,
                Type = new CodeType { Name = BaseUrlName, IsExternal = true }
            };
            codeClass.AddProperty(baseUrlProperty);
        }
        CrawlTree(current, (element) => SetBaseUrlForRequestBuilderMethods(element, baseUrl));
    }

    private void RemoveUnusedCodeElements(CodeElement element)
    {
        if (!IsRequestBuilderClass(element) || IsBaseRequestBuilder(element) || IsRequestBuilderClassWithoutAnyHttpOperations(element))
        {
            var parentNameSpace = element.GetImmediateParentOfType<CodeNamespace>();
            parentNameSpace?.RemoveChildElement(element);
        }
        CrawlTree(element, RemoveUnusedCodeElements);
    }

    private static void RefineHttpParameters(CodeElement element)
    {
        if (element is CodeClass { Kind: CodeClassKind.RequestBuilder } codeClass &&
            codeClass.GetPropertyOfKind(CodePropertyKind.UrlTemplate) is { } template)
        {
            foreach (var queryClass in codeClass.InnerClasses.Where(static c => c.IsOfKind(CodeClassKind.QueryParameters)))
            {
                foreach (var property in queryClass.Properties.Where(static p =>
                    !HttpConventionService.IsValidVariableName(p.Name) || HttpConventionService.IsEnvironmentVariable(p.Name)))
                {
                    property.SerializationName = property.WireName;
                    queryClass.RenameChildElement(property.Name, GetVariableName(codeClass, property.Name, "Query"));
                }
            }

            var (path, _, _) = HttpConventionService.SplitUrlTemplate(template.DefaultValue);
            var addedKeys = new HashSet<string>(StringComparer.Ordinal);
            for (var current = codeClass.GetImmediateParentOfType<CodeNamespace>();
                 current.Parent is CodeNamespace parent;
                 current = parent)
            {
                if (!current.IsItemNamespace) continue;

                var parameters = parent.Classes
                    .Where(IsRequestBuilderClass)
                    .SelectMany(static builder => builder.UnorderedMethods)
                    .Where(static method => method.IsOfKind(CodeMethodKind.IndexerBackwardCompatibility))
                    .SelectMany(static method => method.Parameters)
                    .Where(static parameter => parameter.IsOfKind(CodeParameterKind.Custom));
                foreach (var parameter in parameters)
                {
                    var key = parameter.WireName;
                    if (!path.Contains($"{{{key}}}", StringComparison.Ordinal) &&
                        !path.Contains($"{{+{key}}}", StringComparison.Ordinal)) continue;
                    if (!addedKeys.Add(key)) continue;

                    codeClass.AddProperty(new CodeProperty
                    {
                        Name = GetVariableName(codeClass, parameter.Name, "Path"),
                        Kind = CodePropertyKind.PathParameters,
                        Type = (CodeTypeBase)parameter.Type.Clone(),
                        Access = AccessModifier.Public,
                        DefaultValue = parameter.DefaultValue,
                        SerializationName = key,
                        Documentation = parameter.Documentation
                    });
                }
            }
        }
        CrawlTree(element, RefineHttpParameters);
    }

    private static string GetVariableName(CodeClass builder, string name, string location)
    {
        if (!HttpConventionService.IsValidVariableName(name))
            name = location + "Value";
        var candidate = name;
        var suffix = 1;
        while (HttpConventionService.IsEnvironmentVariable(candidate) ||
               builder.ContainsMember(candidate) ||
               builder.InnerClasses.Any(c => c.IsOfKind(CodeClassKind.QueryParameters) && c.ContainsMember(candidate)))
        {
            candidate = suffix == 1 ? $"{name}{location}" : $"{name}{location}{suffix}";
            suffix++;
        }
        return candidate;
    }

    private static bool IsRequestBuilderClass(CodeElement element)
    {
        return element is CodeClass code && code.IsOfKind(CodeClassKind.RequestBuilder);
    }

    private bool IsBaseRequestBuilder(CodeElement element)
    {
        return element is CodeClass codeClass &&
            codeClass.Name.Equals(_configuration.ClientClassName, StringComparison.Ordinal);
    }

    private static bool IsRequestBuilderClassWithoutAnyHttpOperations(CodeElement element)
    {
        return element is CodeClass codeClass && codeClass.IsOfKind(CodeClassKind.RequestBuilder) &&
               !codeClass.Methods.Any(static method => method.IsOfKind(CodeMethodKind.RequestExecutor));
    }
}
