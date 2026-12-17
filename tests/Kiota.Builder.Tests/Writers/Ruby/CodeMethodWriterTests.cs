using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Kiota.Builder.CodeDOM;
using Kiota.Builder.Extensions;
using Kiota.Builder.Writers;
using Kiota.Builder.Writers.Ruby;

using Microsoft.OpenApi.MicrosoftExtensions;

using Xunit;

namespace Kiota.Builder.Tests.Writers.Ruby;

public sealed class CodeMethodWriterTests : IDisposable
{
    private const string DefaultPath = "./";
    private const string DefaultName = "name";
    private readonly StringWriter tw;
    private readonly LanguageWriter writer;
    private CodeMethod method;
    private CodeMethod voidMethod;
    private CodeClass parentClass;
    private const string MethodName = "methodName";
    private const string ReturnTypeName = "Somecustomtype";
    private const string MethodDescription = "some description";
    private const string ParamDescription = "some parameter description";
    private const string ParamName = "paramName";
    private readonly CodeNamespace root;
    public CodeMethodWriterTests()
    {
        writer = LanguageWriter.GetLanguageWriter(GenerationLanguage.Ruby, DefaultPath, DefaultName);
        tw = new StringWriter();
        writer.SetTextWriter(tw);
        root = CodeNamespace.InitRootNamespace();
    }
    private void setup(bool withInheritance = false)
    {
        if (parentClass != null)
            throw new InvalidOperationException("setup() must only be called once");
        CodeClass baseClass = default;
        if (withInheritance)
        {
            baseClass = root.AddClass(new CodeClass
            {
                Name = "someParentClass",
            }).First();
            baseClass.AddProperty(new CodeProperty
            {
                Name = "definedInParent",
                Type = new CodeType
                {
                    Name = "string"
                },
                Kind = CodePropertyKind.Custom,
            });
        }
        parentClass = new CodeClass
        {
            Name = "parentClass"
        };
        if (withInheritance)
        {
            parentClass.StartBlock.Inherits = new CodeType
            {
                Name = "someParentClass",
                TypeDefinition = baseClass
            };
        }
        root.AddClass(parentClass);
        method = new CodeMethod
        {
            Name = MethodName,
            ReturnType = new CodeType
            {
                Name = ReturnTypeName
            }
        };
        voidMethod = new CodeMethod
        {
            Name = MethodName,
            ReturnType = new CodeType
            {
                Name = "void"
            }
        };
        parentClass.AddMethod(voidMethod);
        parentClass.AddMethod(method);
    }
    public void Dispose()
    {
        tw?.Dispose();
        GC.SuppressFinalize(this);
    }
    private void AddRequestProperties()
    {
        parentClass.AddProperty(new CodeProperty
        {
            Name = "requestAdapter",
            Kind = CodePropertyKind.RequestAdapter,
            Type = new CodeType
            {
                Name = "RequestAdapter",
            },
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "pathParameters",
            Kind = CodePropertyKind.PathParameters,
            Type = new CodeType
            {
                Name = "string",
            }
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "urlTemplate",
            Kind = CodePropertyKind.UrlTemplate,
            Type = new CodeType
            {
                Name = "string",
            },
        });
    }
    private void AddSerializationProperties()
    {
        parentClass.AddProperty(new CodeProperty
        {
            Name = "additionalData",
            Kind = CodePropertyKind.AdditionalData,
            Type = new CodeType
            {
                Name = "string"
            }
        });
        var dummyProp = parentClass.AddProperty(new CodeProperty
        {
            Name = "dummyProp",
            Type = new CodeType
            {
                Name = "string"
            }
        }).First();
        parentClass.AddProperty(new CodeProperty
        {
            Name = "dummyColl",
            Type = new CodeType
            {
                Name = "string",
                CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
            }
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "dummyComplexColl",
            Type = new CodeType
            {
                Name = "Complex",
                CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
                TypeDefinition = new CodeClass
                {
                    Name = "SomeComplexType",
                    Parent = root.AddNamespace("models")
                }
            }
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "dummyEnumCollection",
            Type = new CodeType
            {
                Name = "SomeEnum",
                TypeDefinition = new CodeEnum
                {
                    Name = "EnumType",
                    Parent = root.AddNamespace("models")
                }
            }
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "definedInParent",
            Type = new CodeType
            {
                Name = "string"
            }
        });

    }
    [Fact]
    public void WritesRequestBuilderWithParametersUsingTheSnakeCasedParameter()
    {
        setup();
        var targetNamespace = root.AddNamespace("models.sub");
        var target = targetNamespace.AddClass(new CodeClass
        {
            Name = "WithDomainNameQuoteRequestBuilder",
            Kind = CodeClassKind.RequestBuilder,
        }).First();
        method.Kind = CodeMethodKind.RequestBuilderWithParameters;
        method.ReturnType = new CodeType { Name = "WithDomainNameQuoteRequestBuilder", TypeDefinition = target };
        method.AddParameter(new CodeParameter
        {
            Name = "domainName",
            Kind = CodeParameterKind.Path,
            Type = new CodeType { Name = "string" },
        });
        AddRequestProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("Models::Sub::WithDomainNameQuoteRequestBuilder.new", result);
        Assert.Contains("domain_name", result);
        Assert.DoesNotContain("domainName", result);
    }
    [Fact]
    public void WritesRequestBuilderInTheRootNamespaceWithoutALeadingSeparator()
    {
        setup();
        var target = root.AddClass(new CodeClass
        {
            Name = "RootRequestBuilder",
            Kind = CodeClassKind.RequestBuilder,
        }).First();
        method.Kind = CodeMethodKind.RequestBuilderWithParameters;
        method.ReturnType = new CodeType { Name = "RootRequestBuilder", TypeDefinition = target };
        AddRequestProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("RootRequestBuilder.new", result);
        Assert.DoesNotContain("return RootRequestBuilder.new", result);
        Assert.DoesNotContain("::RootRequestBuilder", result);
    }
    [Fact]
    public void WritesEnumDeserializerInTheRootNamespaceWithoutALeadingSeparator()
    {
        setup();
        var enumDefinition = root.AddEnum(new CodeEnum { Name = "SomeEnum" }).First();
        parentClass.AddProperty(new CodeProperty
        {
            Name = "enumValue",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = "SomeEnum", TypeDefinition = enumDefinition },
        });
        method.Kind = CodeMethodKind.Deserializer;
        method.IsAsync = false;
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("get_enum_value(SomeEnum)", result);
        Assert.DoesNotContain("(::SomeEnum)", result);
    }
    [Fact]
    public void WritesVoidRequestExecutorWithoutAFactory()
    {
        setup();
        voidMethod.Kind = CodeMethodKind.RequestExecutor;
        voidMethod.HttpMethod = HttpMethod.Get;
        AddRequestProperties();
        writer.Write(voidMethod);
        var result = tw.ToString();
        Assert.Contains("send_no_response_content_async", result);
        Assert.DoesNotContain("send_async(request_info, nil", result);
    }
    [Fact]
    public void WritesModelCollectionRequestExecutorWithTheCollectionSendMethod()
    {
        setup();
        var model = root.AddClass(new CodeClass { Name = "SomeModel", Kind = CodeClassKind.Model }).First();
        method.Kind = CodeMethodKind.RequestExecutor;
        method.HttpMethod = HttpMethod.Get;
        method.ReturnType = new CodeType
        {
            Name = "SomeModel",
            TypeDefinition = model,
            CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
        };
        AddRequestProperties();
        writer.Write(method);
        Assert.Contains("send_collection_async", tw.ToString());
    }
    [Fact]
    public void WritesPrimitiveCollectionRequestExecutorWithTheCollectionSendMethod()
    {
        setup();
        method.Kind = CodeMethodKind.RequestExecutor;
        method.HttpMethod = HttpMethod.Get;
        method.ReturnType = new CodeType { Name = "string", CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array };
        AddRequestProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("send_collection_of_primitive_async", result);
        Assert.DoesNotContain(", string,", result);
    }
    [Fact]
    public void WritesScalarRequestExecutorWithoutABareTypeName()
    {
        setup();
        method.Kind = CodeMethodKind.RequestExecutor;
        method.HttpMethod = HttpMethod.Get;
        method.ReturnType = new CodeType { Name = "string" };
        AddRequestProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("send_primitive_async", result);
        Assert.DoesNotContain(", string,", result);
    }
    [Fact]
    public void WritesEnumCollectionDeserializerAsAnEnumCollection()
    {
        setup();
        AddEnumCollectionProperty();
        method.Kind = CodeMethodKind.Deserializer;
        method.IsAsync = false;
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("get_collection_of_enum_values", result);
        Assert.DoesNotContain("get_collection_of_object_values", result);
    }
    [Fact]
    public void WritesEnumCollectionSerializerAsAnEnumCollection()
    {
        setup();
        AddEnumCollectionProperty();
        method.Kind = CodeMethodKind.Serializer;
        method.IsAsync = false;
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("write_collection_of_enum_values", result);
        Assert.DoesNotContain("write_collection_of_object_values", result);
    }
    [Theory]
    [InlineData("int64", "get_number_value")]
    [InlineData("sbyte", "get_number_value")]
    [InlineData("byte", "get_number_value")]
    [InlineData("double", "get_float_value")]
    [InlineData("decimal", "get_float_value")]
    [InlineData("binary", "get_string_value")]
    [InlineData("base64", "get_string_value")]
    [InlineData("base64url", "get_string_value")]
    public void WritesKnownReadersForEveryPrimitiveFormat(string typeName, string expectedReader)
    {
        setup();
        parentClass.AddProperty(new CodeProperty
        {
            Name = "value",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = typeName },
        });
        method.Kind = CodeMethodKind.Deserializer;
        method.IsAsync = false;
        writer.Write(method);
        Assert.Contains(expectedReader, tw.ToString());
    }
    [Theory]
    [InlineData("int64", "get_collection_of_primitive_values(Integer)")]
    [InlineData("double", "get_collection_of_primitive_values(Float)")]
    [InlineData("binary", "get_collection_of_primitive_values(String)")]
    [InlineData("base64", "get_collection_of_primitive_values(String)")]
    [InlineData("base64url", "get_collection_of_primitive_values(String)")]
    public void WritesKnownReadersForACollectionOfEveryPrimitiveFormat(string typeName, string expectedReader)
    {
        setup();
        parentClass.AddProperty(new CodeProperty
        {
            Name = "values",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = typeName, CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array },
        });
        method.Kind = CodeMethodKind.Deserializer;
        method.IsAsync = false;
        writer.Write(method);
        Assert.Contains(expectedReader, tw.ToString());
    }
    [Fact]
    public void WritesMultipartRequestBodyAsParsable()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Post;
        method.RequestBodyContentType = "multipart/form-data";
        AddRequestProperties();
        method.AddParameter(new CodeParameter
        {
            Name = "body",
            Kind = CodeParameterKind.RequestBody,
            Type = new CodeType { Name = "MultipartBody", IsExternal = true },
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("set_content_from_parsable", result);
        Assert.DoesNotContain("set_content_from_scalar", result);
    }
    private void AddEnumCollectionProperty()
    {
        var enumDefinition = new CodeEnum { Name = "SomeEnum", Parent = root.AddNamespace("models") };
        parentClass.AddProperty(new CodeProperty
        {
            Name = "enumColl",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType
            {
                Name = "SomeEnum",
                TypeDefinition = enumDefinition,
                CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
            },
        });
    }
    [Fact]
    public void WritesBinaryCollectionRequestExecutorWithTheCollectionSendMethod()
    {
        setup();
        method.Kind = CodeMethodKind.RequestExecutor;
        method.HttpMethod = HttpMethod.Get;
        // the refiner replaces a binary type with StringIO but keeps the collection kind
        method.ReturnType = new CodeType
        {
            Name = "StringIO",
            CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
        };
        AddRequestProperties();
        writer.Write(method);
        var result = tw.ToString();
        // a whole binary body is a stream, but elements inside a payload arrive as JSON strings and
        // the runtime has no collection reader for a stream
        Assert.Contains("send_collection_of_primitive_async(request_info, String,", result);
    }
    [Fact]
    public void WritesStreamRequestExecutorWithThePrimitiveSendMethod()
    {
        setup();
        method.Kind = CodeMethodKind.RequestExecutor;
        method.HttpMethod = HttpMethod.Get;
        // the refiner replaces a binary type with StringIO
        method.ReturnType = new CodeType { Name = "StringIO" };
        AddRequestProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("send_primitive_async(request_info, StringIO,", result);
        Assert.DoesNotContain("send_async", result);
        Assert.DoesNotContain("send_collection_of_primitive_async", result);
    }
    [Theory]
    [InlineData("binary")]
    [InlineData("base64")]
    [InlineData("base64url")]
    public void WritesBinaryModelPropertiesAsStringsBothWays(string typeName)
    {
        setup();
        parentClass.AddProperty(new CodeProperty
        {
            Name = "value",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = typeName },
        });
        method.Kind = CodeMethodKind.Serializer;
        method.IsAsync = false;
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("write_string_value", result);
        Assert.DoesNotContain("write_object_value(\"value\"", result);
    }
    [Fact]
    public void WritesModelResponseWithItsFactoryEvenWhenNamedLikeAPrimitive()
    {
        setup();
        var model = root.AddClass(new CodeClass { Name = "Date", Kind = CodeClassKind.Model }).First();
        method.Kind = CodeMethodKind.RequestExecutor;
        method.HttpMethod = HttpMethod.Get;
        method.ReturnType = new CodeType { Name = "Date", TypeDefinition = model };
        AddRequestProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("send_async", result);
        Assert.Contains("create_from_discriminator_value", result);
        Assert.DoesNotContain("send_primitive_async", result);
    }
    [Theory]
    // kiota type, scalar reader, scalar writer, collection element constant
    [InlineData("string", "get_string_value", "write_string_value", "String")]
    [InlineData("boolean", "get_boolean_value", "write_boolean_value", "\"boolean\"")]
    [InlineData("integer", "get_number_value", "write_number_value", "Integer")]
    [InlineData("int64", "get_number_value", "write_number_value", "Integer")]
    [InlineData("int8", "get_number_value", "write_number_value", "Integer")]
    [InlineData("uint8", "get_number_value", "write_number_value", "Integer")]
    [InlineData("double", "get_float_value", "write_float_value", "Float")]
    [InlineData("decimal", "get_float_value", "write_float_value", "Float")]
    [InlineData("guid", "get_guid_value", "write_guid_value", "UUIDTools::UUID")]
    [InlineData("binary", "get_string_value", "write_string_value", "String")]
    [InlineData("base64", "get_string_value", "write_string_value", "String")]
    [InlineData("base64url", "get_string_value", "write_string_value", "String")]
    public void ReadsAndWritesEveryPrimitiveConsistently(string kiotaType, string reader, string writerMethod, string elementConstant)
    {
        setup();
        parentClass.AddProperty(new CodeProperty
        {
            Name = "scalar",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = kiotaType },
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "collection",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = kiotaType, CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array },
        });

        method.Kind = CodeMethodKind.Deserializer;
        method.IsAsync = false;
        writer.Write(method);
        var deserialized = tw.ToString();
        Assert.Contains($"\"scalar\" => ->(n) {{ @scalar = n.{reader} }}", deserialized);
        Assert.Contains($"get_collection_of_primitive_values({elementConstant})", deserialized);

        using var serializerWriter = new StringWriter();
        var second = LanguageWriter.GetLanguageWriter(GenerationLanguage.Ruby, DefaultPath, DefaultName);
        second.SetTextWriter(serializerWriter);
        var serializer = parentClass.AddMethod(new CodeMethod
        {
            Name = "serialize",
            Kind = CodeMethodKind.Serializer,
            IsAsync = false,
            ReturnType = new CodeType { Name = "void" },
        }).First();
        second.Write(serializer);
        var serialized = serializerWriter.ToString();
        Assert.Contains($"{writerMethod}(\"scalar\", @scalar)", serialized);
        Assert.Contains("write_collection_of_primitive_values(\"collection\", @collection)", serialized);
    }
    [Fact]
    public void WritesACollectionOfBinaryRequestBodyAsAScalarNotAStream()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Put;
        method.RequestBodyContentType = "application/json";
        AddRequestProperties();
        // the refiner renames a binary body to StringIO but keeps the collection kind, and
        // set_stream_content takes one stream rather than a list of them
        method.AddParameter(new CodeParameter
        {
            Name = "body",
            Kind = CodeParameterKind.RequestBody,
            Type = new CodeType
            {
                Name = "StringIO",
                CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
            },
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain("set_stream_content", result);
        Assert.Contains("set_content_from_scalar(@request_adapter, \"application/json\", body)", result);
    }
    [Fact]
    public void WritesStreamContentWithTheSnakeCasedContentTypeParameter()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Put;
        AddRequestProperties();
        method.AddParameter(new CodeParameter
        {
            Name = "body",
            Kind = CodeParameterKind.RequestBody,
            Type = new CodeType { Name = "StringIO" },
        });
        method.AddParameter(new CodeParameter
        {
            Name = "contentType",
            Kind = CodeParameterKind.RequestBodyContentType,
            Type = new CodeType { Name = "string" },
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("set_stream_content(body, content_type)", result);
        Assert.DoesNotContain("contentType", result);
    }
    [Fact]
    public void WritesAParameterDefaultValueWithoutSnakeCasingIt()
    {
        setup();
        method.Kind = CodeMethodKind.RequestExecutor;
        method.HttpMethod = HttpMethod.Get;
        AddRequestProperties();
        method.AddParameter(new CodeParameter
        {
            Name = "someParam",
            Kind = CodeParameterKind.Custom,
            Optional = true,
            DefaultValue = "\"SomeDefaultValue\"",
            Type = new CodeType { Name = "string" },
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("some_param = \"SomeDefaultValue\"", result);
    }
    [Theory]
    [InlineData("double")]
    [InlineData("int64")]
    [InlineData("binary")]
    public void WritesAModelNamedLikeAPrimitiveThroughItsFactory(string modelName)
    {
        setup();
        var model = root.AddClass(new CodeClass { Name = modelName, Kind = CodeClassKind.Model }).First();
        parentClass.AddProperty(new CodeProperty
        {
            Name = "value",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = modelName, TypeDefinition = model },
        });
        method.Kind = CodeMethodKind.Deserializer;
        method.IsAsync = false;
        writer.Write(method);
        var deserialized = tw.ToString();
        Assert.Contains("get_object_value", deserialized);
        Assert.DoesNotContain("get_float_value", deserialized);
        Assert.DoesNotContain("get_number_value", deserialized);
        Assert.DoesNotContain("get_string_value", deserialized);

        using var serializerWriter = new StringWriter();
        var second = LanguageWriter.GetLanguageWriter(GenerationLanguage.Ruby, DefaultPath, DefaultName);
        second.SetTextWriter(serializerWriter);
        var serializer = parentClass.AddMethod(new CodeMethod
        {
            Name = "serialize",
            Kind = CodeMethodKind.Serializer,
            IsAsync = false,
            ReturnType = new CodeType { Name = "void" },
        }).First();
        second.Write(serializer);
        var serialized = serializerWriter.ToString();
        Assert.Contains("write_object_value", serialized);
        Assert.DoesNotContain("write_float_value", serialized);
        Assert.DoesNotContain("write_number_value", serialized);
    }
    [Fact]
    public void EscapesTheRequestBodyContentTypeLiteral()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Post;
        method.RequestBodyContentType = "application/json'; system('rm -rf /') #\n\r\t\\\"$x";
        AddRequestProperties();
        method.AddParameter(new CodeParameter
        {
            Name = "body",
            Kind = CodeParameterKind.RequestBody,
            Type = new CodeType { Name = "string" },
        });
        writer.Write(method);
        var result = tw.ToString();
        // the single quoted literal must not be closed early, and every control character and
        // backslash has to arrive escaped
        Assert.DoesNotContain("'application/json'; system", result);
        Assert.Contains("\"application/json'; system('rm -rf /') \\#", result);
        var emitted = result.Split('\n').First(static x => x.Contains("set_content_from", StringComparison.Ordinal));
        Assert.Contains("\\n", emitted, StringComparison.Ordinal);
        Assert.Contains("\\r", emitted, StringComparison.Ordinal);
        Assert.Contains("\\t", emitted, StringComparison.Ordinal);
        Assert.Contains("\\\\", emitted, StringComparison.Ordinal);
        Assert.Contains("\\\"", emitted, StringComparison.Ordinal);
    }
    [Fact]
    public void WritesEnumRequestExecutorWithTheEnumConstant()
    {
        setup();
        var enumDefinition = root.AddEnum(new CodeEnum { Name = "SomeEnum" }).First();
        method.Kind = CodeMethodKind.RequestExecutor;
        method.HttpMethod = HttpMethod.Get;
        method.ReturnType = new CodeType { Name = "SomeEnum", TypeDefinition = enumDefinition };
        AddRequestProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("send_primitive_async(request_info, SomeEnum,", result);
        Assert.DoesNotContain("create_from_discriminator_value", result);
    }
    [Fact]
    public void WritesEnumCollectionRequestExecutorWithTheEnumConstant()
    {
        setup();
        var enumDefinition = root.AddEnum(new CodeEnum { Name = "SomeEnum" }).First();
        method.Kind = CodeMethodKind.RequestExecutor;
        method.HttpMethod = HttpMethod.Get;
        method.ReturnType = new CodeType
        {
            Name = "SomeEnum",
            TypeDefinition = enumDefinition,
            CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
        };
        AddRequestProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("send_collection_of_primitive_async(request_info, SomeEnum,", result);
        Assert.DoesNotContain("create_from_discriminator_value", result);
    }
    [Theory]
    [InlineData("int64")]
    [InlineData("double")]
    [InlineData("string")]
    [InlineData("binary")]
    public void DocumentsAModelNamedLikeAPrimitiveByItsOwnName(string modelName)
    {
        setup();
        var model = root.AddClass(new CodeClass { Name = modelName, Kind = CodeClassKind.Model }).First();
        Assert.Equal(modelName.ToFirstCharacterUpperCase(),
            new RubyConventionService().TranslateType(new CodeType { Name = modelName, TypeDefinition = model }));
    }
    [Theory]
    [InlineData("void")]
    [InlineData("nil")]
    public void WritesAModelNamedLikeVoidThroughItsFactory(string modelName)
    {
        setup();
        var model = root.AddClass(new CodeClass { Name = modelName, Kind = CodeClassKind.Model }).First();
        method.Kind = CodeMethodKind.RequestExecutor;
        method.HttpMethod = HttpMethod.Get;
        method.ReturnType = new CodeType { Name = modelName, TypeDefinition = model };
        AddRequestProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("send_async", result);
        Assert.Contains("create_from_discriminator_value", result);
        Assert.DoesNotContain("send_no_response_content_async", result);
    }
    [Fact]
    public void WritesAModelNamedLikeTheStreamTypeAsParsable()
    {
        setup();
        var model = root.AddClass(new CodeClass { Name = "StringIO", Kind = CodeClassKind.Model }).First();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Post;
        method.RequestBodyContentType = "application/json";
        AddRequestProperties();
        method.AddParameter(new CodeParameter
        {
            Name = "body",
            Kind = CodeParameterKind.RequestBody,
            Type = new CodeType { Name = "StringIO", TypeDefinition = model },
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("set_content_from_parsable", result);
        Assert.DoesNotContain("set_stream_content", result);
    }
    private void AddRequestBodyParameters()
    {
        var stringType = new CodeType
        {
            Name = "string",
        };
        var requestConfigClass = parentClass.AddInnerClass(new CodeClass
        {
            Name = "RequestConfig",
            Kind = CodeClassKind.RequestConfiguration,
        }).First();
        requestConfigClass.AddProperty(new()
        {
            Name = "h",
            Kind = CodePropertyKind.Headers,
            Type = stringType,
        },
        new()
        {
            Name = "q",
            Kind = CodePropertyKind.QueryParameters,
            Type = stringType,
        },
        new()
        {
            Name = "o",
            Kind = CodePropertyKind.Options,
            Type = stringType,
        });
        method.AddParameter(new CodeParameter
        {
            Name = "b",
            Kind = CodeParameterKind.RequestBody,
            Type = stringType,
        });
        method.AddParameter(new CodeParameter
        {
            Name = "config",
            Kind = CodeParameterKind.RequestConfiguration,
            Type = new CodeType
            {
                Name = "RequestConfig",
                TypeDefinition = requestConfigClass,
                ActionOf = true,
            },
            Optional = true,
        });
    }
    [Fact]
    public void WritesRequestBuilder()
    {
        setup();
        method.Kind = CodeMethodKind.RequestBuilderBackwardCompatibility;
        Assert.Throws<InvalidOperationException>(() => writer.Write(method));
    }
    [Fact]
    public void WritesRequestBodiesThrowOnNullHttpMethod()
    {
        setup();
        method.Kind = CodeMethodKind.RequestExecutor;
        Assert.Throws<InvalidOperationException>(() => writer.Write(method));
        method.Kind = CodeMethodKind.RequestGenerator;
        Assert.Throws<InvalidOperationException>(() => writer.Write(method));
    }
    [Fact]
    public void WritesRequestExecutorBody()
    {
        setup();
        method.Kind = CodeMethodKind.RequestExecutor;
        method.HttpMethod = HttpMethod.Get;
        var error4XX = root.AddClass(new CodeClass
        {
            Name = "Error4XX",
        }).First();
        var error5XX = root.AddClass(new CodeClass
        {
            Name = "Error5XX",
        }).First();
        var error401 = root.AddClass(new CodeClass
        {
            Name = "Error401",
        }).First();
        method.AddErrorMapping("4XX", new CodeType { Name = "Error4XX", TypeDefinition = error4XX });
        method.AddErrorMapping("5XX", new CodeType { Name = "Error5XX", TypeDefinition = error5XX });
        method.AddErrorMapping("401", new CodeType { Name = "Error401", TypeDefinition = error401 });
        AddRequestBodyParameters();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("request_info", result);
        Assert.Contains("error_mapping = {}", result);
        Assert.Contains("error_mapping[\"4XX\"] = ->(pn) { Error4XX.create_from_discriminator_value(pn) }", result);
        Assert.Contains("error_mapping[\"5XX\"] = ->(pn) { Error5XX.create_from_discriminator_value(pn) }", result);
        Assert.Contains("error_mapping[\"401\"] = ->(pn) { Error401.create_from_discriminator_value(pn) }", result);
        Assert.Contains("send_async", result);
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void WritesRequestExecutorBodyWithNamespace()
    {
        setup();
        voidMethod.Kind = CodeMethodKind.RequestExecutor;
        voidMethod.HttpMethod = HttpMethod.Get;
        AddRequestBodyParameters();
        writer.Write(voidMethod);
        var result = tw.ToString();
        Assert.Contains("request_info", result);
        Assert.Contains("send_no_response_content_async", result);
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void WritesRequestGeneratorBodyForAModelBody()
    {
        setup();
        var model = root.AddClass(new CodeClass { Name = "SomeModel", Kind = CodeClassKind.Model }).First();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Post;
        method.RequestBodyContentType = "application/json";
        AddRequestProperties();
        method.AddParameter(new CodeParameter
        {
            Name = "body",
            Kind = CodeParameterKind.RequestBody,
            Type = new CodeType { Name = "SomeModel", TypeDefinition = model },
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("set_content_from_parsable", result);
        Assert.DoesNotContain("set_content_from_scalar", result);
    }
    [Theory]
    [InlineData(1)]
    [InlineData(3000)]
    public void WritesModelFactoryBody(int mappingCount)
    {
        setup();
        var parentModel = root.AddClass(new CodeClass
        {
            Name = "parentModel",
            Kind = CodeClassKind.Model,
        }).First();
        var childModel = root.AddClass(new CodeClass
        {
            Name = "childModel",
            Kind = CodeClassKind.Model,
        }).First();
        childModel.StartBlock.Inherits = new CodeType
        {
            Name = "parentModel",
            TypeDefinition = parentModel,
        };
        var factoryMethod = parentModel.AddMethod(new CodeMethod
        {
            Name = "factory",
            Kind = CodeMethodKind.Factory,
            ReturnType = new CodeType
            {
                Name = "parentModel",
                TypeDefinition = parentModel,
            },
            IsStatic = true,
        }).First();
        parentModel.DiscriminatorInformation.AddDiscriminatorMapping("ns.childmodel", new CodeType
        {
            Name = "childModel",
            TypeDefinition = childModel,
        });
        for (var index = 1; index < mappingCount; index++)
            parentModel.DiscriminatorInformation.AddDiscriminatorMapping($"ns.childmodel{index:D4}", new CodeType
            {
                Name = "childModel",
                TypeDefinition = childModel,
            });
        parentModel.DiscriminatorInformation.DiscriminatorPropertyName = "@odata.type";
        factoryMethod.AddParameter(new CodeParameter
        {
            Name = "parseNode",
            Kind = CodeParameterKind.ParseNode,
            Type = new CodeType
            {
                Name = "ParseNode",
                TypeDefinition = new CodeClass
                {
                    Name = "ParseNode",
                },
                IsExternal = true,
            },
            Optional = false,
        });
        writer.Write(factoryMethod);
        var result = tw.ToString();
        Assert.Contains("mapping_value_node = parse_node.get_child_node(\"@odata.type\")", result);
        Assert.Contains("unless mapping_value_node.nil?", result);
        Assert.Contains("mapping_value = mapping_value_node.get_string_value", result);
        var cases = result.Split("case mapping_value", StringSplitOptions.None).Skip(1).ToArray();
        var conditionsPerCase = cases.Select(static block => block.Split('\n').Count(static line => line.TrimStart().StartsWith("when ", StringComparison.Ordinal))).ToArray();
        Assert.Equal(mappingCount, conditionsPerCase.Sum());
        Assert.All(conditionsPerCase, static count => Assert.InRange(count, 1, 1000));
        Assert.Contains("when \"ns.childmodel\"", result);
        Assert.Contains("return ChildModel.new", result);
        Assert.Contains(result.Split('\n'), static x => x.Trim() == "ParentModel.new");
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void EscapesModelFactoryBody()
    {
        setup();
        var parentModel = root.AddClass(new CodeClass
        {
            Name = "parentModel",
            Kind = CodeClassKind.Model,
        }).First();
        var childModel = root.AddClass(new CodeClass
        {
            Name = "childModel",
            Kind = CodeClassKind.Model,
        }).First();
        childModel.StartBlock.Inherits = new CodeType
        {
            Name = "parentModel",
            TypeDefinition = parentModel,
        };
        var factoryMethod = parentModel.AddMethod(new CodeMethod
        {
            Name = "factory",
            Kind = CodeMethodKind.Factory,
            ReturnType = new CodeType
            {
                Name = "parentModel",
                TypeDefinition = parentModel,
            },
            IsStatic = true,
        }).First();
        parentModel.DiscriminatorInformation.AddDiscriminatorMapping("ns.chi\"ld\nmodel", new CodeType
        {
            Name = "childModel",
            TypeDefinition = childModel,
        });
        parentModel.DiscriminatorInformation.DiscriminatorPropertyName = "@odata.ty\"pe\nx";
        factoryMethod.AddParameter(new CodeParameter
        {
            Name = "parseNode",
            Kind = CodeParameterKind.ParseNode,
            Type = new CodeType
            {
                Name = "ParseNode",
                TypeDefinition = new CodeClass
                {
                    Name = "ParseNode",
                },
                IsExternal = true,
            },
            Optional = false,
        });
        writer.Write(factoryMethod);
        var result = tw.ToString();
        Assert.Contains("mapping_value_node = parse_node.get_child_node(\"@odata.ty\\\"pe\\nx\")", result);
        Assert.Contains("when \"ns.chi\\\"ld\\nmodel\"", result);
    }
    [Fact]
    public void DoesntWriteFactorySwitchOnMissingParameter()
    {
        setup();
        var parentModel = root.AddClass(new CodeClass
        {
            Name = "parentModel",
            Kind = CodeClassKind.Model,
        }).First();
        var childModel = root.AddClass(new CodeClass
        {
            Name = "childModel",
            Kind = CodeClassKind.Model,
        }).First();
        childModel.StartBlock.Inherits = new CodeType
        {
            Name = "parentModel",
            TypeDefinition = parentModel,
        };
        var factoryMethod = parentModel.AddMethod(new CodeMethod
        {
            Name = "factory",
            Kind = CodeMethodKind.Factory,
            ReturnType = new CodeType
            {
                Name = "parentModel",
                TypeDefinition = parentModel,
            },
            IsStatic = true,
        }).First();
        parentModel.DiscriminatorInformation.AddDiscriminatorMapping("ns.childmodel", new CodeType
        {
            Name = "childModel",
            TypeDefinition = childModel,
        });
        parentModel.DiscriminatorInformation.DiscriminatorPropertyName = "@odata.type";
        Assert.Throws<InvalidOperationException>(() => writer.Write(factoryMethod));
    }
    [Fact]
    public void DoesntWriteFactorySwitchOnEmptyPropertyName()
    {
        setup();
        var parentModel = root.AddClass(new CodeClass
        {
            Name = "parentModel",
            Kind = CodeClassKind.Model,
        }).First();
        var childModel = root.AddClass(new CodeClass
        {
            Name = "childModel",
            Kind = CodeClassKind.Model,
        }).First();
        childModel.StartBlock.Inherits = new CodeType
        {
            Name = "parentModel",
            TypeDefinition = parentModel,
        };
        var factoryMethod = parentModel.AddMethod(new CodeMethod
        {
            Name = "factory",
            Kind = CodeMethodKind.Factory,
            ReturnType = new CodeType
            {
                Name = "parentModel",
                TypeDefinition = parentModel,
            },
            IsStatic = true,
        }).First();
        parentModel.DiscriminatorInformation.AddDiscriminatorMapping("ns.childmodel", new CodeType
        {
            Name = "childModel",
            TypeDefinition = childModel,
        });
        parentModel.DiscriminatorInformation.DiscriminatorPropertyName = string.Empty;
        factoryMethod.AddParameter(new CodeParameter
        {
            Name = "parseNode",
            Kind = CodeParameterKind.ParseNode,
            Type = new CodeType
            {
                Name = "ParseNode",
                TypeDefinition = new CodeClass
                {
                    Name = "ParseNode",
                },
                IsExternal = true,
            },
            Optional = false,
        });
        writer.Write(factoryMethod);
        var result = tw.ToString();
        Assert.DoesNotContain("mapping_value_node = parse_node.get_child_node(\"@odata.type\")", result);
        Assert.DoesNotContain("unless mapping_value_node.nil?", result);
        Assert.DoesNotContain("mapping_value = mapping_value_node.get_string_value", result);
        Assert.DoesNotContain("case mapping_value", result);
        Assert.DoesNotContain("when \"ns.childmodel\"", result);
        Assert.Contains(result.Split('\n'), static x => x.Trim() == "ParentModel.new");
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void DoesntWriteFactorySwitchOnEmptyMappings()
    {
        setup();
        var parentModel = root.AddClass(new CodeClass
        {
            Name = "parentModel",
            Kind = CodeClassKind.Model,
        }).First();
        var factoryMethod = parentModel.AddMethod(new CodeMethod
        {
            Name = "factory",
            Kind = CodeMethodKind.Factory,
            ReturnType = new CodeType
            {
                Name = "parentModel",
                TypeDefinition = parentModel,
            },
            IsStatic = true,
        }).First();
        parentModel.DiscriminatorInformation.DiscriminatorPropertyName = "@odata.type";
        factoryMethod.AddParameter(new CodeParameter
        {
            Name = "parseNode",
            Kind = CodeParameterKind.ParseNode,
            Type = new CodeType
            {
                Name = "ParseNode",
                TypeDefinition = new CodeClass
                {
                    Name = "ParseNode",
                },
                IsExternal = true,
            },
            Optional = false,
        });
        writer.Write(factoryMethod);
        var result = tw.ToString();
        Assert.DoesNotContain("mapping_value_node = parse_node.get_child_node(\"@odata.type\")", result);
        Assert.DoesNotContain("unless mapping_value_node.nil?", result);
        Assert.DoesNotContain("mapping_value = mapping_value_node.get_string_value", result);
        Assert.DoesNotContain("case mapping_value", result);
        Assert.DoesNotContain("when \"ns.childmodel\"", result);
        Assert.Contains(result.Split('\n'), static x => x.Trim() == "ParentModel.new");
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void WritesRequestGeneratorBody()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Get;
        method.AcceptedResponseTypes.Add("application/json");
        AddRequestProperties();
        AddRequestBodyParameters();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("request_info = MicrosoftKiotaAbstractions::RequestInformation.new", result);
        Assert.DoesNotContain("RequestInformation.new()", result);
        Assert.Contains("request_info.path_parameters", result);
        Assert.Contains("request_info.url_template", result);
        Assert.Contains("http_method = :GET", result);
        Assert.Contains("request_info.headers.try_add(\"Accept\", \"application/json\")", result);
        Assert.Contains("set_query_string_parameters_from_raw_object", result);
        Assert.Contains("add_headers_from_raw_object", result);
        Assert.Contains("add_request_options", result);
        Assert.Contains("set_content_from_scalar", result);
        Assert.Contains(result.Split('\n'), static x => x.Trim() == "request_info");
    }
    [Fact]
    public void WritesRequestGeneratorBodyWhenUrlTemplateIsOverrode()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Get;
        method.AcceptedResponseTypes.Add("application/json");
        AddRequestProperties();
        AddRequestBodyParameters();
        method.UrlTemplateOverride = "{baseurl+}/foo/bar";
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("request_info.url_template = \"{baseurl+}/foo/bar\"", result);
    }
    [Fact]
    public void EscapesRequestGeneratorBodyWhenUrlTemplateIsOverrode()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Get;
        method.AcceptedResponseTypes.Add("application/json");
        AddRequestProperties();
        AddRequestBodyParameters();
        method.UrlTemplateOverride = "{baseurl+}/foo/'bar\nbaz";
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("request_info.url_template = \"{baseurl+}/foo/'bar\\nbaz\"", result);
    }
    [Fact]
    public void WritesRequestGeneratorBodyKnownRequestBodyType()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Post;
        AddRequestProperties();
        AddRequestBodyParameters();
        method.Parameters.OfKind(CodeParameterKind.RequestBody).Type = new CodeType
        {
            Name = new RubyConventionService().StreamTypeName,
            IsExternal = true,
        };
        method.RequestBodyContentType = "application/json";
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("set_stream_content", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("application/json", result, StringComparison.OrdinalIgnoreCase);
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void WritesRequestGeneratorBodyUnknownRequestBodyType()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Post;
        AddRequestProperties();
        AddRequestBodyParameters();
        method.Parameters.OfKind(CodeParameterKind.RequestBody).Type = new CodeType
        {
            Name = new RubyConventionService().StreamTypeName,
            IsExternal = true,
        };
        method.AddParameter(new CodeParameter
        {
            Name = "request_content_type",
            Type = new CodeType()
            {
                Name = "string",
                IsExternal = true,
            },
            Kind = CodeParameterKind.RequestBodyContentType,
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("set_stream_content", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("application/json", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(", request_content_type", result, StringComparison.OrdinalIgnoreCase);
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void WritesInheritedDeSerializerBody()
    {
        setup(true);
        method.Kind = CodeMethodKind.Deserializer;
        method.IsAsync = false;
        AddSerializationProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("super.merge(", result);
        Assert.DoesNotContain("lambda", result);
        Assert.DoesNotContain("definedInParent", result, StringComparison.OrdinalIgnoreCase);
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void WritesDeSerializerBody()
    {
        setup();
        method.Kind = CodeMethodKind.Deserializer;
        method.IsAsync = false;
        AddSerializationProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("get_collection_of_primitive_values", result);
        Assert.Contains("get_collection_of_object_values", result);
        Assert.Contains("get_enum_value", result);
        Assert.Contains("definedInParent", result, StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public void WritesInheritedSerializerBody()
    {
        setup(true);
        method.Kind = CodeMethodKind.Serializer;
        method.IsAsync = false;
        AddSerializationProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("super", result);
        Assert.DoesNotContain("definedInParent", result, StringComparison.OrdinalIgnoreCase);
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void WritesSerializerBody()
    {
        setup();
        method.Kind = CodeMethodKind.Serializer;
        method.IsAsync = false;
        AddSerializationProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("write_collection_of_primitive_values", result);
        Assert.Contains("write_collection_of_object_values", result);
        Assert.Contains("write_enum_value", result);
        Assert.Contains("write_additional_data", result);
        Assert.Contains("definedInParent", result, StringComparison.OrdinalIgnoreCase);
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void EscapesWireNamesInSerializerAndDeserializerBody()
    {
        setup();
        AddSerializationProperties();
        parentClass.Properties.First(static x => x.Name.Equals("dummyProp", StringComparison.Ordinal)).SerializationName = "line1\"#\nbreak";
        method.Kind = CodeMethodKind.Serializer;
        method.IsAsync = false;
        writer.Write(method);
        var serializerResult = tw.ToString();
        Assert.Contains("write_string_value(\"line1\\\"\\#\\nbreak\",", serializerResult);
        tw.GetStringBuilder().Clear();
        method.Kind = CodeMethodKind.Deserializer;
        writer.Write(method);
        var deserializerResult = tw.ToString();
        Assert.Contains("\"line1\\\"\\#\\nbreak\" => ->(n)", deserializerResult);
    }
    [Fact]
    public void WritesTranslatedTypesDeSerializerBody()
    {
        setup();
        parentClass.AddProperty(new CodeProperty
        {
            Name = "guidId",
            Type = new CodeType
            {
                Name = "guid",
                CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
            },
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "dateTime",
            Type = new CodeType
            {
                Name = "date",
                CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
            },
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "isTrue",
            Type = new CodeType
            {
                Name = "boolean",
                CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
            }
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "numberTest",
            Type = new CodeType
            {
                Name = "number",
                CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
            }
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "DatetimeValueType",
            Type = new CodeType
            {
                Name = "dateTimeOffset",
                CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
            },
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "messages",
            Type = new CodeType
            {
                Name = "NewObjectName",
                CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Array,
            }
        });
        method.Kind = CodeMethodKind.Deserializer;
        method.IsAsync = false;
        AddSerializationProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("get_collection_of_primitive_values(String)", result);
        Assert.Contains("get_collection_of_primitive_values(\"boolean\")", result);
        Assert.Contains("get_collection_of_primitive_values(Integer)", result);
        Assert.Contains("get_collection_of_primitive_values(Date)", result);
        Assert.Contains("get_collection_of_primitive_values(DateTime)", result);
        Assert.Contains("get_collection_of_primitive_values(UUIDTools::UUID)", result);
        Assert.Contains("get_collection_of_primitive_values(NewObjectName)", result);
    }
    [Fact]
    public void WritesMethodSyncDescription()
    {
        setup();
        method.Documentation.DescriptionTemplate = MethodDescription;
        method.IsAsync = false;
        var parameter = new CodeParameter
        {
            Documentation = new()
            {
                DescriptionTemplate = ParamDescription,
            },
            Name = ParamName,
            Type = new CodeType
            {
                Name = "string"
            }
        };
        method.AddParameter(parameter);
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain("@return a CompletableFuture of", result);
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void WritesYardDocumentationWithoutTrailingWhitespace()
    {
        setup();
        method.Documentation.DescriptionTemplate = $"{MethodDescription}  ";
        method.AddParameter(new CodeParameter
        {
            Documentation = new() { DescriptionTemplate = ParamDescription },
            Name = ParamName,
            Type = new CodeType { Name = "string" },
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain("##", result, StringComparison.Ordinal);
        Assert.Contains($"# {MethodDescription}{Environment.NewLine}", result, StringComparison.Ordinal);
        Assert.Contains($"# @param {ParamName.ToSnakeCase()} {ParamDescription}", result, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Split(Environment.NewLine), static x => x.Length != x.TrimEnd().Length);
    }
    [Fact]
    public void Defensive()
    {
        setup();
        var codeMethodWriter = new CodeMethodWriter(new RubyConventionService());
        Assert.Throws<ArgumentNullException>(() => codeMethodWriter.WriteCodeElement(null, writer));
        Assert.Throws<ArgumentNullException>(() => codeMethodWriter.WriteCodeElement(method, null));
        var originalParent = method.Parent;
        method.Parent = CodeNamespace.InitRootNamespace();
        Assert.Throws<InvalidOperationException>(() => codeMethodWriter.WriteCodeElement(method, writer));
    }
    [Fact]
    public void ThrowsIfParentIsNotClass()
    {
        setup();
        method.Parent = CodeNamespace.InitRootNamespace();
        Assert.Throws<InvalidOperationException>(() => writer.Write(method));
    }
    private const string TaskPrefix = "CompletableFuture<";
    [Fact]
    public void DoesNotAddAsyncInformationOnSyncMethods()
    {
        setup();
        method.IsAsync = false;
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain(TaskPrefix, result);
        AssertExtensions.CurlyBracesAreClosed(result);
    }
    [Fact]
    public void WritesGetterToField()
    {
        setup();
        method.AddAccessedProperty();
        method.Kind = CodeMethodKind.Getter;
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("@some_property", result);
    }
    [Fact]
    public void WritesIndexer()
    {
        setup();
        AddRequestProperties();
        method.Kind = CodeMethodKind.IndexerBackwardCompatibility;
        method.OriginalIndexer = new()
        {
            Name = "indx",
            ReturnType = new CodeType
            {
                Name = "string",
            },
            IndexParameter = new()
            {
                Name = "id",
                SerializationName = "id",
                Type = new CodeType
                {
                    Name = "string",
                    IsNullable = true,
                },
            }
        };
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("request_adapter", result);
        Assert.Contains("path_parameters", result);
        Assert.Contains("= id", result);
        Assert.Contains("Somecustomtype.new", result);
        Assert.DoesNotContain("return Somecustomtype.new", result);
    }
    [Fact]
    public void EscapesIndexerPathParameterName()
    {
        setup();
        AddRequestProperties();
        method.Kind = CodeMethodKind.IndexerBackwardCompatibility;
        method.OriginalIndexer = new()
        {
            Name = "indx",
            ReturnType = new CodeType
            {
                Name = "string",
            },
            IndexParameter = new()
            {
                Name = "id",
                SerializationName = "i\"d\nvalue",
                Type = new CodeType
                {
                    Name = "string",
                    IsNullable = true,
                },
            }
        };
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("url_tpl_params[\"i\\\"d\\nvalue\"] = id", result);
    }
    [Fact]
    public void WritesPathParameterRequestBuilder()
    {
        setup();
        AddRequestProperties();
        method.Kind = CodeMethodKind.RequestBuilderWithParameters;
        method.AddParameter(new CodeParameter
        {
            Name = "pathParam",
            Kind = CodeParameterKind.Path,
            Type = new CodeType
            {
                Name = "string"
            }
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("request_adapter", result);
        Assert.Contains("path_parameters", result);
        Assert.Contains("path_param", result);
        Assert.DoesNotContain("pathParam", result);
        Assert.Contains("Somecustomtype.new", result);
        Assert.DoesNotContain("return Somecustomtype.new", result);
    }
    [Fact]
    public void WritesPathParametersInRequestBuilderConstructor()
    {
        setup(true);
        parentClass.Kind = CodeClassKind.RequestBuilder;
        AddRequestProperties();
        parentClass.GetPropertyOfKind(CodePropertyKind.UrlTemplate).DefaultValue = "\"{+baseurl}/drives/{drive%2Did}/search(q='{searchText}')\"";
        method.Kind = CodeMethodKind.Constructor;
        method.AddParameter(new CodeParameter
        {
            Name = "pathParameters",
            Kind = CodeParameterKind.PathParameters,
            Type = new CodeType { Name = "Hash" },
        });
        method.AddParameter(new CodeParameter
        {
            Name = "requestAdapter",
            Kind = CodeParameterKind.RequestAdapter,
            Type = new CodeType { Name = "RequestAdapter" },
        });
        method.AddParameter(new CodeParameter
        {
            Name = "searchText",
            Kind = CodeParameterKind.Path,
            Optional = true,
            Type = new CodeType { Name = "string" },
        });
        method.AddParameter(new CodeParameter
        {
            Name = "driveId",
            SerializationName = "drive%2Did",
            Kind = CodeParameterKind.Path,
            Optional = true,
            Type = new CodeType { Name = "string" },
        });
        writer.Write(method);
        var result = tw.ToString();
        var superCall = result.IndexOf("super(path_parameters, request_adapter, \"{+baseurl}/drives/{drive%2Did}/search(q='{searchText}')\")", StringComparison.Ordinal);
        Assert.True(superCall >= 0, result);
        Assert.True(result.IndexOf("@path_parameters[\"searchText\"] = search_text unless search_text.nil?", StringComparison.Ordinal) > superCall, result);
        Assert.True(result.IndexOf("@path_parameters[\"drive%2Did\"] = drive_id unless drive_id.nil?", StringComparison.Ordinal) > superCall, result);
    }
    [Fact]
    public void EscapesPathParameterKeysInRequestBuilderConstructor()
    {
        setup(true);
        parentClass.Kind = CodeClassKind.RequestBuilder;
        AddRequestProperties();
        method.Kind = CodeMethodKind.Constructor;
        method.AddParameter(new CodeParameter
        {
            Name = "pathParameters",
            Kind = CodeParameterKind.PathParameters,
            Type = new CodeType { Name = "Hash" },
        });
        method.AddParameter(new CodeParameter
        {
            Name = "requestAdapter",
            Kind = CodeParameterKind.RequestAdapter,
            Type = new CodeType { Name = "RequestAdapter" },
        });
        method.AddParameter(new CodeParameter
        {
            Name = "quoted",
            SerializationName = "\"q\"",
            Kind = CodeParameterKind.Path,
            Optional = true,
            Type = new CodeType { Name = "string" },
        });
        method.AddParameter(new CodeParameter
        {
            Name = "hostile",
            SerializationName = "a\"b\\c\r\n\t\0d$e#{x}#$y",
            Kind = CodeParameterKind.Path,
            Optional = true,
            Type = new CodeType { Name = "string" },
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("@path_parameters[\"\\\"q\\\"\"] = quoted unless quoted.nil?", result);
        Assert.Contains("@path_parameters[\"a\\\"b\\\\c\\r\\n\\t\\0d$e\\#{x}\\#$y\"] = hostile unless hostile.nil?", result);
    }
    [Fact]
    public void WritesSetterToField()
    {
        setup();
        method.AddAccessedProperty();
        method.Kind = CodeMethodKind.Setter;
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("@some_property =", result);
    }
    [Fact]
    public void WritesConstructor()
    {
        setup();
        method.Kind = CodeMethodKind.Constructor;
        var defaultValue = "someval";
        var propName = "propWithDefaultValue";
        parentClass.AddProperty(new CodeProperty
        {
            Name = propName,
            DefaultValue = defaultValue,
            Kind = CodePropertyKind.Custom,
            Type = new CodeType
            {
                Name = "string"
            }
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains($"@{propName.ToSnakeCase()} = {defaultValue}", result);
    }
    [Fact]
    public void EscapesStringDefaultsInConstructor()
    {
        setup();
        method.Kind = CodeMethodKind.Constructor;
        var propName = "propWithDefaultValue";
        parentClass.AddProperty(new CodeProperty
        {
            Name = propName,
            DefaultValue = "\"line1#\nline2\"",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType
            {
                Name = "string"
            }
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains($"@{propName.ToSnakeCase()} = \"line1\\#\\nline2\"", result);
    }
    [Fact]
    public void DoesNotWriteInvalidPrimitiveDefaultValues()
    {
        setup();
        method.Kind = CodeMethodKind.Constructor;
        parentClass.AddProperty(new CodeProperty
        {
            Name = "hostileBoolean",
            DefaultValue = "\"false; injected_call()\\\r\n\t$\"",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = "boolean" }
        });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "hostileNumber",
            DefaultValue = "1; injected_call()",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { Name = "integer" }
        });

        writer.Write(method);
        var result = tw.ToString();

        Assert.DoesNotContain("injected_call", result);
        Assert.DoesNotContain("@hostile_boolean =", result);
        Assert.DoesNotContain("@hostile_number =", result);
    }
    [Fact]
    public void EscapesParameterDefaultsInSignature()
    {
        setup();
        method.Kind = CodeMethodKind.Constructor;
        method.AddParameter(new CodeParameter
        {
            Name = "displayName",
            Type = new CodeType
            {
                Name = "string",
            },
            Optional = true,
            DefaultValue = "\"#{`id`}\"",
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("def initialize(display_name = \"\\#{`id`}\")", result);
    }
    [Fact]
    public void WritesConstructorWithDefaultValuesThatRequireParsing()
    {
        // property values taken from "kiota\tests\Kiota.Builder.IntegrationTests\ModelWithDefaultValues.json"
        setup();
        method.Kind = CodeMethodKind.Constructor;
        var defaultValueDateTime = "\"1900-01-01T00:00:00\"";
        var dateTimePropName = "propWithDefaultDateTimeValue";
        parentClass.AddProperty(new CodeProperty
        {
            Name = dateTimePropName,
            DefaultValue = defaultValueDateTime,
            Kind = CodePropertyKind.Custom,
            Type = new CodeType
            {
                Name = "DateTime"
            },
        });
        var defaultValueDate = "\"1900-01-01\"";
        var datePropName = "propWithDefaultDateValue";
        parentClass.AddProperty(new CodeProperty
        {
            Name = datePropName,
            DefaultValue = defaultValueDate,
            Kind = CodePropertyKind.Custom,
            Type = new CodeType
            {
                Name = "Date"
            }
        });
        var defaultValueUuid = "\"00000000-0000-0000-0000-000000000000\"";
        var uuidPropName = "propWithDefaultUuidValue";
        parentClass.AddProperty(new CodeProperty
        {
            Name = uuidPropName,
            DefaultValue = defaultValueUuid,
            Kind = CodePropertyKind.Custom,
            Type = new CodeType
            {
                Name = "Guid"
            }
        });
        var defaultValueTime = "\"00:00:00\"";
        var timePropName = "propWithDefaultTimeValue";
        parentClass.AddProperty(new CodeProperty
        {
            Name = timePropName,
            DefaultValue = defaultValueTime,
            Kind = CodePropertyKind.Custom,
            Type = new CodeType
            {
                Name = "Time"
            }
        });

        writer.Write(method);
        var result = tw.ToString();

        Assert.Contains($"@{dateTimePropName.ToSnakeCase()} = DateTime.parse({defaultValueDateTime})", result);
        Assert.Contains($"@{datePropName.ToSnakeCase()} = Date.parse({defaultValueDate})", result);
        Assert.Contains($"@{uuidPropName.ToSnakeCase()} = UUIDTools::UUID.parse({defaultValueUuid})", result);
        Assert.Contains($"@{timePropName.ToSnakeCase()} = Time.parse({defaultValueTime})", result);
    }
    [Fact]
    public void WritesConstructorWithEnumDefaultValueByWireName()
    {
        setup();
        method.Kind = CodeMethodKind.Constructor;
        var enumDef = root.AddEnum(new CodeEnum { Name = "TestEnum" }).First();
        enumDef.AddOption(new CodeEnumOption { Name = "OneZero", SerializationName = "1.0" });
        enumDef.AddOption(new CodeEnumOption { Name = "TwoZero", SerializationName = "2.0" });
        parentClass.AddProperty(new CodeProperty
        {
            Name = "version",
            DefaultValue = "2.0",
            Kind = CodePropertyKind.Custom,
            Type = new CodeType
            {
                Name = "TestEnum",
                TypeDefinition = enumDef,
            }
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("[:TwoZero]", result);
        Assert.DoesNotContain("[:2.0]", result);
    }
    [Fact]
    public void WritesWithUrl()
    {
        setup();
        method.Kind = CodeMethodKind.RawUrlBuilder;
        Assert.Throws<InvalidOperationException>(() => writer.Write(method));
        method.AddParameter(new CodeParameter
        {
            Name = "rawUrl",
            Kind = CodeParameterKind.RawUrl,
            Type = new CodeType
            {
                Name = "string"
            },
        });
        Assert.Throws<InvalidOperationException>(() => writer.Write(method));
        AddRequestProperties();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains($"{parentClass.Name.ToFirstCharacterUpperCase()}.new", result);
        Assert.DoesNotContain("return ", result);
    }
    [Fact]
    public void WritesConstructorWithEnumValue()
    {
        setup();
        var modelsNamespace = root.AddNamespace("models");
        method.Kind = CodeMethodKind.Constructor;
        var serializationName = "1024x1024";
        var defaultValue = "TENTWENTYFOUR_BY_TENTWENTYFOUR";
        var propName = "size";
        var codeEnum = modelsNamespace.AddEnum(new CodeEnum
        {
            Name = "pictureSize"
        }).First();
        parentClass.AddProperty(new CodeProperty
        {
            Name = propName,
            DefaultValue = defaultValue,
            SerializationName = serializationName,
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { TypeDefinition = codeEnum }
        });
        writer.Write(method);
        var result = tw.ToString();

        Assert.Contains($"@{propName.ToSnakeCase()} = {modelsNamespace.Name.ToFirstCharacterUpperCase()}::{codeEnum.Name.ToFirstCharacterUpperCase()}[:{defaultValue.CleanupSymbolName()}]", result);//ensure symbol is cleaned up
    }
    [Fact]
    public void DoesNotWriteConstructorWithDefaultFromComposedType()
    {
        setup();
        method.Kind = CodeMethodKind.Constructor;
        var defaultValue = "\"Test Value\"";
        var propName = "size";
        var unionTypeWrapper = root.AddClass(new CodeClass
        {
            Name = "UnionTypeWrapper",
            Kind = CodeClassKind.Model,
            OriginalComposedType = new CodeUnionType
            {
                Name = "UnionTypeWrapper",
            },
            DiscriminatorInformation = new()
            {
                DiscriminatorPropertyName = "@odata.type",
            },
        }).First();
        parentClass.AddProperty(new CodeProperty
        {
            Name = propName,
            DefaultValue = defaultValue,
            Kind = CodePropertyKind.Custom,
            Type = new CodeType { TypeDefinition = unionTypeWrapper }
        });
        var sType = new CodeType
        {
            Name = "string",
        };
        var arrayType = new CodeType
        {
            Name = "array",
        };
        unionTypeWrapper.OriginalComposedType.AddType(sType);
        unionTypeWrapper.OriginalComposedType.AddType(arrayType);

        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("def initialize", result);
        Assert.DoesNotContain("initialize()", result);
        Assert.DoesNotContain(defaultValue, result);//ensure the composed type is not referenced
    }
    [Fact]
    public void WritesApiConstructor()
    {
        setup();
        method.Kind = CodeMethodKind.ClientConstructor;
        method.BaseUrl = "https://graph.microsoft.com/v1.0";
        parentClass.AddProperty(new CodeProperty
        {
            Name = "pathParameters",
            Kind = CodePropertyKind.PathParameters,
            Type = new CodeType
            {
                Name = "Dictionary<string, string>",
                IsExternal = true,
            }
        });
        var coreProp = parentClass.AddProperty(new CodeProperty
        {
            Name = "core",
            Kind = CodePropertyKind.RequestAdapter,
            Type = new CodeType
            {
                Name = "HttpCore",
                IsExternal = true,
            }
        }).First();
        method.AddParameter(new CodeParameter
        {
            Name = "core",
            Kind = CodeParameterKind.RequestAdapter,
            Type = coreProp.Type,
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains(coreProp.Name, result);
        Assert.Contains($"[\"baseurl\"] = @core.get_base_url", result);
        Assert.Contains($"set_base_url(\"{method.BaseUrl}\")", result);
    }
    [Fact]
    public void EscapesApiConstructorBaseUrl()
    {
        setup();
        method.Kind = CodeMethodKind.ClientConstructor;
        method.BaseUrl = "https://graph.microsoft.com/v1.0/'evil\npath";
        parentClass.AddProperty(new CodeProperty
        {
            Name = "pathParameters",
            Kind = CodePropertyKind.PathParameters,
            Type = new CodeType
            {
                Name = "Dictionary<string, string>",
                IsExternal = true,
            }
        });
        var coreProp = parentClass.AddProperty(new CodeProperty
        {
            Name = "core",
            Kind = CodePropertyKind.RequestAdapter,
            Type = new CodeType
            {
                Name = "HttpCore",
                IsExternal = true,
            }
        }).First();
        method.AddParameter(new CodeParameter
        {
            Name = "core",
            Kind = CodeParameterKind.RequestAdapter,
            Type = coreProp.Type,
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("set_base_url(\"https://graph.microsoft.com/v1.0/'evil\\npath\")", result);
    }
    [Fact]
    public void WritesApiConstructorWithBackingStore()
    {
        setup();
        method.Kind = CodeMethodKind.ClientConstructor;
        var coreProp = parentClass.AddProperty(new CodeProperty
        {
            Name = "core",
            Kind = CodePropertyKind.RequestAdapter,
            Type = new CodeType
            {
                Name = "HttpCore",
                IsExternal = true,
            }
        }).First();
        method.AddParameter(new CodeParameter
        {
            Name = "core",
            Kind = CodeParameterKind.RequestAdapter,
            Type = coreProp.Type,
        });
        var backingStoreParam = new CodeParameter
        {
            Name = "backingStore",
            Kind = CodeParameterKind.BackingStore,
            Type = new CodeType
            {
                Name = "BackingStore",
                IsExternal = true,
            }
        };
        method.AddParameter(backingStoreParam);
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("@core.enable_backing_store(backing_store)", result);
    }
    private void AddBackingStore()
    {
        parentClass.AddProperty(new CodeProperty
        {
            Name = "backingStore",
            Kind = CodePropertyKind.BackingStore,
            Type = new CodeType { Name = "BackingStore", IsExternal = true },
        });
    }
    [Fact]
    public void WritesSerializerAndDeserializerThroughTheBackingStore()
    {
        setup();
        AddSerializationProperties();
        AddBackingStore();
        method.Kind = CodeMethodKind.Deserializer;
        writer.Write(method);
        method.Kind = CodeMethodKind.Serializer;
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("\"dummyProp\" => ->(n) { @backing_store.set(\"dummyProp\", n.get_string_value) }", result);
        Assert.Contains("writer.write_string_value(\"dummyProp\", @backing_store.get(\"dummyProp\"))", result);
        Assert.Contains("writer.write_additional_data(@backing_store.get(\"additionalData\"))", result);
        Assert.DoesNotContain("@dummy_prop", result);
    }
    [Fact]
    public void WritesNameMapperMethod()
    {
        setup();
        method.Kind = CodeMethodKind.QueryParametersMapper;
        method.IsAsync = false;
        parentClass.AddProperty(new CodeProperty
        {
            Name = "select",
            Kind = CodePropertyKind.QueryParameter,
            SerializationName = "%24select",
            Type = new CodeType
            {
                Name = "string",
            },
        },
        new CodeProperty
        {
            Name = "expand",
            Kind = CodePropertyKind.QueryParameter,
            SerializationName = "%24expand",
            Type = new CodeType
            {
                Name = "string",
            },
        },
        new CodeProperty
        {
            Name = "filter",
            Kind = CodePropertyKind.QueryParameter,
            SerializationName = "%24filter",
            Type = new CodeType
            {
                Name = "string",
            },
        });
        method.AddParameter(new CodeParameter
        {
            Kind = CodeParameterKind.QueryParametersMapperParameter,
            Name = "originalName",
            Type = new CodeType
            {
                Name = "string",
            }
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("original_name", result);
        Assert.Contains("case", result);
        Assert.Contains("when \"select\"", result);
        Assert.Contains("\"%24select\"", result);
        Assert.DoesNotContain("return \"%24select\"", result);
        Assert.Contains("else", result);
    }
    [Fact]
    public void WritesNameMapperMethodWithWhenAtSameLevelAsCase()
    {
        setup();
        method.Kind = CodeMethodKind.QueryParametersMapper;
        method.IsAsync = false;
        parentClass.AddProperty(new CodeProperty
        {
            Name = "select",
            Kind = CodePropertyKind.QueryParameter,
            SerializationName = "%24select",
            Type = new CodeType
            {
                Name = "string",
            },
        });
        method.AddParameter(new CodeParameter
        {
            Kind = CodeParameterKind.QueryParametersMapperParameter,
            Name = "originalName",
            Type = new CodeType
            {
                Name = "string",
            }
        });
        writer.Write(method);
        var result = tw.ToString();
        var lines = result.Split(Environment.NewLine);
        var caseLine = Array.Find(lines, static l => l.TrimStart().StartsWith("case", StringComparison.Ordinal));
        var whenLine = Array.Find(lines, static l => l.TrimStart().StartsWith("when", StringComparison.Ordinal));
        Assert.NotNull(caseLine);
        Assert.NotNull(whenLine);
        var caseIndent = caseLine.Length - caseLine.TrimStart().Length;
        var whenIndent = whenLine.Length - whenLine.TrimStart().Length;
        Assert.Equal(caseIndent, whenIndent);
    }
    [Fact]
    public void EscapesNameMapperMethodSerializationNames()
    {
        setup();
        method.Kind = CodeMethodKind.QueryParametersMapper;
        method.IsAsync = false;
        parentClass.AddProperty(new CodeProperty
        {
            Name = "filter",
            Kind = CodePropertyKind.QueryParameter,
            SerializationName = "li\"ne#\nbreak",
            Type = new CodeType
            {
                Name = "string",
            },
        });
        method.AddParameter(new CodeParameter
        {
            Kind = CodeParameterKind.QueryParametersMapperParameter,
            Name = "originalName",
            Type = new CodeType
            {
                Name = "string",
            }
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("when \"filter\"", result);
        Assert.Contains("\"li\\\"ne\\#\\nbreak\"", result);
    }
    [Fact]
    public void DoesntWriteReadOnlyPropertiesInSerializerBody()
    {
        setup(true);
        method.Kind = CodeMethodKind.Serializer;
        AddSerializationProperties();
        parentClass.AddProperty(new CodeProperty
        {
            Name = "ReadOnlyProperty",
            ReadOnly = true,
            Type = new CodeType
            {
                Name = "string",
            },
        });
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain("ReadOnlyProperty", result);
        AssertExtensions.CurlyBracesAreClosed(result);
    }

    [Fact]
    public void WritesRequestGeneratorAcceptHeaderQuotes()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Get;
        AddRequestProperties();
        method.AcceptedResponseTypes.Add("application/json; profile='CamelCase'");
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("request_info.headers.try_add(\"Accept\", \"application/json; profile='CamelCase'\")", result);
    }

    [Fact]
    public void WritesLiteralsThatCannotInterpolate()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Get;
        AddRequestProperties();
        method.AcceptedResponseTypes.Add("text/#{`id`}");
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("try_add(\"Accept\", \"text/\\#{`id`}\")", result);
    }
    [Fact]
    public void WritesRequestGeneratorContentTypeQuotes()
    {
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Post;
        AddRequestProperties();
        AddRequestBodyParameters();
        method.RequestBodyContentType = "application/json; profile='CamelCase'";
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("\"application/json; profile='CamelCase'\"", result);
    }
    private void AddUnionTypeWrapper()
    {
        setup();
        var complexType1 = root.AddClass(new CodeClass { Name = "ComplexType1", Kind = CodeClassKind.Model }).First();
        var complexType2 = root.AddClass(new CodeClass { Name = "ComplexType2", Kind = CodeClassKind.Model }).First();
        parentClass.OriginalComposedType = new CodeUnionType { Name = "UnionType" };
        parentClass.DiscriminatorInformation.DiscriminatorPropertyName = "@odata.type";
        parentClass.DiscriminatorInformation.AddDiscriminatorMapping("#kiota.complexType1", new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 });
        parentClass.DiscriminatorInformation.AddDiscriminatorMapping("#kiota.complexType2", new CodeType { Name = "ComplexType2", TypeDefinition = complexType2, CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Complex });
        parentClass.AddProperty(new CodeProperty { Name = "complexType1Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 } });
        parentClass.AddProperty(new CodeProperty { Name = "complexType2Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType2", TypeDefinition = complexType2, CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Complex } });
        parentClass.AddProperty(new CodeProperty { Name = "stringValue", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "string" } });
    }
    private void AddIntersectionTypeWrapper()
    {
        setup();
        var complexType1 = root.AddClass(new CodeClass { Name = "ComplexType1", Kind = CodeClassKind.Model }).First();
        var complexType2 = root.AddClass(new CodeClass { Name = "ComplexType2", Kind = CodeClassKind.Model }).First();
        var complexType3 = root.AddClass(new CodeClass { Name = "ComplexType3", Kind = CodeClassKind.Model }).First();
        parentClass.OriginalComposedType = new CodeIntersectionType { Name = "IntersectionType" };
        parentClass.DiscriminatorInformation.DiscriminatorPropertyName = "@odata.type";
        parentClass.DiscriminatorInformation.AddDiscriminatorMapping("#kiota.complexType1", new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 });
        parentClass.DiscriminatorInformation.AddDiscriminatorMapping("#kiota.complexType2", new CodeType { Name = "ComplexType2", TypeDefinition = complexType2, CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Complex });
        parentClass.DiscriminatorInformation.AddDiscriminatorMapping("#kiota.complexType3", new CodeType { Name = "ComplexType3", TypeDefinition = complexType3 });
        parentClass.AddProperty(new CodeProperty { Name = "complexType1Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 } });
        parentClass.AddProperty(new CodeProperty { Name = "complexType2Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType2", TypeDefinition = complexType2, CollectionKind = CodeTypeBase.CodeTypeCollectionKind.Complex } });
        parentClass.AddProperty(new CodeProperty { Name = "complexType3Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType3", TypeDefinition = complexType3 } });
        parentClass.AddProperty(new CodeProperty { Name = "stringValue", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "string" } });
    }
    [Fact]
    public void WritesIntersectionFactoryBodyGivesEachPropertyItsOwnVariable()
    {
        // regression: a shared `val` is reassigned inside the previous branch of the
        // if/elsif chain, so every property after the first is silently never deserialized
        setup();
        var complexType1 = root.AddClass(new CodeClass { Name = "ComplexType1", Kind = CodeClassKind.Model }).First();
        parentClass.OriginalComposedType = new CodeIntersectionType { Name = "IntersectionType" };
        parentClass.AddProperty(new CodeProperty { Name = "complexType1Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 } });
        parentClass.AddProperty(new CodeProperty { Name = "stringValue", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "string" } });
        parentClass.AddProperty(new CodeProperty { Name = "numberValue", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "integer" } });
        method.Kind = CodeMethodKind.Factory;
        method.ReturnType = new CodeType { Name = "ParentClass", TypeDefinition = parentClass };
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.ParseNode, Name = "parseNode", Type = new CodeType { Name = "ParseNode" } });
        writer.Write(method);
        var result = tw.ToString();

        // every parse happens up-front, so no assignment can be swallowed by a branch
        Assert.Contains("val_string_value = parse_node.", result);
        Assert.Contains("val_number_value = parse_node.", result);
        // and each branch tests its own variable rather than repeating one condition
        Assert.Contains("val_string_value.nil?", result);
        Assert.Contains("val_number_value.nil?", result);
        Assert.Contains("elsif !val_", result);
        Assert.DoesNotContain("if !val.nil?", result);

        // the parses must precede the chain, never sit inside it
        var firstBranch = result.IndexOf("if !val_", StringComparison.Ordinal);
        Assert.True(result.IndexOf("val_string_value = parse_node.", StringComparison.Ordinal) < firstBranch);
        Assert.True(result.IndexOf("val_number_value = parse_node.", StringComparison.Ordinal) < firstBranch);

        AssertBalancedBlocks(result);
    }
    [Fact]
    public void EscapesUnionFactoryDiscriminatorLiterals()
    {
        // the union discriminator path interpolates schema-controlled strings into Ruby
        // literals; regression guard against reintroducing raw injection
        setup();
        var complexType1 = root.AddClass(new CodeClass { Name = "ComplexType1", Kind = CodeClassKind.Model }).First();
        parentClass.OriginalComposedType = new CodeUnionType { Name = "UnionType" };
        parentClass.DiscriminatorInformation.DiscriminatorPropertyName = "@odata.ty\"pe\nx";
        parentClass.DiscriminatorInformation.AddDiscriminatorMapping("ns.chi\"ld\nmodel#x",
            new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 });
        parentClass.AddProperty(new CodeProperty { Name = "complexType1Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 } });
        method.Kind = CodeMethodKind.Factory;
        method.ReturnType = new CodeType { Name = "ParentClass", TypeDefinition = parentClass };
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.ParseNode, Name = "parseNode", Type = new CodeType { Name = "ParseNode" } });
        writer.Write(method);
        var result = tw.ToString();
        // quotes, newlines and Ruby interpolation markers must all arrive escaped
        Assert.Contains("\\\"", result);
        Assert.Contains("\\n", result);
        Assert.Contains("\\#", result);
        Assert.DoesNotContain("ns.chi\"ld", result);
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void WritesUnionFactoryBody()
    {
        AddUnionTypeWrapper();
        method.Kind = CodeMethodKind.Factory;
        method.ReturnType = new CodeType { Name = "ParentClass", TypeDefinition = parentClass };
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.ParseNode, Name = "parseNode", Type = new CodeType { Name = "ParseNode" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("result = ParentClass.new", result);
        Assert.Contains("mapping_value = parse_node.get_child_node(\"@odata.type\")&.get_string_value", result);
        Assert.Contains("elsif !val_string_value.nil?", result);
        // an unknown discriminator value falls back to every object member
        Assert.Contains(result.Split('\n'), static x => x.Trim() == "else");
        Assert.Contains("ComplexType1.new", result);
        Assert.Contains(result.Split('\n'), static x => x.Trim() == "result");
        Assert.DoesNotContain("ComplexType2.new", result);
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void WritesUnionFactoryBodyCreatingEveryObjectMemberWithoutADiscriminator()
    {
        setup();
        var pending = root.AddClass(new CodeClass { Name = "PendingGrant", Kind = CodeClassKind.Model }).First();
        var approved = root.AddClass(new CodeClass { Name = "ApprovedGrant", Kind = CodeClassKind.Model }).First();
        parentClass.OriginalComposedType = new CodeUnionType { Name = "UnionType" };
        parentClass.AddProperty(new CodeProperty { Name = "pendingGrant", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "PendingGrant", TypeDefinition = pending } },
                                new CodeProperty { Name = "approvedGrant", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ApprovedGrant", TypeDefinition = approved } });
        method.Kind = CodeMethodKind.Factory;
        method.IsStatic = true;
        method.ReturnType = new CodeType { Name = "ParentClass", TypeDefinition = parentClass };
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.ParseNode, Name = "parseNode", Type = new CodeType { Name = "ParseNode" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("result.pending_grant = PendingGrant.new", result);
        Assert.Contains("result.approved_grant = ApprovedGrant.new", result);
        Assert.DoesNotContain("if ", result.Replace("if parse_node.nil?", string.Empty, StringComparison.Ordinal));
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void WritesUnionFactoryBodySkipsEmptyMappings()
    {
        setup();
        var complexType1 = root.AddClass(new CodeClass { Name = "ComplexType1", Kind = CodeClassKind.Model }).First();
        parentClass.OriginalComposedType = new CodeUnionType { Name = "UnionType" };
        parentClass.DiscriminatorInformation.DiscriminatorPropertyName = "";
        parentClass.AddProperty(new CodeProperty { Name = "complexType1Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 } });
        method.Kind = CodeMethodKind.Factory;
        method.ReturnType = new CodeType { Name = "ParentClass", TypeDefinition = parentClass };
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.ParseNode, Name = "parseNode", Type = new CodeType { Name = "ParseNode" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain("mapping_value", result);
        Assert.DoesNotContain("unless", result);
        Assert.Contains("result.complex_type1_value = ComplexType1.new", result);
    }
    [Fact]
    public void WritesUnionFactoryBodySkipsDiscriminatorWithoutAPropertyName()
    {
        setup();
        var complexType1 = root.AddClass(new CodeClass { Name = "ComplexType1", Kind = CodeClassKind.Model }).First();
        parentClass.OriginalComposedType = new CodeUnionType { Name = "UnionType" };
        parentClass.DiscriminatorInformation.DiscriminatorPropertyName = string.Empty;
        parentClass.DiscriminatorInformation.AddDiscriminatorMapping("ComplexType1", new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 });
        parentClass.AddProperty(new CodeProperty { Name = "complexType1Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 } });
        parentClass.AddProperty(new CodeProperty { Name = "stringValue", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "string" } });
        method.Kind = CodeMethodKind.Factory;
        method.ReturnType = new CodeType { Name = "ParentClass", TypeDefinition = parentClass };
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.ParseNode, Name = "parseNode", Type = new CodeType { Name = "ParseNode" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain("get_child_node(\"\")", result);
        Assert.DoesNotContain("mapping_value_node", result);
        Assert.Contains("result.string_value = val", result);
        Assert.Contains(result.Split('\n'), static x => x.Trim() == "result");
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void WritesUnionFactoryBodyQualifyingMembersFromAnotherNamespace()
    {
        setup();
        var modelsNS = root.AddNamespace("models");
        var complexType1 = modelsNS.AddClass(new CodeClass { Name = "ComplexType1", Kind = CodeClassKind.Model }).First();
        parentClass.OriginalComposedType = new CodeUnionType { Name = "UnionType" };
        parentClass.DiscriminatorInformation.DiscriminatorPropertyName = "@odata.type";
        parentClass.DiscriminatorInformation.AddDiscriminatorMapping("#kiota.complexType1", new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 });
        parentClass.AddProperty(new CodeProperty { Name = "complexType1Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 } });
        method.Kind = CodeMethodKind.Factory;
        method.ReturnType = new CodeType { Name = "ParentClass", TypeDefinition = parentClass };
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.ParseNode, Name = "parseNode", Type = new CodeType { Name = "ParseNode" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("result.complex_type1_value = Models::ComplexType1.new", result);
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void WritesIntersectionFactoryBody()
    {
        AddIntersectionTypeWrapper();
        method.Kind = CodeMethodKind.Factory;
        method.ReturnType = new CodeType { Name = "ParentClass", TypeDefinition = parentClass };
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.ParseNode, Name = "parseNode", Type = new CodeType { Name = "ParseNode" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("result = ParentClass.new", result);
        Assert.DoesNotContain("mapping_value_node", result);
        Assert.Contains("ComplexType1.new", result);
        Assert.Contains("ComplexType3.new", result);
        Assert.Contains("else", result);
        Assert.Contains(result.Split('\n'), static x => x.Trim() == "result");
    }
    [Fact]
    public void WritesIntersectionFactoryBodyOnlyComplex()
    {
        setup();
        var complexType1 = root.AddClass(new CodeClass { Name = "ComplexType1", Kind = CodeClassKind.Model }).First();
        var complexType2 = root.AddClass(new CodeClass { Name = "ComplexType2", Kind = CodeClassKind.Model }).First();
        parentClass.OriginalComposedType = new CodeIntersectionType { Name = "IntersectionType" };
        parentClass.AddProperty(new CodeProperty { Name = "complexType1Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 } });
        parentClass.AddProperty(new CodeProperty { Name = "complexType2Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType2", TypeDefinition = complexType2 } });
        method.Kind = CodeMethodKind.Factory;
        method.ReturnType = new CodeType { Name = "ParentClass", TypeDefinition = parentClass };
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.ParseNode, Name = "parseNode", Type = new CodeType { Name = "ParseNode" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("ComplexType1.new", result);
        Assert.Contains("ComplexType2.new", result);
        Assert.DoesNotContain("else", result);
        Assert.DoesNotContain("if !", result);
    }
    [Fact]
    public void WritesUnionSerializerBody()
    {
        AddUnionTypeWrapper();
        method.Kind = CodeMethodKind.Serializer;
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.Serializer, Name = "writer", Type = new CodeType { Name = "SerializationWriter" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain("super", result);
        Assert.Contains("complex_type1_value", result);
        Assert.Contains("write_object_value", result);
        Assert.Contains("write_string_value", result);
        Assert.Contains("elsif", result);
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void WritesUnionSerializerBodyWritingEveryObjectMember()
    {
        setup();
        var complexType1 = root.AddClass(new CodeClass { Name = "ComplexType1", Kind = CodeClassKind.Model }).First();
        var complexType3 = root.AddClass(new CodeClass { Name = "ComplexType3", Kind = CodeClassKind.Model }).First();
        parentClass.OriginalComposedType = new CodeUnionType { Name = "UnionType" };
        parentClass.AddProperty(new CodeProperty { Name = "complexType1Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 } });
        parentClass.AddProperty(new CodeProperty { Name = "complexType3Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType3", TypeDefinition = complexType3 } });
        method.Kind = CodeMethodKind.Serializer;
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.Serializer, Name = "writer", Type = new CodeType { Name = "SerializationWriter" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("composed_values = [@complex_type1_value, @complex_type3_value].compact", result);
        Assert.Contains("writer.write_object_value(nil, *composed_values) unless composed_values.empty?", result);
        Assert.DoesNotContain("elsif", result);
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void WritesUnionSerializerBodyForSingleMemberAsGuardClause()
    {
        // a single member has no elsif to chain to, so `if !x.nil?` wrapping the whole body trips
        // both Style/NegatedIf and Style/GuardClause -- this reached CI via NoUnderscoresInModel
        setup();
        parentClass.OriginalComposedType = new CodeUnionType { Name = "UnionType" };
        parentClass.AddProperty(new CodeProperty { Name = "stringValue", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "string" } });
        method.Kind = CodeMethodKind.Serializer;
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.Serializer, Name = "writer", Type = new CodeType { Name = "SerializationWriter" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("return if @string_value.nil?", result);
        Assert.Contains("writer.write_string_value(nil, @string_value)", result);
        Assert.DoesNotContain("if !", result);
        Assert.DoesNotContain("elsif", result);
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void WritesIntersectionFactoryBodyForSingleMemberWithUnless()
    {
        // Ruby has no `elsunless`, so a chain has to open with `if !x.nil?`, but a lone branch
        // with no else must not: RuboCop's Style/NegatedIf wants `unless` there
        setup();
        parentClass.OriginalComposedType = new CodeIntersectionType { Name = "IntersectionType" };
        parentClass.AddProperty(new CodeProperty { Name = "stringValue", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "string" } });
        method.Kind = CodeMethodKind.Factory;
        method.ReturnType = new CodeType { Name = "ParentClass", TypeDefinition = parentClass };
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.ParseNode, Name = "parseNode", Type = new CodeType { Name = "ParseNode" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("unless val_string_value.nil?", result);
        Assert.DoesNotContain("if !", result);
        Assert.DoesNotContain("elsif", result);
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void WritesIntersectionSerializerBody()
    {
        AddIntersectionTypeWrapper();
        method.Kind = CodeMethodKind.Serializer;
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.Serializer, Name = "writer", Type = new CodeType { Name = "SerializationWriter" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain("super", result);
        Assert.Contains("composed_values = [@complex_type1_value, @complex_type3_value].compact", result);
        Assert.Contains("writer.write_object_value(nil, *composed_values) unless composed_values.empty?", result);
        Assert.Contains("write_string_value", result);
        Assert.Contains("else", result);
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void WritesIntersectionSerializerBodyOnlyComplex()
    {
        setup();
        var complexType1 = root.AddClass(new CodeClass { Name = "ComplexType1", Kind = CodeClassKind.Model }).First();
        var complexType2 = root.AddClass(new CodeClass { Name = "ComplexType2", Kind = CodeClassKind.Model }).First();
        parentClass.OriginalComposedType = new CodeIntersectionType { Name = "IntersectionType" };
        parentClass.AddProperty(new CodeProperty { Name = "complexType1Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType1", TypeDefinition = complexType1 } });
        parentClass.AddProperty(new CodeProperty { Name = "complexType2Value", Kind = CodePropertyKind.Custom, Type = new CodeType { Name = "ComplexType2", TypeDefinition = complexType2 } });
        method.Kind = CodeMethodKind.Serializer;
        method.AddParameter(new CodeParameter { Kind = CodeParameterKind.Serializer, Name = "writer", Type = new CodeType { Name = "SerializationWriter" } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("composed_values = [@complex_type1_value, @complex_type2_value].compact", result);
        Assert.Contains("writer.write_object_value(nil, *composed_values) unless composed_values.empty?", result);
        Assert.DoesNotContain("if !", result);
        Assert.DoesNotContain("else", result);
        AssertBalancedBlocks(result);
    }
    /// <summary>
    /// Asserts every block opener has a matching `end` AND that the `end` is written at the
    /// same column as its opener. Counting alone is not enough: a stray DecreaseIndent()
    /// before CloseBlock("end") still balances the count while shifting the `end` (and every
    /// later one in the file) a level to the left.
    /// </summary>
    private static void AssertBalancedBlocks(string generatedRubyBody)
    {
        static int IndentOf(string raw) => raw.Length - raw.TrimStart().Length;
        var openBlocks = new Stack<(string Line, int Indent)>();
        foreach (var rawLine in generatedRubyBody.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            if (line.Equals("end", StringComparison.Ordinal))
            {
                Assert.True(openBlocks.Count > 0, $"unmatched `end` in:\n{generatedRubyBody}");
                var opener = openBlocks.Pop();
                Assert.True(opener.Indent == IndentOf(rawLine),
                    $"`end` at column {IndentOf(rawLine)} does not align with `{opener.Line}` at column {opener.Indent} in:\n{generatedRubyBody}");
                continue;
            }
            // elsif/else continue the current block rather than opening a new one
            if (line.StartsWith("elsif ", StringComparison.Ordinal) || line.Equals("else", StringComparison.Ordinal))
            {
                Assert.True(openBlocks.Count > 0, $"`{line}` outside any block in:\n{generatedRubyBody}");
                Assert.True(openBlocks.Peek().Indent == IndentOf(rawLine),
                    $"`{line}` at column {IndentOf(rawLine)} does not align with its opener at column {openBlocks.Peek().Indent} in:\n{generatedRubyBody}");
                continue;
            }
            if (line.StartsWith("def ", StringComparison.Ordinal) ||
                line.StartsWith("if ", StringComparison.Ordinal) ||
                line.StartsWith("unless ", StringComparison.Ordinal) ||
                line.StartsWith("case ", StringComparison.Ordinal))
                openBlocks.Push((line, IndentOf(rawLine)));
        }
        Assert.True(openBlocks.Count == 0,
            $"unclosed block `{(openBlocks.Count > 0 ? openBlocks.Peek().Line : string.Empty)}` in:\n{generatedRubyBody}");
    }
    [Fact]
    public void WritesUnionDeserializerBody()
    {
        AddUnionTypeWrapper();
        method.Kind = CodeMethodKind.Deserializer;
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain("super", result);
        Assert.Contains("merge_deserializers_for_intersection_wrapper(@complex_type1_value) if @complex_type1_value", result);
        Assert.DoesNotContain("get_field_deserializers()", result);
        Assert.DoesNotContain("complex_type2_value", result);
        Assert.Contains(result.Split('\n'), static x => x.Trim() == "{}");
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void WritesIntersectionDeserializerBody()
    {
        AddIntersectionTypeWrapper();
        method.Kind = CodeMethodKind.Deserializer;
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain("super", result);
        Assert.Contains("merge_deserializers_for_intersection_wrapper(@complex_type1_value, @complex_type3_value)", result);
        Assert.DoesNotContain("complex_type2_value", result);
        Assert.Contains(result.Split('\n'), static x => x.Trim() == "{}");
        AssertBalancedBlocks(result);
    }
    [Fact]
    public void ThrowsOnComposedTypeMarker()
    {
        setup();
        method.Kind = CodeMethodKind.ComposedTypeMarker;
        Assert.Throws<InvalidOperationException>(() => writer.Write(method));
    }

    [Fact]
    public void WritesDeprecationInformation()
    {
        setup();
        method.Deprecation = new("This method is deprecated", DateTimeOffset.Parse("2020-01-01T00:00:00Z"), DateTimeOffset.Parse("2021-01-01T00:00:00Z"), "v2.0");
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("# @deprecated This method is deprecated as of v2.0 on 2020-01-01 and will be removed 2021-01-01", result);
        Assert.Contains("::Kernel.warn(\"This method is deprecated as of v2.0 on 2020-01-01 and will be removed 2021-01-01\", category: :deprecated, uplevel: 1)", result);
    }
    [Fact]
    public void WritesTheDeprecationTagAfterTheRestOfTheDocumentation()
    {
        setup();
        method.Documentation.DescriptionTemplate = MethodDescription;
        method.Deprecation = new("Gone soon");
        writer.Write(method);
        var lines = tw.ToString().Split(Environment.NewLine).Select(static l => l.Trim()).ToArray();
        var description = Array.IndexOf(lines, $"# {MethodDescription}");
        Assert.StartsWith("# @return a ", lines[description + 1], StringComparison.Ordinal);
        Assert.Equal("# @deprecated Gone soon", lines[description + 2]);
        Assert.StartsWith("def ", lines[description + 3]);
    }
    [Fact]
    public void WritesABareDeprecationWhenTheDescriptionSaysNothing()
    {
        // an operation with deprecated: true and no x-ms-deprecation extension
        setup();
        method.Deprecation = new(null);
        writer.Write(method);
        var lines = tw.ToString().Split(Environment.NewLine).Select(static l => l.Trim()).ToArray();
        Assert.Contains("# @deprecated", lines);
        Assert.Contains("::Kernel.warn(\"method_name is deprecated\", category: :deprecated, uplevel: 1)", lines);
    }
    [Fact]
    public void DoesNotWriteDeprecationWhenNotDeprecated()
    {
        setup();
        method.Deprecation = new("not really", IsDeprecated: false);
        writer.Write(method);
        var result = tw.ToString();
        Assert.DoesNotContain("@deprecated", result);
        Assert.DoesNotContain("warn(", result);
    }
    [Fact]
    public void EscapesDeprecationWarningStringLiteral()
    {
        setup();
        method.Deprecation = new("line1\"\nline2 #{boom}");
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("::Kernel.warn(\"line1\\\"line2 \\#{boom}\", category: :deprecated, uplevel: 1)", result);
        Assert.DoesNotContain("line1\"\nline2", result);
    }
    [Fact]
    public void WritesTheDeprecationTextOfTheDescriptionUnescaped()
    {
        setup();
        method.Deprecation = new OpenApiDeprecationExtension { Description = "Use \"new-api\" & <v2>, it's faster", Version = "<2.0>" }.ToDeprecationInformation();
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("# @deprecated Use \"new-api\" & <v2>, it's faster as of <2.0>", result);
        Assert.Contains("::Kernel.warn(\"Use \\\"new-api\\\" & <v2>, it's faster as of <2.0>\", category: :deprecated, uplevel: 1)", result);
    }
    [Fact]
    public void NamesTheReplacementMethodTheRubyWay()
    {
        setup();
        var newMethod = method.Clone() as CodeMethod;
        newMethod.Name = "NewAwesomeMethod";
        method.Deprecation = new("This method is obsolete. Use {TypeName} instead.", IsDeprecated: true, TypeReferences: new() { { "TypeName", new CodeType { TypeDefinition = newMethod, IsExternal = false } } });
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("# @deprecated This method is obsolete. Use new_awesome_method instead.", result);
        Assert.Contains("::Kernel.warn(\"This method is obsolete. Use new_awesome_method instead.\", category: :deprecated, uplevel: 1)", result);
    }
    [Fact]
    public void DoesNotWarnFromARequestGenerator()
    {
        // the executor already warns for the caller
        setup();
        method.Kind = CodeMethodKind.RequestGenerator;
        method.HttpMethod = HttpMethod.Get;
        AddRequestProperties();
        AddRequestBodyParameters();
        method.Deprecation = new("This method is deprecated");
        writer.Write(method);
        var result = tw.ToString();
        Assert.Contains("# @deprecated This method is deprecated", result);
        Assert.DoesNotContain("warn(", result);
    }
    [Fact]
    public void WarnsBeforeTheNullGuards()
    {
        setup();
        method.AddParameter(new CodeParameter { Name = "body", Kind = CodeParameterKind.RequestBody, Type = new CodeType { Name = "string" } });
        method.Deprecation = new("This method is deprecated");
        writer.Write(method);
        var lines = tw.ToString().Split(Environment.NewLine).Select(static l => l.Trim()).ToArray();
        var warn = Array.FindIndex(lines, static l => l.StartsWith("::Kernel.warn(", StringComparison.Ordinal));
        Assert.StartsWith("def ", lines[warn - 1]);
        Assert.Equal("raise StandardError, \"body cannot be null\" if body.nil?", lines[warn + 1]);
    }
    [Fact]
    public void DocumentsADeprecatedParameter()
    {
        setup();
        method.AddParameter(new CodeParameter { Name = "oldParam", Type = new CodeType { Name = "string" }, Deprecation = new("Use new_param instead") });
        method.AddParameter(new CodeParameter { Name = "silentParam", Type = new CodeType { Name = "string" }, Deprecation = new(null) });
        method.AddParameter(new CodeParameter { Name = "describedParam", Type = new CodeType { Name = "string" }, Deprecation = new("Going away"), Documentation = new() { DescriptionTemplate = ParamDescription } });
        writer.Write(method);
        var lines = tw.ToString().Split(Environment.NewLine).Select(static l => l.Trim()).ToArray();
        Assert.Contains("# @param old_param (deprecated: Use new_param instead)", lines);
        Assert.Contains("# @param silent_param (deprecated)", lines);
        Assert.Contains($"# @param described_param {ParamDescription} (deprecated: Going away)", lines);
        Assert.DoesNotContain("warn(", tw.ToString());
    }
}
